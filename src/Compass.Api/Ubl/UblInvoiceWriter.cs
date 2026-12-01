using System.Globalization;
using System.Xml.Linq;
using Compass.Api.Dbna;

namespace Compass.Api.Ubl;

/// <summary>
/// Converts an <see cref="InvoiceDto"/> into a UBL 2.3 Invoice conforming to the DBNAlliance
/// "Profile for Core Invoice v1.1". Element order follows the UBL 2.3 schema.
/// </summary>
public static class UblInvoiceWriter
{
    private static readonly XNamespace Inv = Ns.UblInvoice;
    private static readonly XNamespace Cac = Ns.Cac;
    private static readonly XNamespace Cbc = Ns.Cbc;

    /// <param name="invoice">The invoice. <see cref="InvoiceCalculator.Compute"/> must have been called.</param>
    /// <param name="sellerId">The sender's Participant ID (goes into the seller's PartyIdentification).</param>
    /// <param name="buyerId">The receiver's Participant ID (used when the buyer has no identifier).</param>
    /// <param name="customizationId">The document type; the Core Invoice unless the invoice has attachments.</param>
    /// <param name="additionalDocumentReferences">Attachment references, see <see cref="Attachments.DocumentReferences"/>.</param>
    public static XDocument Write(InvoiceDto invoice, ParticipantIdentifier sellerId, ParticipantIdentifier buyerId,
        string? customizationId = null, IEnumerable<XElement>? additionalDocumentReferences = null)
    {
        var totals = invoice.Totals ?? throw new InvalidOperationException("Call InvoiceCalculator.Compute first.");
        var cur = invoice.Currency.ToUpperInvariant();

        var root = new XElement(Inv + "Invoice",
            new XAttribute(XNamespace.Xmlns + "cac", Ns.Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Ns.Cbc),
            Cb("UBLVersionID", DbnaConstants.UblVersion),
            Cb("CustomizationID", customizationId ?? DbnaConstants.DocTypeCoreInvoice),
            Cb("ProfileID", DbnaConstants.NoProcess),
            Cb("ID", invoice.InvoiceNumber),
            Cb("IssueDate", D(invoice.IssueDate ?? DateOnly.FromDateTime(DateTime.UtcNow))),
            Opt("DueDate", invoice.DueDate is { } dd ? D(dd) : null),
            Cb("InvoiceTypeCode", "380"),
            Opt("Note", invoice.Note),
            Cb("DocumentCurrencyCode", cur),
            Opt("AccountingCost", invoice.AccountingCost),
            Opt("BuyerReference", invoice.BuyerReference),
            invoice.InvoicePeriod is { } period
                ? new XElement(Cac + "InvoicePeriod", Cb("StartDate", D(period.StartDate)), Cb("EndDate", D(period.EndDate)))
                : null,
            invoice.PurchaseOrderNumber is not null || invoice.SalesOrderNumber is not null
                ? new XElement(Cac + "OrderReference",
                    Cb("ID", invoice.PurchaseOrderNumber ?? "NA"),
                    Opt("SalesOrderID", invoice.SalesOrderNumber))
                : null,
            (invoice.BillingReferences ?? []).Select(r =>
                new XElement(Cac + "BillingReference", new XElement(Cac + "InvoiceDocumentReference", Cb("ID", r)))),
            (invoice.DespatchReferences ?? []).Select(r => new XElement(Cac + "DespatchDocumentReference", Cb("ID", r))),
            invoice.ContractReference is not null
                ? new XElement(Cac + "ContractDocumentReference", Cb("ID", invoice.ContractReference))
                : null,
            // UBL 2.3 order: ... ContractDocumentReference, AdditionalDocumentReference, ProjectReference, Signature,
            // AccountingSupplierParty. Only the Extended Invoice has AdditionalDocumentReference.
            additionalDocumentReferences,
            new XElement(Cac + "AccountingSupplierParty",
                Opt("CustomerAssignedAccountID", invoice.Seller.CustomerAssignedAccountId),
                Party(invoice.Seller, sellerId)),
            new XElement(Cac + "AccountingCustomerParty",
                Opt("CustomerAssignedAccountID", invoice.Buyer.CustomerAssignedAccountId),
                Opt("SupplierAssignedAccountID", invoice.Buyer.SupplierAssignedAccountId),
                Party(invoice.Buyer, invoice.Buyer.Identifier is { } b ? ParticipantIdentifier.Parse(b) : buyerId)),
            invoice.Delivery is { } del ? Delivery(del) : null,
            invoice.Payment is { } pay ? PaymentMeans(pay) : null,
            invoice.Payment?.Terms is { } terms ? new XElement(Cac + "PaymentTerms", Cb("Note", terms)) : null,
            (invoice.AllowanceCharges ?? []).Select(ac => AllowanceCharge(ac, cur, documentLevel: true)),
            (invoice.Taxes ?? []).Count > 0
                ? new XElement(Cac + "TaxTotal",
                    Amt("TaxAmount", totals.TaxAmount, cur),
                    invoice.Taxes!.Select(t => new XElement(Cac + "TaxSubtotal",
                        Amt("TaxableAmount", t.TaxableAmount ?? totals.TaxExclusiveAmount, cur),
                        Amt("TaxAmount", t.Amount ?? 0m, cur),
                        new XElement(Cac + "TaxCategory",
                            Cb("ID", t.CategoryCode),
                            Opt("Percent", t.Percent is { } pc ? N(pc) : null),
                            Opt("TaxExemptionReason", t.ExemptionReason),
                            new XElement(Cac + "TaxScheme", Cb("ID", t.TaxScheme ?? "TAX"))))))
                : null,
            new XElement(Cac + "LegalMonetaryTotal",
                Amt("LineExtensionAmount", totals.LineExtensionAmount, cur),
                Amt("TaxExclusiveAmount", totals.TaxExclusiveAmount, cur),
                Amt("TaxInclusiveAmount", totals.TaxInclusiveAmount, cur),
                totals.AllowanceTotalAmount != 0 ? Amt("AllowanceTotalAmount", totals.AllowanceTotalAmount, cur) : null,
                totals.ChargeTotalAmount != 0 ? Amt("ChargeTotalAmount", totals.ChargeTotalAmount, cur) : null,
                totals.PrepaidAmount != 0 ? Amt("PrepaidAmount", totals.PrepaidAmount, cur) : null,
                Amt("PayableAmount", totals.PayableAmount, cur)),
            invoice.Lines.Select(l => Line(l, cur)));

        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
    }

    private static XElement Party(PartyDto p, ParticipantIdentifier id) =>
        new(Cac + "Party",
            new XElement(Cac + "PartyIdentification", new XElement(Cbc + "ID", new XAttribute("schemeID", id.Scheme), id.Value)),
            new XElement(Cac + "PartyName", Cb("Name", p.Name)),
            Address("PostalAddress", p.Address ?? new AddressDto()),
            !string.IsNullOrWhiteSpace(p.LegalName) || !string.IsNullOrWhiteSpace(p.CompanyId)
                ? new XElement(Cac + "PartyLegalEntity",
                    Cb("RegistrationName", p.LegalName ?? p.Name),
                    new XElement(Cbc + "CompanyID",
                        p.CompanyIdScheme is not null ? new XAttribute("schemeID", p.CompanyIdScheme) : null,
                        p.CompanyId ?? id.Value))
                : null,
            p.Contact is { } c && (c.Name ?? c.Phone ?? c.Email) is not null
                ? new XElement(Cac + "Contact", Opt("Name", c.Name), Opt("Telephone", c.Phone), Opt("ElectronicMail", c.Email))
                : null);

    private static XElement Address(string elementName, AddressDto a) =>
        new(Cac + elementName,
            Opt("CityName", a.City),
            Opt("PostalZone", a.PostalCode),
            Opt("CountrySubentityCode", a.State),
            (a.Lines ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => new XElement(Cac + "AddressLine", Cb("Line", l))),
            new XElement(Cac + "Country", Cb("IdentificationCode", (a.Country ?? "US").ToUpperInvariant())));

    private static XElement Delivery(DeliveryDto d) =>
        new(Cac + "Delivery",
            Opt("ActualDeliveryDate", d.Date is { } dt ? D(dt) : null),
            d.Address is { } a ? new XElement(Cac + "DeliveryLocation", Address("Address", a)) : null,
            d.PartyName is { } pn ? new XElement(Cac + "DeliveryParty", new XElement(Cac + "PartyName", Cb("Name", pn))) : null);

    private static XElement PaymentMeans(PaymentDto p) =>
        new(Cac + "PaymentMeans",
            Cb("PaymentMeansCode", string.IsNullOrWhiteSpace(p.MeansCode) ? "ZZ" : p.MeansCode.Trim()),
            Opt("PaymentID", p.PaymentId),
            p.AccountNumber is not null
                ? new XElement(Cac + "PayeeFinancialAccount",
                    Cb("ID", p.AccountNumber),
                    Opt("Name", p.AccountName),
                    new XElement(Cac + "FinancialInstitutionBranch", Cb("ID", p.RoutingNumber ?? "NA")))
                : null);

    private static XElement AllowanceCharge(AllowanceChargeDto ac, string cur, bool documentLevel) =>
        new(Cac + "AllowanceCharge",
            Cb("ChargeIndicator", ac.IsCharge ? "true" : "false"),
            Opt("AllowanceChargeReasonCode", ac.ReasonCode),
            Opt("AllowanceChargeReason", ac.Reason),
            Opt("MultiplierFactorNumeric", ac.Percent is { } pc ? N(pc) : null),
            Amt("Amount", ac.Amount ?? 0m, cur),
            ac.BaseAmount is { } ba ? Amt("BaseAmount", ba, cur) : null,
            documentLevel && ac.TaxCategoryCode is not null
                ? new XElement(Cac + "TaxCategory", Cb("ID", ac.TaxCategoryCode), new XElement(Cac + "TaxScheme", Cb("ID", "TAX")))
                : null);

    private static XElement Line(InvoiceLineDto l, string cur) =>
        new(Cac + "InvoiceLine",
            Cb("ID", l.Id ?? "1"),
            Opt("Note", l.Note),
            new XElement(Cbc + "InvoicedQuantity",
                l.UnitCode is not null ? new XAttribute("unitCode", l.UnitCode) : null, N(l.Quantity)),
            Amt("LineExtensionAmount", l.LineAmount ?? 0m, cur),
            Opt("AccountingCost", l.AccountingCost),
            l.OrderLineId is not null ? new XElement(Cac + "OrderLineReference", Cb("LineID", l.OrderLineId)) : null,
            (l.AllowanceCharges ?? []).Select(ac => AllowanceCharge(ac, cur, documentLevel: false)),
            l.Tax is { } t
                ? new XElement(Cac + "TaxTotal",
                    Amt("TaxAmount", t.Amount, cur),
                    new XElement(Cac + "TaxSubtotal",
                        Amt("TaxAmount", t.Amount, cur),
                        new XElement(Cac + "TaxCategory",
                            new XElement(Cbc + "ID", new XAttribute("schemeID", t.CategoryScheme), t.CategoryCode),
                            Opt("Percent", t.Percent is { } pc ? N(pc) : null),
                            Opt("TaxExemptionReason", t.ExemptionReason),
                            new XElement(Cac + "TaxScheme",
                                new XElement(Cbc + "ID", new XAttribute("schemeID", "X12"), "TAX")))))
                : null,
            new XElement(Cac + "Item",
                Opt("Description", l.ItemDescription),
                Cb("Name", l.ItemName),
                l.BuyerItemId is not null ? new XElement(Cac + "BuyersItemIdentification", Cb("ID", l.BuyerItemId)) : null,
                l.SellerItemId is not null ? new XElement(Cac + "SellersItemIdentification", Cb("ID", l.SellerItemId)) : null,
                l.Gtin is not null
                    ? new XElement(Cac + "StandardItemIdentification", new XElement(Cbc + "ID", new XAttribute("schemeID", "GTIN"), l.Gtin))
                    : null),
            new XElement(Cac + "Price",
                Amt("PriceAmount", l.UnitPrice, cur),
                l.BaseQuantity is { } bq
                    ? new XElement(Cbc + "BaseQuantity", l.UnitCode is not null ? new XAttribute("unitCode", l.UnitCode) : null, N(bq))
                    : null));

    private static XElement Cb(string name, string value) => new(Cbc + name, value);
    private static XElement? Opt(string name, string? value) => string.IsNullOrWhiteSpace(value) ? null : new XElement(Cbc + name, value);
    private static XElement Amt(string name, decimal value, string cur) =>
        new(Cbc + name, new XAttribute("currencyID", cur), InvoiceCalculator.Round(value).ToString("0.00", CultureInfo.InvariantCulture));
    private static string D(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string N(decimal d) => d.ToString("0.####", CultureInfo.InvariantCulture);
}
