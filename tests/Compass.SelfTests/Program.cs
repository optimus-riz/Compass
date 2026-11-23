// Dependency-free self tests for Compass. Run from the repository root:
//   dotnet run --project tests/Compass.SelfTests
// Exit code 0 means every check passed.

using System.Buffers.Binary;
using System.Globalization;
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
using Compass.Api.Storage.Sql;
using Compass.Api.Transport;
using Compass.Api.Ubl;
using Compass.Api.Xhe;
using System.Security.Claims;
using Compass.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// As Compass.Api does: invariant culture regardless of this machine's regional settings.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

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

// ---------------------------------------------------------------------------------------------
// Storage: the same contract checks run against the JSON store and, when COMPASS_TEST_SQL holds a SQL Server
// connection string (e.g. "Server=.;Trusted_Connection=True;TrustServerCertificate=True"), against SQL Server
// in a throw-away database that the test creates, migrates and drops.
async Task StoreContract(string label, ICompassStore store)
{
    var t0 = new DateTimeOffset(2026, 11, 20, 10, 15, 30, TimeSpan.FromHours(-5)).AddTicks(1234567);

    // Partners
    var ptn = new Partner { Name = "Optimus", ContactEmail = "it@optimus.example", ApiKeyHash = "hash-ptn", ApiKeyPrefix = "cpk_test_pppp", CreatedAt = t0,
        WebhookUrl = "https://optimus.example/compass/events" };
    var ptn2 = new Partner { Name = "Other app", ApiKeyHash = "hash-ptn2", ApiKeyPrefix = "cpk_test_qqqq", CreatedAt = t0.AddMinutes(1) };
    await store.SavePartnerAsync(ptn);
    await store.SavePartnerAsync(ptn2);
    var rp = await store.GetPartnerAsync(ptn.Id);
    Check($"{label}: partner round trip keeps every field", rp is not null && rp.Name == "Optimus" && rp.ContactEmail == ptn.ContactEmail &&
        rp.ApiKeyHash == "hash-ptn" && rp.ApiKeyPrefix == "cpk_test_pppp" && rp.Active && rp.CreatedAt == t0 && rp.CreatedAt.Offset == t0.Offset &&
        rp.WebhookUrl == ptn.WebhookUrl && rp.WebhookSecret == ptn.WebhookSecret && rp.WebhookSecret.StartsWith("whsec_"));
    Check($"{label}: find partner by key hash (exact)", (await store.FindPartnerByApiKeyHashAsync("hash-ptn2"))?.Id == ptn2.Id &&
        await store.FindPartnerByApiKeyHashAsync("HASH-PTN2") is null && await store.GetPartnerAsync("ptn_missing") is null);
    rp!.Active = false;
    rp.Name = "Optimus Inc";
    await store.SavePartnerAsync(rp);
    Check($"{label}: partner update (disable) saved; partners listed oldest first",
        (await store.GetPartnerAsync(ptn.Id)) is { Active: false, Name: "Optimus Inc" } &&
        (await store.ListPartnersAsync()).Select(x => x.Id).SequenceEqual([ptn.Id, ptn2.Id]));

    // Customers
    var a = new Customer { Name = "Seller A", ParticipantId = "US:EIN::224466889", ApiKeyHash = "hash-a", ApiKeyPrefix = "cmp_test_aaaa",
        ContactEmail = "a@example.com", WebhookUrl = "https://a.example/hook", AutoReceiptAcknowledgement = false, CreatedAt = t0,
        Registration = { SmlRegistered = true, LastAttemptAt = t0, LastError = "none", SmpDocumentTypes = ["t1", "t2", "t3"] } };
    var b = new Customer { Name = "Buyer B", ParticipantId = "GLN::9977554433221", ApiKeyHash = "hash-b", ApiKeyPrefix = "cmp_test_bbbb",
        CreatedAt = t0.AddMinutes(1), PartnerId = ptn.Id };
    await store.SaveCustomerAsync(a);
    await store.SaveCustomerAsync(b);
    var ra = await store.GetCustomerAsync(a.Id);
    Check($"{label}: customer round trip keeps every field", ra is not null && ra.Name == a.Name && ra.ParticipantId == a.ParticipantId &&
        ra.ContactEmail == a.ContactEmail && ra.ApiKeyHash == a.ApiKeyHash && ra.ApiKeyPrefix == a.ApiKeyPrefix && ra.WebhookUrl == a.WebhookUrl &&
        ra.WebhookSecret == a.WebhookSecret && ra.AutoReceiptAcknowledgement == false && ra.Active && ra.CreatedAt == t0 &&
        ra.CreatedAt.Offset == t0.Offset && ra.Registration.SmlRegistered && ra.Registration.LastAttemptAt == t0 &&
        ra.Registration.LastError == "none" && ra.Registration.SmpDocumentTypes.SequenceEqual(["t1", "t2", "t3"]));
    Check($"{label}: find by API key hash", (await store.FindCustomerByApiKeyHashAsync("hash-b"))?.Id == b.Id);
    Check($"{label}: API key hash match is exact", await store.FindCustomerByApiKeyHashAsync("HASH-B") is null);
    Check($"{label}: find by participant ignores case", (await store.FindCustomerByParticipantAsync("us:ein::224466889"))?.Id == a.Id);
    Check($"{label}: unknown customer is null", await store.GetCustomerAsync("cus_missing") is null);
    Check($"{label}: customers listed oldest first", (await store.ListCustomersAsync()).Select(c => c.Id).SequenceEqual([a.Id, b.Id]));
    Check($"{label}: customer keeps its partner; list by partner shows only that partner's customers",
        (await store.GetCustomerAsync(b.Id))?.PartnerId == ptn.Id && (await store.GetCustomerAsync(a.Id))?.PartnerId is null &&
        (await store.ListCustomersAsync(ptn.Id)).Select(c => c.Id).SequenceEqual([b.Id]) &&
        (await store.ListCustomersAsync(ptn2.Id)).Count == 0);

    ra!.Name = "changed but not saved";
    Check($"{label}: reads are copies", (await store.GetCustomerAsync(a.Id))!.Name == "Seller A");

    ra.Registration.SmpDocumentTypes = ["t3", "t1", "t4", "t5"];
    ra.Active = false;
    ra.WebhookUrl = null;
    await store.SaveCustomerAsync(ra);
    var grown = await store.GetCustomerAsync(a.Id);
    Check($"{label}: update keeps the new document type list and order", grown!.Registration.SmpDocumentTypes.SequenceEqual(["t3", "t1", "t4", "t5"]) &&
        !grown.Active && grown.WebhookUrl is null && grown.Name == "changed but not saved");
    grown.Registration.SmpDocumentTypes = ["t9"];
    await store.SaveCustomerAsync(grown);
    Check($"{label}: shrinking the document type list", (await store.GetCustomerAsync(a.Id))!.Registration.SmpDocumentTypes.SequenceEqual(["t9"]));
    grown.Registration.SmpDocumentTypes = [];
    await store.SaveCustomerAsync(grown);
    Check($"{label}: emptying the document type list", (await store.GetCustomerAsync(a.Id))!.Registration.SmpDocumentTypes.Count == 0);

    // Outbound
    var o1 = new OutboundMessage { CustomerId = a.Id, SenderId = a.ParticipantId, ReceiverId = b.ParticipantId, DocumentTypeId = "dt",
        ProcessId = "p", DocumentNumber = "INV-1", IdempotencyKey = "Key-1", CreatedAt = t0, NextAttemptAt = t0 };
    o1.XheHeaderId = o1.Id;
    var o2 = new OutboundMessage { CustomerId = a.Id, SenderId = a.ParticipantId, ReceiverId = b.ParticipantId, DocumentTypeId = "dt",
        ProcessId = "p", Status = OutboundStatus.Retrying, CreatedAt = t0.AddMinutes(1), NextAttemptAt = t0.AddMinutes(10) };
    o2.XheHeaderId = o2.Id;
    // A Message Level Response sent by the Access Point itself: no customer, replying to a message that was never stored.
    var mlr = new OutboundMessage { CustomerId = "", Kind = "message-level-response", SenderId = "US:EIN::301343345", ReceiverId = "US:EIN::999",
        DocumentTypeId = "mlr", ProcessId = "p", InReplyTo = "a1b2c3d4-0000-1111-2222-333344445555@phase4.sending-access-point.example.com",
        CreatedAt = t0.AddMinutes(2), NextAttemptAt = t0.AddHours(1) };
    mlr.XheHeaderId = mlr.Id;
    await store.SaveOutboundAsync(o1);
    await store.SaveOutboundAsync(o2);
    await store.SaveOutboundAsync(mlr);
    var ro1 = await store.GetOutboundAsync(o1.Id);
    Check($"{label}: outbound round trip", ro1 is not null && ro1.Status == OutboundStatus.Queued && ro1.CreatedAt == t0 &&
        ro1.DocumentNumber == "INV-1" && ro1.IdempotencyKey == "Key-1" && ro1.XheHeaderId == o1.Id);
    Check($"{label}: Access Point MLR (no customer, AS4 id as reply-to) is stored", (await store.GetOutboundAsync(mlr.Id))?.InReplyTo == mlr.InReplyTo);
    Check($"{label}: idempotency key found", (await store.FindOutboundByIdempotencyKeyAsync(a.Id, "Key-1"))?.Id == o1.Id);
    Check($"{label}: idempotency key match is exact", await store.FindOutboundByIdempotencyKeyAsync(a.Id, "key-1") is null &&
        await store.FindOutboundByIdempotencyKeyAsync(b.Id, "Key-1") is null);
    Check($"{label}: outbound by XHE header (sender ignores case)", (await store.FindOutboundByXheHeaderAsync("us:ein::224466889", o1.Id))?.Id == o1.Id &&
        await store.FindOutboundByXheHeaderAsync(a.ParticipantId, o1.Id.ToUpperInvariant()) is null);
    Check($"{label}: outbound listed newest first, per customer", (await store.ListOutboundAsync(a.Id, 10)).Select(m => m.Id).SequenceEqual([o2.Id, o1.Id]));
    Check($"{label}: outbound list for everyone with a limit", (await store.ListOutboundAsync(null, 2)).Select(m => m.Id).SequenceEqual([mlr.Id, o2.Id]));
    Check($"{label}: due outbound = queued or retrying and due, soonest first",
        (await store.GetDueOutboundAsync(t0.AddMinutes(30), 10)).Select(m => m.Id).SequenceEqual([o1.Id, o2.Id]));
    ro1!.Status = OutboundStatus.Sent;
    ro1.Attempts = 1;
    ro1.SentAt = t0.AddSeconds(5);
    ro1.As4MessageId = "as4-1";
    ro1.TransportReport = new string('r', 20000);
    await store.SaveOutboundAsync(ro1);
    var sent = await store.GetOutboundAsync(o1.Id);
    Check($"{label}: outbound update overwrites the record", sent!.Status == OutboundStatus.Sent && sent.Attempts == 1 &&
        sent.SentAt == t0.AddSeconds(5) && sent.As4MessageId == "as4-1" && sent.TransportReport!.Length == 20000);
    Check($"{label}: sent message is no longer due", (await store.GetDueOutboundAsync(t0.AddDays(1), 10)).All(m => m.Id != o1.Id));

    // Inbound
    var i1 = new InboundMessage { CustomerId = b.Id, SenderId = a.ParticipantId, ReceiverId = b.ParticipantId, DocumentTypeId = "dt",
        DocumentNumber = "INV-1", DocumentIssueDate = new DateOnly(2026, 11, 20), XheHeaderId = "xhe-1", Kind = "invoice", ReceivedAt = t0,
        RelatedOutboundId = o1.Id };
    var i2 = new InboundMessage { CustomerId = null, SenderId = "US:EIN::999", ReceiverId = "US:EIN::301343345", XheHeaderId = "xhe-2",
        Kind = "message-level-response", Status = InboundStatus.Delivered, ReceivedAt = t0.AddMinutes(1) };
    await store.SaveInboundAsync(i1);
    await store.SaveInboundAsync(i2);
    var ri1 = await store.GetInboundAsync(i1.Id);
    Check($"{label}: inbound round trip", ri1 is not null && ri1.DocumentIssueDate == new DateOnly(2026, 11, 20) && ri1.ReceivedAt == t0 &&
        ri1.RelatedOutboundId == o1.Id && ri1.Kind == "invoice" && ri1.Status == InboundStatus.Received);
    Check($"{label}: inbound without a customer is stored", (await store.GetInboundAsync(i2.Id))?.CustomerId is null);
    Check($"{label}: inbound by sender + XHE header", (await store.FindInboundAsync("us:ein::224466889", "xhe-1"))?.Id == i1.Id &&
        await store.FindInboundAsync("US:EIN::224466889", "XHE-1") is null);
    Check($"{label}: inbound list filters by customer and status", (await store.ListInboundAsync(b.Id, null, 10)).Single().Id == i1.Id &&
        (await store.ListInboundAsync(null, InboundStatus.Delivered, 10)).Single().Id == i2.Id &&
        (await store.ListInboundAsync(null, null, 10)).Select(m => m.Id).SequenceEqual([i2.Id, i1.Id]));
    ri1!.Status = InboundStatus.Acknowledged;
    ri1.AcknowledgedAt = t0.AddMinutes(3);
    await store.SaveInboundAsync(ri1);
    Check($"{label}: inbound update", (await store.GetInboundAsync(i1.Id))!.Status == InboundStatus.Acknowledged);

    // Webhooks
    var w1 = new WebhookDelivery { CustomerId = b.Id, EventType = "invoice.received", Payload = "{\"x\":1}", RelatedId = i1.Id,
        CreatedAt = t0, NextAttemptAt = t0 };
    var w2 = new WebhookDelivery { CustomerId = b.Id, EventType = "document.acknowledged", Payload = "{}", CreatedAt = t0.AddMinutes(1),
        NextAttemptAt = t0.AddHours(2) };
    await store.SaveWebhookAsync(w1);
    await store.SaveWebhookAsync(w2);
    var rw = await store.GetWebhookAsync(w1.Id);
    Check($"{label}: webhook round trip", rw is not null && rw.Payload == "{\"x\":1}" && rw.Status == WebhookStatus.Pending && rw.RelatedId == i1.Id);
    Check($"{label}: due webhooks", (await store.GetDueWebhooksAsync(t0.AddMinutes(5), 10)).Single().Id == w1.Id);
    Check($"{label}: webhooks listed newest first", (await store.ListWebhooksAsync(b.Id, 10)).Select(w => w.Id).SequenceEqual([w2.Id, w1.Id]));
    rw!.Status = WebhookStatus.Delivered;
    rw.LastStatusCode = 200;
    await store.SaveWebhookAsync(rw);
    Check($"{label}: delivered webhook is no longer due", (await store.GetDueWebhooksAsync(t0.AddDays(1), 10)).Single().Id == w2.Id);
    var wp1 = new WebhookDelivery { CustomerId = b.Id, PartnerId = ptn.Id, EventType = "invoice.received", Payload = "{}", CreatedAt = t0,
        Status = WebhookStatus.Delivered };
    var wp2 = new WebhookDelivery { CustomerId = null, PartnerId = ptn.Id, EventType = "webhook.test", Payload = "{}", CreatedAt = t0.AddMinutes(2),
        Status = WebhookStatus.Delivered };
    await store.SaveWebhookAsync(wp1);
    await store.SaveWebhookAsync(wp2);
    Check($"{label}: partner deliveries listed for the partner (newest first), a test event has no customer",
        (await store.ListPartnerWebhooksAsync(ptn.Id, 10)).Select(w => w.Id).SequenceEqual([wp2.Id, wp1.Id]) &&
        (await store.GetWebhookAsync(wp2.Id)) is { CustomerId: null } && (await store.ListPartnerWebhooksAsync(ptn2.Id, 10)).Count == 0);
    Check($"{label}: a customer's own delivery list leaves out what went to its partner",
        (await store.ListWebhooksAsync(b.Id, 10)).Select(w => w.Id).SequenceEqual([w2.Id, w1.Id]));

    // Documents
    var bytes = RandomNumberGenerator.GetBytes(4096);
    await store.SaveDocumentAsync($"{o1.Id}.xhe.xml", bytes);
    Check($"{label}: documents saved as files and read back", (await store.ReadDocumentAsync($"{o1.Id}.xhe.xml"))!.SequenceEqual(bytes) &&
        await store.ReadDocumentAsync("missing.xml") is null);

    // Delete
    await store.DeleteCustomerAsync(b.Id);
    Check($"{label}: deleted customer is gone from the API", await store.GetCustomerAsync(b.Id) is null &&
        await store.FindCustomerByApiKeyHashAsync("hash-b") is null && await store.FindCustomerByParticipantAsync(b.ParticipantId) is null &&
        (await store.ListCustomersAsync()).All(c => c.Id != b.Id));
    Check($"{label}: deleted customer's messages and webhooks stay", await store.GetInboundAsync(i1.Id) is not null &&
        (await store.ListWebhooksAsync(b.Id, 10)).Count == 2);
    var again = new Customer { Name = "Buyer B again", ParticipantId = b.ParticipantId, ApiKeyHash = "hash-b2", ApiKeyPrefix = "cmp_test_cccc" };
    await store.SaveCustomerAsync(again);
    Check($"{label}: a deleted customer's participant can be onboarded again", (await store.FindCustomerByParticipantAsync(b.ParticipantId))?.Id == again.Id);
    await store.DeleteCustomerAsync("cus_missing");
    Check($"{label}: deleting an unknown customer does nothing", (await store.ListCustomersAsync()).Count == 2);
}

await Section("Storage: JSON store", async () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "compass-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        await StoreContract("JSON", new JsonFileStore(Options.Create(new CompassOptions { DataDirectory = dir })));
        var reloaded = new JsonFileStore(Options.Create(new CompassOptions { DataDirectory = dir }));
        Check("JSON: data survives a restart", (await reloaded.ListCustomersAsync()).Count == 2);
    }
    finally { Directory.Delete(dir, recursive: true); }
});

await Section("Audit trail (no database)", async () =>
{
    var a = new Customer { Name = "A", ContactEmail = "a@x.example", WebhookUrl = "https://a.example/hook" };
    var before = AuditTrail.Snapshot(a);
    Check("Audit: no entry when nothing changed", AuditTrail.Changes(before, AuditTrail.Snapshot(a)) is null);
    a.Name = "A2"; a.Active = false; a.WebhookSecret = "whsec_new";
    var changes = AuditTrail.Changes(before, AuditTrail.Snapshot(a));
    var text = System.Text.Json.JsonSerializer.Serialize(changes);
    Check("Audit: only the changed fields, as from/to; secrets are not part of the snapshot",
        changes is not null && changes.Keys.Order().SequenceEqual(["active", "name"]) &&
        text.Contains("\"from\":\"A\"") && text.Contains("\"to\":\"A2\"") && !text.Contains("whsec"), text);

    var trail = new AuditTrail(new ThrowingAuditLog(), new HttpContextAccessor(), NullLogger<AuditTrail>.Instance);
    var threw = false;
    try { await trail.RecordAsync(AuditActions.CustomerUpdated, AuditTargets.Customer, "cus_x"); } catch { threw = true; }
    Check("Audit: a failure to write the entry does not fail the request (it is logged)", !threw);

    var none = new AuditTrail(new NullAuditLog(), new HttpContextAccessor(), NullLogger<AuditTrail>.Instance);
    await none.RecordAsync(AuditActions.CustomerUpdated, AuditTargets.Customer, "cus_x");
    Check("Audit: JSON storage has no audit log", !new NullAuditLog().IsEnabled && (await new NullAuditLog().ListAsync(new AuditQuery())).Count == 0);
});

await Section("Webhooks: who receives a customer's events", async () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "compass-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new JsonFileStore(Options.Create(new CompassOptions { DataDirectory = dir }));
        var service = new WebhookService(store, Options.Create(new CompassOptions()), NullLogger<WebhookService>.Instance);
        var partner = new Partner { Name = "Optimus", ApiKeyHash = "h", ApiKeyPrefix = "p" };
        await store.SavePartnerAsync(partner);
        // A partner customer with a URL of its own (set before this rule existed): it must not be used.
        var buyer = new Customer { Name = "Buyer", ParticipantId = "GLN::1234567890123", PartnerId = partner.Id, WebhookUrl = "https://buyer.example/hook" };
        var direct = new Customer { Name = "Direct", ParticipantId = "DUNS::123456789", WebhookUrl = "https://direct.example/hook" };

        Check("Partner without a webhook URL: no event queued (the customer's own URL is not used)",
            await service.EnqueueAsync(buyer, WebhookEvents.InvoiceReceived, new { }, "in_1") is null &&
            await service.EnqueuePartnerTestAsync(partner) is null);

        partner.WebhookUrl = "https://optimus.example/compass/events";
        await store.SavePartnerAsync(partner);
        var d = await service.EnqueueAsync(buyer, WebhookEvents.InvoiceReceived, new { documentNumber = "INV-1" }, "in_1");
        var payload = System.Text.Json.JsonDocument.Parse(d!.Payload).RootElement;
        Check("Partner customer's event goes to the partner, saying which customer it is about",
            d.PartnerId == partner.Id && d.CustomerId == buyer.Id && payload.GetProperty("type").GetString() == "invoice.received" &&
            payload.GetProperty("customer").GetProperty("id").GetString() == buyer.Id &&
            payload.GetProperty("customer").GetProperty("participantId").GetString() == buyer.ParticipantId &&
            payload.GetProperty("data").GetProperty("documentNumber").GetString() == "INV-1", d.Payload);

        var own = await service.EnqueueAsync(direct, WebhookEvents.DocumentSent, new { }, null);
        Check("Customer without a partner: event goes to its own webhook, as before", own is { PartnerId: null } && own.CustomerId == direct.Id);

        var test = await service.EnqueuePartnerTestAsync(partner);
        var testPayload = System.Text.Json.JsonDocument.Parse(test!.Payload).RootElement;
        Check("Partner test event: no customer", test.CustomerId is null && test.PartnerId == partner.Id &&
            !testPayload.TryGetProperty("customer", out _) && testPayload.GetProperty("type").GetString() == "webhook.test");
    }
    finally { Directory.Delete(dir, recursive: true); }
});

var sqlServer = Environment.GetEnvironmentVariable("COMPASS_TEST_SQL");
if (string.IsNullOrWhiteSpace(sqlServer))
{
    Console.WriteLine("Storage: SQL Server");
    Console.WriteLine("  SKIP  set COMPASS_TEST_SQL to a SQL Server connection string to run the SQL Server checks");
}
else
{
    await Section("Storage: SQL Server (EF Core migrations + SqlCompassStore)", async () =>
    {
        var csb = new SqlConnectionStringBuilder(sqlServer) { InitialCatalog = "CompassSelfTest_" + Guid.NewGuid().ToString("N")[..12] };
        var factory = new SelfTestDbFactory(new DbContextOptionsBuilder<CompassDbContext>().UseSqlServer(csb.ConnectionString).Options);
        var dir = Path.Combine(Path.GetTempPath(), "compass-selftest-" + Guid.NewGuid().ToString("N"));
        await using var db = factory.CreateDbContext();
        try
        {
            await db.Database.MigrateAsync();
            Check("SQL Server: migrations create the database", !(await db.Database.GetPendingMigrationsAsync()).Any() &&
                (await db.Database.GetAppliedMigrationsAsync()).Any());
            var store = new SqlCompassStore(factory, Options.Create(new CompassOptions { DataDirectory = dir }));
            await StoreContract("SQL Server", store);

            var refused = false;
            try { await store.SaveCustomerAsync(new Customer { Name = "dup", ParticipantId = "us:ein::224466889", ApiKeyHash = "hash-dup", ApiKeyPrefix = "p" }); }
            catch (DbUpdateException) { refused = true; }
            Check("SQL Server: a second live customer with the same participant is refused by the database", refused);

            refused = false;
            try { await store.SaveCustomerAsync(new Customer { Name = "dup key", ParticipantId = "DUNS::123456789", ApiKeyHash = "hash-a", ApiKeyPrefix = "p" }); }
            catch (DbUpdateException) { refused = true; }
            Check("SQL Server: a duplicate API key hash is refused by the database", refused);

            refused = false;
            try { await store.SaveCustomerAsync(new Customer { Name = "orphan", ParticipantId = "DUNS::987654321", ApiKeyHash = "hash-orphan", ApiKeyPrefix = "p", PartnerId = "ptn_missing" }); }
            catch (DbUpdateException) { refused = true; }
            Check("SQL Server: a customer of an unknown partner is refused by the database", refused);

            refused = false;
            try { await store.SavePartnerAsync(new Partner { Name = "dup", ApiKeyHash = "hash-ptn", ApiKeyPrefix = "p" }); }
            catch (DbUpdateException) { refused = true; }
            Check("SQL Server: a duplicate partner key hash is refused by the database", refused);

            refused = false;
            try { await store.SaveWebhookAsync(new WebhookDelivery { PartnerId = "ptn_missing", EventType = "webhook.test", Payload = "{}" }); }
            catch (DbUpdateException) { refused = true; }
            Check("SQL Server: a webhook delivery to an unknown partner is refused by the database", refused);

            Check("SQL Server: delete is a soft delete (row kept with DeletedAt)",
                await db.Customers.CountAsync(c => c.DeletedAt != null) == 1 && await db.Customers.CountAsync() == 3);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    });
}

if (!string.IsNullOrWhiteSpace(sqlServer))
{
    await Section("Audit log on SQL Server", async () =>
    {
        var csb = new SqlConnectionStringBuilder(sqlServer) { InitialCatalog = "CompassAuditTest_" + Guid.NewGuid().ToString("N")[..12] };
        var factory = new SelfTestDbFactory(new DbContextOptionsBuilder<CompassDbContext>().UseSqlServer(csb.ConnectionString).Options);
        await using var db = factory.CreateDbContext();
        try
        {
            await db.Database.MigrateAsync();
            var log = new SqlAuditLog(factory);
            var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            var trail = new AuditTrail(log, http, NullLogger<AuditTrail>.Instance);

            http.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, Roles.Admin)], "test"));
            http.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:10.1.2.3");
            await trail.RecordAsync(AuditActions.CustomerCreated, AuditTargets.Customer, "cus_a", new { name = "A", participantId = "US:EIN::301343345" });
            await trail.RecordAsync(AuditActions.CustomerKeyRotated, AuditTargets.Customer, "cus_a", new { oldApiKeyPrefix = "cmp_test_aaaa…" });

            http.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, Roles.Customer), new Claim(CompassClaims.CustomerId, "cus_b")], "test"));
            http.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("2001:db8::1");
            await trail.RecordAsync(AuditActions.CustomerUpdated, AuditTargets.Customer, "cus_b", new { webhookSecret = "rotated" });

            var all = await log.ListAsync(new AuditQuery());
            Check("Audit: entries come back newest first", all.Count == 3 && all[0].TargetId == "cus_b" && all[0].Id > all[1].Id && all[1].Id > all[2].Id,
                string.Join(", ", all.Select(e => $"{e.Id}:{e.Action}")));
            var first = all[2];
            Check("Audit: admin actor, IP address (IPv4 shown plainly), action, target and details are stored",
                first is { ActorType: AuditActors.Admin, ActorId: "admin", IpAddress: "10.1.2.3", Action: AuditActions.CustomerCreated,
                    TargetType: AuditTargets.Customer, TargetId: "cus_a" } &&
                first.Details == "{\"name\":\"A\",\"participantId\":\"US:EIN::301343345\"}" &&
                (DateTimeOffset.UtcNow - first.At).Duration() < TimeSpan.FromMinutes(1), first.Details);
            Check("Audit: customer actor recorded with its customer ID and IPv6 address",
                all[0] is { ActorType: AuditActors.Customer, ActorId: "cus_b", IpAddress: "2001:db8::1" });
            Check("Audit: filter by target", (await log.ListAsync(new AuditQuery(TargetId: "cus_a"))).Count == 2 &&
                (await log.ListAsync(new AuditQuery(TargetId: "CUS_A"))).Count == 0);
            Check("Audit: filter by action and by actor",
                (await log.ListAsync(new AuditQuery(Action: AuditActions.CustomerKeyRotated))).Single().TargetId == "cus_a" &&
                (await log.ListAsync(new AuditQuery(ActorId: "cus_b"))).Single().Action == AuditActions.CustomerUpdated);
            var page1 = await log.ListAsync(new AuditQuery(Limit: 2));
            var page2 = await log.ListAsync(new AuditQuery(BeforeId: page1[^1].Id, Limit: 2));
            Check("Audit: paging with beforeId returns the rest, no overlap",
                page1.Count == 2 && page2.Count == 1 && page2[0].Id == first.Id);
            Check("Audit: filter by time", (await log.ListAsync(new AuditQuery(From: DateTimeOffset.UtcNow.AddMinutes(1)))).Count == 0 &&
                (await log.ListAsync(new AuditQuery(From: DateTimeOffset.UtcNow.AddMinutes(-5), To: DateTimeOffset.UtcNow.AddMinutes(1)))).Count == 3);

            http.HttpContext = null; // a background task: no request
            await trail.RecordAsync(AuditActions.CustomerUpdated, AuditTargets.Customer, "cus_c");
            var system = (await log.ListAsync(new AuditQuery(TargetId: "cus_c"))).Single();
            Check("Audit: without a request the actor is the system and there is no IP", system is
                { ActorType: AuditActors.System, IpAddress: null, Details: null });
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    });

    await Section("Storage: JSON → SQL Server import (import-json)", async () =>
    {
        var csb = new SqlConnectionStringBuilder(sqlServer) { InitialCatalog = "CompassImportTest_" + Guid.NewGuid().ToString("N")[..12] };
        var factory = new SelfTestDbFactory(new DbContextOptionsBuilder<CompassDbContext>().UseSqlServer(csb.ConnectionString).Options);
        var dir = Path.Combine(Path.GetTempPath(), "compass-import-" + Guid.NewGuid().ToString("N"));
        var dir2 = dir + "-conflict";
        await using var db = factory.CreateDbContext();
        try
        {
            // JSON data written by the JSON store itself, including the awkward cases found in real data.
            var json = new JsonFileStore(Options.Create(new CompassOptions { DataDirectory = dir }));
            var t0 = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero).AddTicks(7654321);
            var a = new Customer { Name = "BLUE OLIVE LLC", ParticipantId = "US:EIN::301343345", ApiKeyHash = "hash-blue", ApiKeyPrefix = "cmp_test_oyjr",
                CreatedAt = t0, Registration = { SmlRegistered = true, LastAttemptAt = t0, SmpDocumentTypes = ["dt-invoice", "dt-credit", "dt-mlr"] } };
            var b = new Customer { Name = "Buyer", ParticipantId = "GLN::1200109963131", ApiKeyHash = "hash-buyer", ApiKeyPrefix = "cmp_test_bbbb",
                WebhookUrl = "https://buyer.example/hook", AutoReceiptAcknowledgement = true, CreatedAt = t0.AddDays(1) };
            var gone = new Customer { Name = "Deleted later", ParticipantId = "DUNS::116902221", ApiKeyHash = "hash-gone", ApiKeyPrefix = "x", CreatedAt = t0 };
            var optimus = new Partner { Name = "Optimus", ApiKeyHash = "hash-optimus", ApiKeyPrefix = "cpk_test_oooo", CreatedAt = t0 };
            await json.SavePartnerAsync(optimus);
            b.PartnerId = optimus.Id;
            foreach (var c in new[] { a, b, gone }) await json.SaveCustomerAsync(c);

            var o1 = new OutboundMessage { CustomerId = a.Id, SenderId = a.ParticipantId, ReceiverId = "DUNS::000000012", DocumentTypeId = "dt-invoice",
                ProcessId = "p", DocumentNumber = "INV-AVALARA-1", IdempotencyKey = "key-1", Status = OutboundStatus.Sent, Attempts = 1,
                CreatedAt = t0, NextAttemptAt = t0, SentAt = t0.AddSeconds(3), As4MessageId = "as4@phase4", ReceiverAccessPoint = "AP-X",
                ReceiverEndpointUrl = "https://ap.example/as4", TransportReport = "{\"overallSuccess\":true}" };
            o1.XheHeaderId = o1.Id;
            var o2 = new OutboundMessage { CustomerId = a.Id, SenderId = a.ParticipantId, ReceiverId = "GLN::1200109963131", DocumentTypeId = "dt-invoice",
                ProcessId = "p", IdempotencyKey = new string('k', 250), Status = OutboundStatus.Failed, LastError = "receiver not found",
                CreatedAt = t0.AddHours(1), NextAttemptAt = t0.AddHours(1) };
            o2.XheHeaderId = o2.Id;
            var mlr = new OutboundMessage { CustomerId = "", Kind = "message-level-response", SenderId = "US:EIN::301343345", ReceiverId = "US:EIN::365060483",
                DocumentTypeId = "dt-mlr", ProcessId = "p", InReplyTo = "9f1c@peppolsoft.example", CreatedAt = t0.AddHours(2), NextAttemptAt = t0.AddHours(2) };
            mlr.XheHeaderId = mlr.Id;
            var oGone = new OutboundMessage { CustomerId = gone.Id, SenderId = gone.ParticipantId, ReceiverId = a.ParticipantId, DocumentTypeId = "dt-invoice",
                ProcessId = "p", CreatedAt = t0.AddHours(3), NextAttemptAt = t0.AddHours(3) };
            oGone.XheHeaderId = oGone.Id;
            foreach (var m in new[] { o1, o2, mlr, oGone }) await json.SaveOutboundAsync(m);

            var i1 = new InboundMessage { CustomerId = a.Id, SenderId = "DUNS::000000012", ReceiverId = a.ParticipantId, Kind = "receipt-acknowledgement",
                XheHeaderId = "hdr-1", Status = InboundStatus.Delivered, ReceivedAt = t0.AddHours(4), RelatedOutboundId = o1.Id,
                DocumentIssueDate = new DateOnly(2026, 11, 10) };
            var i2 = new InboundMessage { CustomerId = a.Id, SenderId = "GLN::1200109963131", ReceiverId = a.ParticipantId, Kind = "receipt-acknowledgement",
                XheHeaderId = "hdr-2", ReceivedAt = t0.AddHours(5), RelatedOutboundId = "out_does_not_exist" };
            var i3 = new InboundMessage { CustomerId = null, SenderId = "US:EIN::365060483", ReceiverId = "US:EIN::301343345", Kind = "message-level-response",
                XheHeaderId = "hdr-3", ReceivedAt = t0.AddHours(6) };
            foreach (var m in new[] { i1, i2, i3 }) await json.SaveInboundAsync(m);

            var w1 = new WebhookDelivery { CustomerId = b.Id, EventType = "invoice.received", Payload = "{\"a\":1}", Status = WebhookStatus.Delivered,
                Attempts = 1, LastStatusCode = 200, CreatedAt = t0, NextAttemptAt = t0, DeliveredAt = t0.AddSeconds(1), RelatedId = i1.Id };
            var wGone = new WebhookDelivery { CustomerId = gone.Id, EventType = "document.sent", Payload = "{}", CreatedAt = t0, NextAttemptAt = t0 };
            var wPartner = new WebhookDelivery { CustomerId = b.Id, PartnerId = optimus.Id, EventType = "invoice.received", Payload = "{\"p\":1}",
                CreatedAt = t0.AddSeconds(5), NextAttemptAt = t0 };
            foreach (var w in new[] { w1, wGone, wPartner }) await json.SaveWebhookAsync(w);
            await json.DeleteCustomerAsync(gone.Id); // gone from customers.json, history stays
            var before = Directory.GetFiles(dir).ToDictionary(f => f, f => File.ReadAllBytes(f));

            await db.Database.MigrateAsync();
            var log = new StringWriter();
            var importer = new JsonImporter(factory, log);

            var dry = await importer.RunAsync(dir, dryRun: true);
            Check("Import: dry run checks everything and writes nothing", dry.Outcome == JsonImporter.Outcome.DryRunOk &&
                dry.Outbound.Imported == 4 && await db.Customers.CountAsync() == 0 && await db.OutboundMessages.CountAsync() == 0, log.ToString());

            log.GetStringBuilder().Clear();
            var r = await importer.RunAsync(dir, dryRun: false);
            Check("Import: completes and verifies", r.Outcome == JsonImporter.Outcome.Imported, log.ToString());
            Check("Import: counts", r.Partners == new JsonImporter.Counts(1, 1, 0) && r.Customers == new JsonImporter.Counts(2, 2, 0) && r.Outbound == new JsonImporter.Counts(4, 4, 0) &&
                r.Inbound == new JsonImporter.Counts(3, 3, 0) && r.Webhooks == new JsonImporter.Counts(3, 3, 0) && r.DeletedCustomersKept == 1,
                $"{r.Customers} {r.Outbound} {r.Inbound} {r.Webhooks} kept={r.DeletedCustomersKept}");
            Check("Import: warns about the over-long key, the broken link and the deleted customer", r.Warnings.Count == 3 &&
                r.Warnings.Any(w => w.Contains(o2.Id) && w.Contains("Idempotency-Key")) && r.Warnings.Any(w => w.Contains(i2.Id)) &&
                r.Warnings.Any(w => w.Contains(gone.Id)), string.Join(" | ", r.Warnings));
            Check("Import: the JSON files were not changed", Directory.GetFiles(dir).Length == before.Count &&
                before.All(kv => File.ReadAllBytes(kv.Key).SequenceEqual(kv.Value)));

            var sql = new SqlCompassStore(factory, Options.Create(new CompassOptions { DataDirectory = dir }));
            var blue = await sql.FindCustomerByApiKeyHashAsync("hash-blue");
            Check("Import: existing API key still finds the customer, with every field", blue is not null && blue.Id == a.Id &&
                blue.Name == a.Name && blue.CreatedAt == t0 && blue.WebhookSecret == a.WebhookSecret && blue.Registration.SmlRegistered &&
                blue.Registration.SmpDocumentTypes.SequenceEqual(a.Registration.SmpDocumentTypes));
            Check("Import: customer found by participant (receiving keeps working)", (await sql.FindCustomerByParticipantAsync("us:ein::301343345"))?.Id == a.Id);
            var so1 = await sql.GetOutboundAsync(o1.Id);
            Check("Import: sent invoice keeps status, dates, AS4 id and idempotency key", so1 is not null && so1.Status == OutboundStatus.Sent &&
                so1.SentAt == o1.SentAt && so1.As4MessageId == "as4@phase4" && (await sql.FindOutboundByIdempotencyKeyAsync(a.Id, "key-1"))?.Id == o1.Id);
            Check("Import: over-long idempotency key left out, rest of the message kept",
                await sql.GetOutboundAsync(o2.Id) is { IdempotencyKey: null, Status: OutboundStatus.Failed, LastError: "receiver not found" });
            Check("Import: Access Point MLR (no customer) imported", (await sql.GetOutboundAsync(mlr.Id))?.InReplyTo == "9f1c@peppolsoft.example");
            Check("Import: links between messages kept; the broken one removed",
                (await sql.GetInboundAsync(i1.Id))?.RelatedOutboundId == o1.Id && (await sql.GetInboundAsync(i2.Id))?.RelatedOutboundId is null);
            Check("Import: deleted customer is kept as deleted, with its history", await sql.GetCustomerAsync(gone.Id) is null &&
                (await sql.ListWebhooksAsync(gone.Id, 10)).Count == 1 && (await sql.GetOutboundAsync(oGone.Id)) is not null &&
                await db.Customers.AnyAsync(c => c.Id == gone.Id && c.DeletedAt != null && c.Name == JsonImporter.DeletedPlaceholderName &&
                                                 c.ParticipantId == gone.ParticipantId));
            Check("Import: lists come back in the same order as from the JSON store",
                (await sql.ListOutboundAsync(null, 10)).Select(m => m.Id).SequenceEqual((await json.ListOutboundAsync(null, 10)).Select(m => m.Id)) &&
                (await sql.ListInboundAsync(a.Id, null, 10)).Select(m => m.Id).SequenceEqual((await json.ListInboundAsync(a.Id, null, 10)).Select(m => m.Id)));

            log.GetStringBuilder().Clear();
            var again = await importer.RunAsync(dir, dryRun: false);
            Check("Import: running it again skips everything and changes nothing", again.Outcome == JsonImporter.Outcome.Imported &&
                again.Customers.Imported + again.Outbound.Imported + again.Inbound.Imported + again.Webhooks.Imported == 0 &&
                again.Outbound.AlreadyThere == 4 && await db.Customers.CountAsync() == 3, log.ToString());
            var imports = await db.AuditLogs.Where(e => e.Action == AuditActions.DataImported).ToListAsync();
            Check("Import: one audit entry for the import (none for the dry run or the run that imported nothing)",
                imports.Count == 1 && imports[0].ActorType == AuditActors.System && imports[0].ActorId == JsonImportCommand.Name &&
                imports[0].Details!.Contains("\"outbound\":4") && imports[0].Details!.Contains("\"deletedCustomersKept\":1"),
                string.Join(" | ", imports.Select(e => e.Details)));

            // A different customer for a Participant ID that is already live in the database: refused, nothing written.
            var json2 = new JsonFileStore(Options.Create(new CompassOptions { DataDirectory = dir2 }));
            await json2.SaveCustomerAsync(new Customer { Name = "Other", ParticipantId = "US:EIN::301343345", ApiKeyHash = "hash-other", ApiKeyPrefix = "p" });
            var newOne = new Customer { Name = "New", ParticipantId = "DUNS::555555555", ApiKeyHash = "hash-new", ApiKeyPrefix = "p" };
            await json2.SaveCustomerAsync(newOne);
            log.GetStringBuilder().Clear();
            var conflict = await importer.RunAsync(dir2, dryRun: false);
            Check("Import: partner and its customer imported, partner key works, link kept; partner webhook deliveries kept",
                (await sql.ListPartnerWebhooksAsync(optimus.Id, 10)).Single().Id == wPartner.Id &&
                (await sql.FindPartnerByApiKeyHashAsync("hash-optimus"))?.Id == optimus.Id &&
                (await sql.ListCustomersAsync(optimus.Id)).Select(c => c.Id).SequenceEqual([b.Id]));
            Check("Import: a conflicting customer stops the whole import, nothing written",
                conflict.Outcome == JsonImporter.Outcome.Failed && conflict.Errors.Any(e => e.Contains("US:EIN::301343345")) &&
                await sql.GetCustomerAsync(newOne.Id) is null, log.ToString());

            // A customer whose partner is missing from partners.json: imported as an admin-managed customer, with a warning.
            var dir3 = dir + "-orphan";
            var json3 = new JsonFileStore(Options.Create(new CompassOptions { DataDirectory = dir3 }));
            var orphan = new Customer { Name = "Orphan", ParticipantId = "DUNS::444444444", ApiKeyHash = "hash-orphan", ApiKeyPrefix = "p", PartnerId = "ptn_gone" };
            await json3.SaveCustomerAsync(orphan);
            log.GetStringBuilder().Clear();
            var orphanRun = await importer.RunAsync(dir3, dryRun: false);
            Check("Import: a customer of a missing partner is imported without the partner, with a warning",
                orphanRun.Outcome == JsonImporter.Outcome.Imported && orphanRun.Warnings.Any(w => w.Contains(orphan.Id) && w.Contains("ptn_gone")) &&
                (await sql.GetCustomerAsync(orphan.Id)) is { PartnerId: null }, log.ToString());
            Directory.Delete(dir3, recursive: true);

            log.GetStringBuilder().Clear();
            Check("Import: a folder without data files is refused",
                (await importer.RunAsync(Directory.CreateTempSubdirectory("compass-empty-").FullName, dryRun: false)).Outcome == JsonImporter.Outcome.Failed);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
            foreach (var d in new[] { dir, dir2 }) if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
        }
    });
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? $"All {passed} checks passed." : $"{failures} check(s) FAILED, {passed} passed.");
return failures == 0 ? 0 : 1;

sealed class ThrowingAuditLog : IAuditLog
{
    public bool IsEnabled => true;
    public Task AddAsync(AuditEntry entry) => throw new InvalidOperationException("database down");
    public Task<IReadOnlyList<AuditEntry>> ListAsync(AuditQuery query) => throw new InvalidOperationException("database down");
}

sealed class SelfTestDbFactory(DbContextOptions<CompassDbContext> options) : IDbContextFactory<CompassDbContext>
{
    public CompassDbContext CreateDbContext() => new(options);
}

sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(respond(request));
}
