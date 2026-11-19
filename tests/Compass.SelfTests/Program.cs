// Dependency-free self tests for Compass. Run from the repository root:
//   dotnet run --project tests/Compass.SelfTests
// Exit code 0 means every check passed.

using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Compass.Api.Discovery;
using Compass.Api.Services;
using Compass.Api.Storage;
using Compass.Api.Transport;
using Compass.Api.Ubl;
using Compass.Api.Xhe;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

var failures = 0;
var passed = 0;

void Check(string name, bool condition, string? detail = null)
{
    if (condition) { passed++; Console.WriteLine($"  PASS  {name}"); }
    else { failures++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : $" — {detail}")}"); }
}

async Task Section(string title, Func<Task> body)
{
    Console.WriteLine(title);
    try { await body(); }
    catch (Exception ex) { failures++; Console.WriteLine($"  FAIL  unexpected exception: {ex}"); }
}

var options = Options.Create(new CompassOptions());

// ---------------------------------------------------------------------------------------------
await Section("Participant identifiers (Policy for Using Identifiers v1.2.1)", () =>
{
    var gln = ParticipantIdentifier.Parse("GLN::1234567890123");
    // Example from the SML profile section 4.2:
    Check("SML DNS name matches the spec example", gln.SmlDnsName(DbnaConstants.SmlZoneTest) ==
        "qcie7f2ny3ze5nmhqse7z5j6jerds3gc437bfjl2k6vq6minb47a.sml.dbnalliance.com", gln.SmlDnsName(DbnaConstants.SmlZoneTest));
    // Reference values produced by scripts/domain-name-constructor.py from the DBNAlliance repository:
    Check("SML DNS name for a country scheme (US:EIN)", ParticipantIdentifier.Parse("us:ein::365060483").SmlHostLabel() ==
        "cjxodlqkg3rx5dmf53ws7uky2hhttehwag5i5jcey4gbo3qjjucq");
    Check("SML DNS name for DUNS", ParticipantIdentifier.Parse("DUNS::028916588").SmlHostLabel() ==
        "5yuzjlyakkmvpfcwhh3guo62eivbbcpjoilxm7fvaxfigkqhydxq");
    Check("Non-alphanumerics are removed", ParticipantIdentifier.Create("US:EIN", "12-3456789").Value == "123456789");
    Check("Scheme is case-insensitive", ParticipantIdentifier.Parse("us:ein::1").Equals(ParticipantIdentifier.Parse("US:EIN::1")));
    Check("Unknown scheme is rejected", !ParticipantIdentifier.TryParse("EIN::123456789", out _, out _));
    Check("Missing separator is rejected", !ParticipantIdentifier.TryParse("DUNS:123", out _, out _));
    Check("204 distinct schemes loaded from Appendix A", IdentifierSchemes.All.Count == 204, IdentifierSchemes.All.Count.ToString());
    return Task.CompletedTask;
});

// ---------------------------------------------------------------------------------------------
await Section("DNS NAPTR parsing (SML profile section 4.3)", () =>
{
    var query = DnsNaptrClient.BuildQuery(0x1234, "abc.sml.dbnalliance.com");
    // Build a response: header + question (copied) + one NAPTR answer using a compression pointer to the question name.
    var ms = new MemoryStream();
    var header = new byte[12];
    BinaryPrimitives.WriteUInt16BigEndian(header, 0x1234);
    header[2] = 0x81; header[3] = 0x80;
    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), 1);
    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), 1);
    ms.Write(header);
    ms.Write(query.AsSpan(12));
    var rdata = new MemoryStream();
    void U16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    void Str(Stream s, string v) { var b = Encoding.ASCII.GetBytes(v); s.WriteByte((byte)b.Length); s.Write(b); }
    U16(rdata, 100); U16(rdata, 10); Str(rdata, "U"); Str(rdata, DbnaConstants.SmlNaptrService);
    Str(rdata, "!^.*$!https://smp.example.com/myservice/!"); rdata.WriteByte(0);
    ms.Write([0xC0, 0x0C]); // pointer to the question name
    U16(ms, 35); U16(ms, 1);
    var ttl = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(ttl, 3600); ms.Write(ttl);
    U16(ms, (ushort)rdata.Length); ms.Write(rdata.ToArray());

    var records = DnsNaptrClient.ParseResponse(ms.ToArray(), 0x1234);
    Check("One NAPTR record parsed", records.Count == 1);
    Check("Service field", records[0].Service == DbnaConstants.SmlNaptrService);
    Check("Regexp field", records[0].Regexp == "!^.*$!https://smp.example.com/myservice/!");
    Check("TTL", records[0].Ttl == 3600);

    var nx = ms.ToArray(); nx[3] = 0x83;
    Check("NXDOMAIN → no records", DnsNaptrClient.ParseResponse(nx, 0x1234).Count == 0);
    return Task.CompletedTask;
});

// ---------------------------------------------------------------------------------------------
var seller = ParticipantIdentifier.Parse("US:EIN::224466889");
var buyer = ParticipantIdentifier.Parse("GLN::9977554433221");
InvoiceDto SpecExampleInvoice() => new()
{
    // The Core Invoice example of "Profile for Core Invoice v1.1", section 6.1.
    InvoiceNumber = "INVOICE-10004",
    IssueDate = new DateOnly(2023, 3, 20),
    DueDate = new DateOnly(2023, 4, 19),
    Note = "This is an example Core Invoice",
    PurchaseOrderNumber = "PO-4300022",
    Seller = new PartyDto
    {
        Name = "Gadgets R Us, Inc.", CustomerAssignedAccountId = "DUNS:123456789",
        Address = new AddressDto { Lines = ["24 Willie Mays Plz"], City = "San Francisco", PostalCode = "94107", State = "CA" }
    },
    Buyer = new PartyDto
    {
        Name = "ACME Corp.", Contact = new ContactDto { Name = "E. Presley" },
        Address = new AddressDto { Lines = ["1100 E 9th St."], City = "Cleveland", PostalCode = "44114", State = "OH" }
    },
    Payment = new PaymentDto { MeansCode = "31", PaymentId = "INVOICE-10004", AccountNumber = "1234567890123", RoutingNumber = "54321" },
    AllowanceCharges =
    [
        new AllowanceChargeDto { IsCharge = false, Reason = "Returning customer's discount", Amount = 100m },
        new AllowanceChargeDto { IsCharge = true, Reason = "Plastic bag", Amount = 1m }
    ],
    Taxes = [new TaxDto { CategoryCode = "LT", Amount = 25.50m }],
    Lines =
    [
        new InvoiceLineDto
        {
            Quantity = 1, UnitPrice = 200m, BaseQuantity = 1, ItemName = "Giant ballpoint pen",
            AllowanceCharges = [new AllowanceChargeDto { IsCharge = false, Reason = "March promotion", Amount = 50m }]
        },
        new InvoiceLineDto
        {
            Quantity = 100, UnitPrice = 1m, BaseQuantity = 1, ItemName = "Jumbo paper sheets",
            ItemDescription = "Jumbo papersheets for use with matching giant ballpoint pen"
        }
    ]
};

await Section("Invoice JSON → DBNAlliance Core Invoice (UBL 2.3)", () =>
{
    var invoice = SpecExampleInvoice();
    var errors = InvoiceCalculator.Validate(invoice);
    Check("Spec example validates", errors.Count == 0, string.Join("; ", errors.SelectMany(e => e.Value)));
    InvoiceCalculator.Compute(invoice);
    var t = invoice.Totals!;
    Check("LineExtensionAmount 250.00", t.LineExtensionAmount == 250.00m, t.LineExtensionAmount.ToString());
    Check("TaxExclusiveAmount 151.00", t.TaxExclusiveAmount == 151.00m, t.TaxExclusiveAmount.ToString());
    Check("TaxInclusiveAmount 176.50", t.TaxInclusiveAmount == 176.50m, t.TaxInclusiveAmount.ToString());
    Check("PayableAmount 176.50", t.PayableAmount == 176.50m);

    var ubl = UblInvoiceWriter.Write(invoice, seller, buyer);
    XNamespace cbc = Ns.Cbc, cac = Ns.Cac;
    var root = ubl.Root!;
    Check("Root is UBL Invoice", root.Name == XName.Get("Invoice", Ns.UblInvoice));
    Check("UBLVersionID 2.3", root.Element(cbc + "UBLVersionID")?.Value == "2.3");
    Check("CustomizationID = Core Invoice", root.Element(cbc + "CustomizationID")?.Value == DbnaConstants.DocTypeCoreInvoice);
    Check("ProfileID = bdx:noprocess", root.Element(cbc + "ProfileID")?.Value == "bdx:noprocess");
    var supplierId = root.Element(cac + "AccountingSupplierParty")!.Element(cac + "Party")!.Element(cac + "PartyIdentification")!.Element(cbc + "ID")!;
    Check("Seller identification = sender Participant ID", supplierId.Value == "224466889" && supplierId.Attribute("schemeID")!.Value == "US:EIN");
    var payable = root.Element(cac + "LegalMonetaryTotal")!.Element(cbc + "PayableAmount")!;
    Check("PayableAmount written with currency", payable.Value == "176.50" && payable.Attribute("currencyID")?.Value == "USD");

    // UBL 2.3 schema order of the Invoice children that Compass writes.
    string[] order = ["UBLVersionID", "CustomizationID", "ProfileID", "ID", "IssueDate", "DueDate", "InvoiceTypeCode", "Note",
        "DocumentCurrencyCode", "AccountingCost", "BuyerReference", "InvoicePeriod", "OrderReference", "BillingReference",
        "DespatchDocumentReference", "ContractDocumentReference", "AccountingSupplierParty", "AccountingCustomerParty", "Delivery",
        "PaymentMeans", "PaymentTerms", "AllowanceCharge", "TaxTotal", "LegalMonetaryTotal", "InvoiceLine"];
    var positions = root.Elements().Select(e => Array.IndexOf(order, e.Name.LocalName)).ToList();
    Check("Element order follows the UBL 2.3 schema", positions.All(p => p >= 0) && positions.SequenceEqual(positions.Order()));

    var back = UblInvoiceReader.ReadInvoice(root);
    Check("Round trip: invoice number", back.InvoiceNumber == "INVOICE-10004");
    Check("Round trip: seller identifier", back.Seller.Identifier == "US:EIN::224466889");
    Check("Round trip: buyer identifier", back.Buyer.Identifier == "GLN::9977554433221");
    Check("Round trip: lines", back.Lines.Count == 2 && back.Lines[0].LineAmount == 150m && back.Lines[1].LineAmount == 100m);
    Check("Round trip: totals", back.Totals!.PayableAmount == 176.50m && back.Totals.TaxAmount == 25.50m);
    Check("Round trip: allowances", back.AllowanceCharges!.Count == 2 && back.AllowanceCharges.Any(a => a.IsCharge && a.Amount == 1m));

    var bad = SpecExampleInvoice();
    bad.Currency = "XYZ";
    bad.Seller.Address!.Country = "QQ";
    var badErrors = InvoiceCalculator.Validate(bad);
    Check("Invalid currency and country are reported", badErrors.ContainsKey("currency") && badErrors.ContainsKey("seller.address.country"));

    // The DBNAlliance schematron only accepts X12 payment method type codes (Storecove rejected "T").
    var badMeans = SpecExampleInvoice();
    badMeans.Payment!.MeansCode = "T";
    Check("Payment means 'T' is refused before sending", InvoiceCalculator.Validate(badMeans).ContainsKey("payment.meansCode"));
    var noMeans = SpecExampleInvoice();
    noMeans.Payment!.MeansCode = null;
    InvoiceCalculator.Compute(noMeans);
    Check("Missing payment means is written as ZZ",
        UblInvoiceWriter.Write(noMeans, seller, buyer).Root!.Descendants(cbc + "PaymentMeansCode").Single().Value == "ZZ");

    var pct = SpecExampleInvoice();
    pct.Taxes = [new TaxDto { CategoryCode = "ST", Percent = 10m }];
    InvoiceCalculator.Compute(pct);
    Check("Percentage tax is computed on the tax exclusive amount", pct.Taxes[0].Amount == 15.10m && pct.Totals!.PayableAmount == 166.10m);
    return Task.CompletedTask;
});

// ---------------------------------------------------------------------------------------------
await Section("XHE envelope (Profile for XHE Envelope v1.0)", () =>
{
    var invoice = SpecExampleInvoice();
    InvoiceCalculator.Compute(invoice);
    var ubl = UblInvoiceWriter.Write(invoice, seller, buyer);
    var created = new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero);
    var xhe = XheSerializer.Create("out_123", created, seller, buyer, ubl.Root!, DbnaConstants.DocTypeCoreInvoice, DbnaConstants.NoProcess, "Invoice");
    var bytes = XheSerializer.ToUtf8Bytes(xhe);
    Check("UTF-8 without BOM", bytes[0] == (byte)'<');
    var parsed = XheSerializer.Parse(XheSerializer.ParseXml(bytes));
    Check("Header ID", parsed.HeaderId == "out_123");
    Check("From / To parties", parsed.From.Equals(seller) && parsed.To.Single().Equals(buyer));
    Check("Creation time", parsed.CreatedAt == created);
    Check("Payload document type", parsed.Principal.DocumentTypeId == DbnaConstants.DocTypeCoreInvoice);
    Check("Payload not encrypted and contains the invoice", !parsed.Principal.Encrypted && parsed.Principal.XmlContent!.Name.LocalName == "Invoice");
    var text = Encoding.UTF8.GetString(bytes);
    Check("Envelope CustomizationID", text.Contains(DbnaConstants.XheCustomizationId));
    Check("Envelope ProfileID", text.Contains(">dbnalliance-envelope-1.0<"));

    var broken = XDocument.Parse(text.Replace(">dbnalliance-envelope-1.0<", ">other-profile<"));
    var threw = false;
    try { XheSerializer.Parse(broken); } catch (XheException) { threw = true; }
    Check("Wrong envelope profile is rejected", threw);

    threw = false;
    try { XheSerializer.ParseXml(Encoding.UTF8.GetBytes("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><x>&e;</x>")); }
    catch (XmlException) { threw = true; }
    Check("DTDs / external entities are refused", threw);
    return Task.CompletedTask;
});

// ---------------------------------------------------------------------------------------------
await Section("Invoice attachments (Extended Invoice v1.0: embedded and envelope attachments)", () =>
{
    XNamespace cac = Ns.Cac, cbc = Ns.Cbc, xha = Ns.Xha, xhb = Ns.Xhb;
    var service = new OutboundService(null!, options, NullLogger<OutboundService>.Instance);
    var customer = new Customer { ParticipantId = seller.ToString() };
    var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n% Compass test\n").Concat(Enumerable.Range(0, 256).Select(i => (byte)i)).ToArray();
    const string csv = "date,hours\n2026-11-17,8\n";
    string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
    AttachmentDto Pdf(bool invoiceCopy = false) => new()
    {
        FileName = invoiceCopy ? "INVOICE-10004.pdf" : "timesheet.pdf", MimeType = "application/pdf",
        Content = Convert.ToBase64String(pdf), IsInvoiceCopy = invoiceCopy,
        Description = invoiceCopy ? null : "Timesheet week 46", DocumentType = invoiceCopy ? null : "Timesheet"
    };
    AttachmentDto Csv() => new() { FileName = "hours.csv", MimeType = "text/csv", Content = B64(csv) };
    SendInvoiceRequest Request(AttachmentMode? mode, params AttachmentDto[] files)
    {
        var invoice = SpecExampleInvoice();
        invoice.Attachments = files.Length == 0 ? null : [.. files];
        return new SendInvoiceRequest { ReceiverId = buyer.ToString(), Invoice = invoice, AttachmentMode = mode };
    }
    string[] Errors(SendInvoiceRequest r)
    {
        try { service.PrepareInvoice(customer, r); return []; }
        catch (OutboundValidationException ex) { return [.. ex.Errors.SelectMany(e => e.Value.Select(v => $"{e.Key}: {v}"))]; }
    }
    XheEnvelope RoundTrip(PreparedInvoice p) => XheSerializer.Parse(XheSerializer.ParseXml(XheSerializer.ToUtf8Bytes(
        XheSerializer.Create("out_att", DateTimeOffset.UtcNow, seller, buyer, p.Ubl.Root!, p.DocumentTypeId, DbnaConstants.NoProcess,
            "Invoice", p.EnvelopeAttachments))));

    var core = service.PrepareInvoice(customer, Request(AttachmentMode.Envelope));
    Check("Without attachments a Core Invoice is sent (attachmentMode ignored)", core.Mode is null &&
        core.DocumentTypeId == DbnaConstants.DocTypeCoreInvoice &&
        core.Ubl.Root!.Element(cbc + "CustomizationID")!.Value == DbnaConstants.DocTypeCoreInvoice &&
        !core.Ubl.Root.Elements(cac + "AdditionalDocumentReference").Any());

    // ---- Embedded ----
    var embedded = service.PrepareInvoice(customer, Request(null, Pdf(), Csv()));
    var root = embedded.Ubl.Root!;
    Check("Embedded is the default mode", embedded.Mode == AttachmentMode.Embedded);
    Check("CustomizationID = Extended Invoice, embedded attachments", embedded.DocumentTypeId == DbnaConstants.DocTypeExtendedInvoiceEmbedded &&
        root.Element(cbc + "CustomizationID")!.Value == DbnaConstants.DocTypeExtendedInvoiceEmbedded);
    var references = root.Elements(cac + "AdditionalDocumentReference").ToList();
    Check("One AdditionalDocumentReference per file", references.Count == 2, references.Count.ToString());
    var order = root.Elements().Select(e => e.Name.LocalName).ToList();
    Check("UBL order: after OrderReference, before AccountingSupplierParty",
        order.IndexOf("AdditionalDocumentReference") > order.IndexOf("OrderReference") &&
        order.LastIndexOf("AdditionalDocumentReference") < order.IndexOf("AccountingSupplierParty"), string.Join(",", order));
    var childOrder = references[0].Elements().Select(e => e.Name.LocalName).ToArray();
    Check("Reference children in UBL order (ID, DocumentType, DocumentDescription, Attachment)",
        childOrder.SequenceEqual(["ID", "DocumentType", "DocumentDescription", "Attachment"]), string.Join(",", childOrder));
    Check("ID defaults to the file name", references[0].Element(cbc + "ID")!.Value == "timesheet.pdf");
    var binary = references[0].Element(cac + "Attachment")!.Element(cbc + "EmbeddedDocumentBinaryObject")!;
    Check("EmbeddedDocumentBinaryObject has @mimeCode and @filename (both 1..1)",
        binary.Attribute("mimeCode")?.Value == "application/pdf" && binary.Attribute("filename")?.Value == "timesheet.pdf");
    Check("Embedded mode adds no envelope payloads", embedded.EnvelopeAttachments.Count == 0);
    var embeddedXhe = RoundTrip(embedded);
    Check("Envelope has only the invoice", embeddedXhe.Payloads.Count == 1);
    var embeddedFound = Attachments.Find(embeddedXhe.Principal.XmlContent, embeddedXhe);
    Check("Receiver finds both embedded files", embeddedFound.Count == 2 && embeddedFound.All(f => f.Source == "embedded"));
    Check("Embedded PDF comes back byte for byte, with name and type", embeddedFound[0].Content!.SequenceEqual(pdf) &&
        embeddedFound[0].FileName == "timesheet.pdf" && embeddedFound[0].MimeType == "application/pdf" &&
        embeddedFound[0].DocumentType == "Timesheet");
    Check("Embedded CSV comes back byte for byte", embeddedFound[1].Content!.SequenceEqual(Encoding.UTF8.GetBytes(csv)));
    Check("Received Extended Invoice still reads as JSON", UblInvoiceReader.ReadInvoice(embeddedXhe.Principal.XmlContent!).Totals!.PayableAmount == 176.50m);
    var dto = Attachments.ToDto(embeddedFound[0], "/api/v1/inbox/in_1/attachments");
    Check("Listed without content, with size and download link", dto.Content is null && dto.Size == pdf.Length &&
        dto.DownloadUrl == "/api/v1/inbox/in_1/attachments/1");

    // ---- Validation ----
    Check("A copy of the invoice cannot be embedded", Errors(Request(AttachmentMode.Embedded, Pdf(invoiceCopy: true))).Any(e => e.Contains("isInvoiceCopy")));
    Check("A file over 10 MB is rejected", Errors(Request(null, new AttachmentDto
    {
        FileName = "big.pdf", MimeType = "application/pdf", Content = Convert.ToBase64String(new byte[Attachments.MaxFileBytes + 1])
    })).Any(e => e.Contains("10 MB")));
    Check("More than 25 MB in total is rejected", Errors(Request(null, [.. Enumerable.Range(1, 3).Select(i => new AttachmentDto
    {
        FileName = $"part{i}.pdf", MimeType = "application/pdf", Content = Convert.ToBase64String(new byte[9 * 1024 * 1024])
    })])).Any(e => e.Contains("25 MB")));
    Check("Invalid base64 is rejected", Errors(Request(null, new AttachmentDto { FileName = "a.pdf", MimeType = "application/pdf", Content = "not base64!" }))
        .Any(e => e.Contains("base64")));
    var nameAndType = Errors(Request(null, new AttachmentDto { FileName = "../a.pdf", MimeType = "pdf", Content = Convert.ToBase64String(pdf) }));
    Check("A path in the file name and a bad MIME type are rejected", nameAndType.Any(e => e.Contains("fileName")) && nameAndType.Any(e => e.Contains("mimeType")),
        string.Join(" | ", nameAndType));
    Check("Two files with the same id are rejected", Errors(Request(null, Pdf(), Pdf())).Any(e => e.Contains("unique")));
    Check("A data: URL is accepted as content", Errors(Request(null, new AttachmentDto
    {
        FileName = "logo.png", MimeType = "image/png", Content = "data:image/png;base64," + Convert.ToBase64String(pdf)
    })).Length == 0);

    // ---- Envelope ----
    var envelope = service.PrepareInvoice(customer, Request(AttachmentMode.Envelope, Pdf(invoiceCopy: true), Pdf(), Csv()));
    var envRoot = envelope.Ubl.Root!;
    Check("A copy of the invoice is allowed with envelope", envelope.Attachments.Count == 3);
    Check("CustomizationID = Extended Invoice, envelope attachments", envelope.DocumentTypeId == DbnaConstants.DocTypeExtendedInvoiceEnvelope &&
        envRoot.Element(cbc + "CustomizationID")!.Value == DbnaConstants.DocTypeExtendedInvoiceEnvelope);
    var envReferences = envRoot.Elements(cac + "AdditionalDocumentReference").ToList();
    Check("Supporting files referenced without content; the invoice copy not referenced",
        envReferences.Select(r => r.Element(cbc + "ID")!.Value).SequenceEqual(["timesheet.pdf", "hours.csv"]) &&
        envReferences.All(r => r.Element(cac + "Attachment") is null));
    Check("Reference names its envelope payload", envReferences[0].Element(cbc + "DocumentDescription")!.Value.Contains("payload 3"),
        envReferences[0].Element(cbc + "DocumentDescription")!.Value);
    var xheDoc = XheSerializer.Create("out_env", DateTimeOffset.UtcNow, seller, buyer, envRoot, envelope.DocumentTypeId, DbnaConstants.NoProcess,
        "Invoice", envelope.EnvelopeAttachments);
    var payloads = xheDoc.Root!.Element(xha + "Payloads")!.Elements(xha + "Payload").ToList();
    Check("Invoice plus 3 payloads, IDs 1 to 4", payloads.Select(p => p.Element(xhb + "ID")!.Value).SequenceEqual(["1", "2", "3", "4"]));
    var p2 = payloads[1];
    Check("Attachment payload: MIME ContentTypeCode, file name in Description, not encrypted",
        p2.Element(xhb + "ContentTypeCode")?.Value == "application/pdf" && p2.Element(xhb + "ContentTypeCode")?.Attribute("listID")?.Value == "MIME" &&
        p2.Element(xhb + "Description")?.Value == "INVOICE-10004.pdf" && p2.Element(xhb + "InstanceEncryptionIndicator")?.Value == "false");
    Check("No CustomizationID / ProfileID on attachment payloads (no business profile)",
        p2.Element(xhb + "CustomizationID") is null && p2.Element(xhb + "ProfileID") is null);
    var payloadOrder = p2.Elements().Select(e => e.Name.LocalName).ToArray();
    Check("Payload children in XHE schema order", payloadOrder.SequenceEqual(["ID", "Description", "ContentTypeCode", "InstanceEncryptionIndicator", "PayloadContent"]),
        string.Join(",", payloadOrder));
    Check("Binary payload is base64; CSV payload is plain text", p2.Element(xha + "PayloadContent")!.Value == Convert.ToBase64String(pdf) &&
        payloads[3].Element(xha + "PayloadContent")!.Value == csv);
    var envParsed = XheSerializer.Parse(XheSerializer.ParseXml(XheSerializer.ToUtf8Bytes(xheDoc)));
    Check("Principal payload is still the invoice", envParsed.Principal.XmlContent!.Name.LocalName == "Invoice" &&
        envParsed.Principal.DocumentTypeId == DbnaConstants.DocTypeExtendedInvoiceEnvelope);
    var envFound = Attachments.Find(envParsed.Principal.XmlContent, envParsed);
    Check("Receiver finds the 3 envelope files", envFound.Count == 3 && envFound.All(f => f.Source == "envelope"), envFound.Count.ToString());
    Check("Invoice PDF comes back byte for byte, with its name", envFound[0].Content!.SequenceEqual(pdf) && envFound[0].FileName == "INVOICE-10004.pdf" &&
        envFound[0].MimeType == "application/pdf");
    Check("CSV comes back byte for byte, with its name", envFound[2].Content!.SequenceEqual(Encoding.UTF8.GetBytes(csv)) && envFound[2].FileName == "hours.csv");

    const string plainXml = "<list><item>1</item></list>";
    var withXml = service.PrepareInvoice(customer, Request(AttachmentMode.Envelope,
        new AttachmentDto { FileName = "packing-list.xml", MimeType = "application/xml", Content = B64("<p:list xmlns:p=\"urn:example:packing\"><p:item>1</p:item></p:list>") },
        new AttachmentDto { FileName = "plain.xml", MimeType = "application/xml", Content = B64(plainXml) }));
    var xmlPayloads = XheSerializer.Create("out_xml", DateTimeOffset.UtcNow, seller, buyer, withXml.Ubl.Root!, withXml.DocumentTypeId,
        DbnaConstants.NoProcess, "Invoice", withXml.EnvelopeAttachments).Root!.Element(xha + "Payloads")!.Elements(xha + "Payload").ToList();
    Check("XML with a namespace is included as XML (one apex element)",
        xmlPayloads[1].Element(xha + "PayloadContent")!.Elements().Single().Name == XName.Get("list", "urn:example:packing"));
    Check("XML without a namespace is included as text (the XHE XSD only allows elements of another namespace)",
        !xmlPayloads[2].Element(xha + "PayloadContent")!.Elements().Any() && xmlPayloads[2].Element(xha + "PayloadContent")!.Value == plainXml);
    var xmlFound = Attachments.Find(null, RoundTrip(withXml));
    Check("Both XML attachments come back as XML files", xmlFound.Count == 2 && xmlFound[0].FileName == "packing-list.xml" &&
        XheSerializer.ParseXml(xmlFound[0].Content!).Root!.Name.LocalName == "list" &&
        Encoding.UTF8.GetString(xmlFound[1].Content!) == plainXml);
    Check("Malformed XML attachment is rejected with envelope", Errors(Request(AttachmentMode.Envelope,
        new AttachmentDto { FileName = "bad.xml", MimeType = "application/xml", Content = B64("<list>") })).Any(e => e.Contains("well-formed")));
    Check("Malformed XML attachment is fine embedded (sent as base64)", Errors(Request(AttachmentMode.Embedded,
        new AttachmentDto { FileName = "bad.xml", MimeType = "application/xml", Content = B64("<list>") })).Length == 0);

    // COMPASS_SAMPLE_DIR=<folder>: also write the generated documents, e.g. to check them against the UBL 2.3 / XHE XSDs.
    if (Environment.GetEnvironmentVariable("COMPASS_SAMPLE_DIR") is { Length: > 0 } dir)
    {
        Directory.CreateDirectory(dir);
        void Save(string name, XDocument d) => File.WriteAllBytes(Path.Combine(dir, name), XheSerializer.ToUtf8Bytes(d));
        Save("embedded.ubl.xml", embedded.Ubl);
        Save("embedded.xhe.xml", XheSerializer.Create("out_emb", DateTimeOffset.UtcNow, seller, buyer, embedded.Ubl.Root!,
            embedded.DocumentTypeId, DbnaConstants.NoProcess, "Invoice", embedded.EnvelopeAttachments));
        Save("envelope.ubl.xml", envelope.Ubl);
        Save("envelope.xhe.xml", xheDoc);
        Save("envelope-xml.xhe.xml", XheSerializer.Create("out_xml", DateTimeOffset.UtcNow, seller, buyer, withXml.Ubl.Root!,
            withXml.DocumentTypeId, DbnaConstants.NoProcess, "Invoice", withXml.EnvelopeAttachments));
        Console.WriteLine($"  (sample documents written to {dir})");
    }
    return Task.CompletedTask;
});

// ---------------------------------------------------------------------------------------------
await Section("Response documents (MLR and Receipt Acknowledgement)", () =>
{
    var now = DateTimeOffset.UtcNow;
    var ra = ResponseDocuments.ReceiptAcknowledgement("ra_1", buyer, seller, "INVOICE-10004", new DateOnly(2023, 3, 20), null, now);
    XNamespace cbc = Ns.Cbc, cac = Ns.Cac;
    Check("RA CustomizationID", ra.Root!.Element(cbc + "CustomizationID")!.Value == DbnaConstants.DocTypeReceiptAcknowledgement);
    Check("RA ResponseCode RECEIVED", ra.Descendants(cbc + "ResponseCode").Single().Value == "RECEIVED");

    var mlr = ResponseDocuments.MessageLevelResponse("mlr_1", ParticipantIdentifier.Parse("DUNS::111111111"),
        ParticipantIdentifier.Parse("DUNS::222222222"),
        [new MlrError(MlrReason.BusinessViolation, "Totals do not add up"), new MlrError(MlrReason.SyntaxViolation, "Bad XML")],
        [new MlrReference("AS4", "as4-1", null), new MlrReference("XHE", "xhe-1", seller, now)], now);
    Check("MLR CustomizationID", mlr.Root!.Element(cbc + "CustomizationID")!.Value == DbnaConstants.DocTypeMessageLevelResponse);
    Check("One DocumentResponse per error", mlr.Root.Elements(cac + "DocumentResponse").Count() == 2);
    Check("ResponseCode RE", mlr.Descendants(cbc + "ResponseCode").All(r => r.Value == "RE"));
    Check("References AS4 and XHE", mlr.Descendants(cbc + "DocumentTypeCode").Select(x => x.Value).Distinct().Order().SequenceEqual(["AS4", "XHE"]));
    var threw = false;
    try { ResponseDocuments.MessageLevelResponse("x", seller, buyer, [new MlrError("BV", "x")], [], now); } catch (ArgumentException) { threw = true; }
    Check("MLR without AS4 reference is refused", threw);
    return Task.CompletedTask;
});

// ---------------------------------------------------------------------------------------------
await Section("Response document type spellings (profiles vs. Access Points such as Avalara)", () =>
{
    Check("Every Receipt Acknowledgement spelling is recognized",
        DbnaConstants.ReceiptAcknowledgementSpellings.All(DbnaConstants.IsReceiptAcknowledgement) &&
        DbnaConstants.IsReceiptAcknowledgement(DbnaConstants.DocTypeReceiptAcknowledgementAlt.ToUpperInvariant()));
    Check("Every MLR spelling is recognized", DbnaConstants.MessageLevelResponseSpellings.All(DbnaConstants.IsMessageLevelResponse));
    Check("An invoice is neither", !DbnaConstants.IsReceiptAcknowledgement(DbnaConstants.DocTypeCoreInvoice) &&
        !DbnaConstants.IsMessageLevelResponse(DbnaConstants.DocTypeCoreInvoice));
    Check("Invoices have a single spelling", DbnaConstants.SpellingsOf(DbnaConstants.DocTypeCoreInvoice).Count == 1);

    // The ServiceGroup of DUNS::000000012 on the Test network (Avalara), as seen on 2026-11-10.
    string[] avalara =
    [
        DbnaConstants.DocTypeCoreCreditNote, DbnaConstants.DocTypeCoreInvoice, DbnaConstants.DocTypeExtendedInvoiceEmbedded,
        DbnaConstants.DocTypeMessageLevelResponseAlt, DbnaConstants.DocTypeReceiptAcknowledgementAlt
    ];
    Check("Receipt Acknowledgement is sent in Avalara's spelling",
        DbnaConstants.FindRegisteredSpelling(DbnaConstants.DocTypeReceiptAcknowledgement, avalara) == DbnaConstants.DocTypeReceiptAcknowledgementAlt);
    Check("MLR is sent in Avalara's spelling",
        DbnaConstants.FindRegisteredSpelling(DbnaConstants.DocTypeMessageLevelResponse, avalara) == DbnaConstants.DocTypeMessageLevelResponseAlt);
    Check("The profile's spelling wins when both are registered",
        DbnaConstants.FindRegisteredSpelling(DbnaConstants.DocTypeReceiptAcknowledgement,
            [DbnaConstants.DocTypeReceiptAcknowledgementAlt, DbnaConstants.DocTypeReceiptAcknowledgement]) == DbnaConstants.DocTypeReceiptAcknowledgement);
    Check("The receiver's exact casing is used", DbnaConstants.FindRegisteredSpelling(DbnaConstants.DocTypeCoreInvoice,
        [DbnaConstants.DocTypeCoreInvoice.ToLowerInvariant()]) == DbnaConstants.DocTypeCoreInvoice.ToLowerInvariant());
    Check("Unregistered type → null", DbnaConstants.FindRegisteredSpelling(DbnaConstants.DocTypeReceiptAcknowledgement,
        [DbnaConstants.DocTypeCoreInvoice]) is null);

    var ra = ResponseDocuments.ReceiptAcknowledgement("ra_2", buyer, seller, "INV-1", null, null, DateTimeOffset.UtcNow);
    var xhe = XheSerializer.ToUtf8Bytes(XheSerializer.Create("ra_2", DateTimeOffset.UtcNow, buyer, seller, ra.Root!,
        DbnaConstants.DocTypeReceiptAcknowledgement, DbnaConstants.NoProcess, null));
    var rewritten = XheSerializer.Parse(XheSerializer.ParseXml(
        OutboundDispatcher.ReplaceDocumentType(xhe, DbnaConstants.DocTypeReceiptAcknowledgement, DbnaConstants.DocTypeReceiptAcknowledgementAlt)));
    XNamespace cbc = Ns.Cbc;
    Check("Rewrite changes the XHE payload type", rewritten.Principal.DocumentTypeId == DbnaConstants.DocTypeReceiptAcknowledgementAlt,
        rewritten.Principal.DocumentTypeId);
    Check("Rewrite changes the document's CustomizationID",
        rewritten.Principal.XmlContent!.Element(cbc + "CustomizationID")!.Value == DbnaConstants.DocTypeReceiptAcknowledgementAlt);

    var registered = RegistrationOptions.DefaultDocumentTypes;
    Check("Registration covers MLR and both response spellings",
        registered.Contains(DbnaConstants.DocTypeMessageLevelResponse) && registered.Contains(DbnaConstants.DocTypeMessageLevelResponseAlt) &&
        registered.Contains(DbnaConstants.DocTypeReceiptAcknowledgement) && registered.Contains(DbnaConstants.DocTypeReceiptAcknowledgementAlt));
    return Task.CompletedTask;
});

// ---------------------------------------------------------------------------------------------
await Section("SMP 2.0 client: XML signature (C14N 1.1) and endpoint parsing", async () =>
{
    using var rsa = RSA.Create(2048);
    var req = new CertificateRequest("CN=smp.test.example, O=Test SMP, C=US", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var smpCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    using var apRsa = RSA.Create(2048);
    using var apCert = new CertificateRequest("CN=PDB000123, O=Test AP, C=US", apRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

    var today = DateTime.UtcNow;
    var metadataXml = $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <ServiceMetadata xmlns="http://docs.oasis-open.org/bdxr/ns/SMP/2/ServiceMetadata"
            xmlns:sma="http://docs.oasis-open.org/bdxr/ns/SMP/2/AggregateComponents"
            xmlns:smb="http://docs.oasis-open.org/bdxr/ns/SMP/2/BasicComponents">
          <smb:SMPVersionID>2.0</smb:SMPVersionID>
          <smb:ID schemeID="bdx-docid-qns">{DbnaConstants.DocTypeCoreInvoice}</smb:ID>
          <smb:ParticipantID schemeID="GLN">9977554433221</smb:ParticipantID>
          <sma:ProcessMetadata>
            <sma:Process><smb:ID>bdx:noprocess</smb:ID></sma:Process>
            <sma:Endpoint>
              <smb:TransportProfileID>bdxr-as4-1.0#dbnalliance-1.0</smb:TransportProfileID>
              <smb:Description>AS4 access point</smb:Description>
              <smb:Contact>as4-ap@example.com</smb:Contact>
              <smb:AddressURI>https://as4.example.com/as4</smb:AddressURI>
              <sma:Certificate>
                <smb:TypeCode>bdxr-as4-signing-encryption</smb:TypeCode>
                <smb:ActivationDate>{today.AddDays(-1):yyyy-MM-dd}Z</smb:ActivationDate>
                <smb:ExpirationDate>{today.AddDays(300):yyyy-MM-dd}Z</smb:ExpirationDate>
                <smb:ContentBinaryObject mimeCode="application/base64">{Convert.ToBase64String(apCert.RawData)}</smb:ContentBinaryObject>
              </sma:Certificate>
            </sma:Endpoint>
          </sma:ProcessMetadata>
        </ServiceMetadata>
        """;

    // Sign the way OASIS SMP 2.0 5.6.2.1 / the DBNAlliance SMP profile Appendix B describe it.
    var doc = new XmlDocument { PreserveWhitespace = true };
    doc.LoadXml(metadataXml);
    _ = typeof(SmpClient).TypeHandle; // ensure the C14N 1.1 alias is registered
    System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(SmpClient).TypeHandle);
    var signer = new SignedXml(doc) { SigningKey = rsa };
    signer.SignedInfo!.CanonicalizationMethod = SmpClient.C14N11;
    signer.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
    var reference = new Reference("") { DigestMethod = SignedXml.XmlDsigSHA256Url };
    reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
    signer.AddReference(reference);
    var keyInfo = new KeyInfo();
    keyInfo.AddClause(new KeyInfoX509Data(smpCert));
    signer.KeyInfo = keyInfo;
    signer.ComputeSignature();
    doc.DocumentElement!.AppendChild(doc.ImportNode(signer.GetXml(), true));
    var signedXml = doc.OuterXml;
    Check("Signature uses the C14N 1.1 algorithm URI", signedXml.Contains(SmpClient.C14N11));

    var serviceGroupXml = $"""
        <ServiceGroup xmlns="http://docs.oasis-open.org/bdxr/ns/SMP/2/ServiceGroup"
            xmlns:sma="http://docs.oasis-open.org/bdxr/ns/SMP/2/AggregateComponents"
            xmlns:smb="http://docs.oasis-open.org/bdxr/ns/SMP/2/BasicComponents">
          <smb:SMPVersionID>2.0</smb:SMPVersionID>
          <smb:ParticipantID schemeID="GLN">9977554433221</smb:ParticipantID>
          <sma:ServiceReference>
            <smb:ID schemeID="bdx-docid-qns" schemeName="QName/Subtype Identifier">{DbnaConstants.DocTypeCoreInvoice}</smb:ID>
            <sma:Process><smb:ID>bdx:noprocess</smb:ID></sma:Process>
          </sma:ServiceReference>
        </ServiceGroup>
        """;

    var requested = new List<string>();
    var handler = new StubHandler(r =>
    {
        requested.Add(r.RequestUri!.AbsoluteUri);
        var path = r.RequestUri!.AbsolutePath;
        var body = path.Contains("/services/") ? signedXml : serviceGroupXml;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };
    });
    var smp = new SmpClient(new HttpClient(handler), options, NullLogger<SmpClient>.Instance);

    var verify = new XmlDocument { PreserveWhitespace = true };
    verify.LoadXml(signedXml);
    var (valid, trusted, subject) = smp.VerifySignature(verify);
    Check("Valid signature verifies", valid, subject);
    Check("Signer not trusted without trust anchors", !trusted);

    var tampered = new XmlDocument { PreserveWhitespace = true };
    tampered.LoadXml(signedXml.Replace("https://as4.example.com/as4", "https://evil.example.com/as4"));
    Check("Tampered endpoint URL breaks the signature", !smp.VerifySignature(tampered).Valid);

    var group = await smp.GetServiceGroupAsync("https://smp.test.example", buyer, CancellationToken.None);
    Check("ServiceGroup lists the Core Invoice", group.Single().DocumentTypeId == DbnaConstants.DocTypeCoreInvoice);
    Check("ServiceGroup URL uses /bdxr-smp-2/ and percent-encoded identifier",
        requested[0] == "https://smp.test.example/bdxr-smp-2/GLN%3A%3A9977554433221", requested[0]);

    var md = await smp.GetServiceMetadataAsync("https://smp.test.example", buyer, "bdx-docid-qns", DbnaConstants.DocTypeCoreInvoice, CancellationToken.None);
    Check("ServiceMetadata URL", requested[1].StartsWith("https://smp.test.example/bdxr-smp-2/GLN%3A%3A9977554433221/services/bdx-docid-qns%3A%3Aurn%3Aoasis"), requested[1]);
    Check("Endpoint parsed", md!.Endpoints.Single().AddressUri == "https://as4.example.com/as4");
    Check("Endpoint certificate parsed and currently valid",
        md.Endpoints[0].Certificates.Single().IsCurrentlyValid(DateOnly.FromDateTime(DateTime.UtcNow)));

    var strict = Options.Create(new CompassOptions { Discovery = { AllowUntrustedSmpSigner = false } });
    var strictClient = new SmpClient(new HttpClient(handler), strict, NullLogger<SmpClient>.Instance);
    var refused = false;
    try { await strictClient.GetServiceMetadataAsync("https://smp.test.example", buyer, "bdx-docid-qns", DbnaConstants.DocTypeCoreInvoice, CancellationToken.None); }
    catch (SmpException) { refused = true; }
    Check("Untrusted signer refused when AllowUntrustedSmpSigner=false", refused);

    var anchorFile = Path.Combine(Path.GetTempPath(), $"compass-test-anchor-{Guid.NewGuid():N}.cer");
    await File.WriteAllBytesAsync(anchorFile, smpCert.RawData);
    var anchored = Options.Create(new CompassOptions { Discovery = { AllowUntrustedSmpSigner = false, SmpTrustAnchorFiles = [anchorFile] } });
    var anchoredClient = new SmpClient(new HttpClient(handler), anchored, NullLogger<SmpClient>.Instance);
    var md2 = await anchoredClient.GetServiceMetadataAsync("https://smp.test.example", buyer, "bdx-docid-qns", DbnaConstants.DocTypeCoreInvoice, CancellationToken.None);
    Check("Signer chained to a configured trust anchor is trusted", md2!.SignerTrusted);
    File.Delete(anchorFile);
});

// ---------------------------------------------------------------------------------------------
await Section("Webhook signatures and AS4 gateway report parsing", () =>
{
    var sig = WebhookService.Sign("whsec_test", 1700000000, "{\"a\":1}");
    var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("whsec_test"), Encoding.UTF8.GetBytes("1700000000.{\"a\":1}"))).ToLowerInvariant();
    Check("Signature header format", sig == $"t=1700000000,v1={expected}");

    var transport = new Phase4GatewayTransport(new HttpClient(), options, NullLogger<Phase4GatewayTransport>.Instance);
    var ok = transport.ParseReport("""{"overallSuccess":true,"sendingSuccess":true,"as4MessageId":"abc@phase4","c3EndpointUrl":"https://ap/as4","c3CertSubjectCN":"PDB000123"}""");
    Check("Successful phase4 report", ok.Success && ok.As4MessageId == "abc@phase4" && ok.ReceiverAccessPoint == "PDB000123");
    var ebms = transport.ParseReport("""{"overallSuccess":false,"as4ResponseErrors":[{"errorCode":"EBMS:0004","shortDescription":"Other","errorDetails":"Invalid"}]}""");
    Check("ebMS error → permanent failure", !ebms.Success && ebms.Permanent && ebms.Error!.Contains("EBMS:0004"));
    var transient = transport.ParseReport("""{"overallSuccess":false,"sendingException":{"class":"java.net.ConnectException","message":"Connection refused"}}""");
    Check("Connection problem → transient failure", !transient.Success && !transient.Permanent && transient.Error == "Connection refused");
    return Task.CompletedTask;
});

await Section("Phase4 gateway bridge request (Compass → /compass/send)", async () =>
{
    HttpRequestMessage? seen = null;
    byte[]? body = null;
    var handler = new StubHandler(r =>
    {
        seen = r;
        body = r.Content!.ReadAsByteArrayAsync().Result;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"overallSuccess":true,"as4MessageId":"m1@phase4","c3EndpointUrl":"https://ap/as4"}""")
        };
    });
    var gwOptions = Options.Create(new CompassOptions { Transport = { Phase4BaseUrl = "http://gw:8080/", Phase4Token = "tok" } });
    var transport = new Phase4GatewayTransport(new HttpClient(handler), gwOptions, NullLogger<Phase4GatewayTransport>.Instance);
    var xhe = Encoding.UTF8.GetBytes("<XHE/>");
    var result = await transport.SendAsync(new TransportRequest("out_1", seller, buyer, DbnaConstants.DocTypeCoreInvoice,
        DbnaConstants.NoProcess, "out_1", xhe, null), CancellationToken.None);
    string H(string name) => seen!.Headers.GetValues(name).Single();
    Check("Posts to {base}/compass/send", seen!.RequestUri!.ToString() == "http://gw:8080/compass/send", seen.RequestUri.ToString());
    Check("Token and identifier headers", H("X-Token") == "tok" && H("X-Compass-Sender") == "US:EIN::224466889" &&
        H("X-Compass-Receiver") == "GLN::9977554433221" && H("X-Compass-Process") == "bdx:noprocess");
    Check("Document type header carries the scheme", H("X-Compass-DocType") == $"bdx-docid-qns::{DbnaConstants.DocTypeCoreInvoice}");
    Check("Body is the XHE envelope", body!.SequenceEqual(xhe));
    Check("Success report mapped", result.Success && result.As4MessageId == "m1@phase4");
});

Console.WriteLine();
Console.WriteLine(failures == 0 ? $"All {passed} checks passed." : $"{failures} check(s) FAILED, {passed} passed.");
return failures == 0 ? 0 : 1;

sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(respond(request));
}
