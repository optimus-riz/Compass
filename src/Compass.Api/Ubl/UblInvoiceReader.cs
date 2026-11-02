using System.Globalization;
using System.Xml.Linq;
using Compass.Api.Dbna;

namespace Compass.Api.Ubl;

/// <summary>Basic facts about any UBL business document.</summary>
public sealed record UblDocumentInfo(
    string RootNamespace,
    string RootName,
    string? CustomizationId,
    string? ProfileId,
    string? DocumentId,
    DateOnly? IssueDate,
    ParticipantIdentifier? SupplierId,
    ParticipantIdentifier? CustomerId)
{
    /// <summary>The bdx-docid-qns document type identifier derived from the root element and CustomizationID.</summary>
    public string? DocumentTypeId => CustomizationId;

    public bool IsInvoice => RootNamespace == Ns.UblInvoice && RootName == "Invoice";
}

/// <summary>Reads UBL documents back into Compass JSON models.</summary>
public static class UblInvoiceReader
{
    private static readonly XNamespace Cac = Ns.Cac;
    private static readonly XNamespace Cbc = Ns.Cbc;

    public static UblDocumentInfo Inspect(XElement root)
    {
        var supplier = root.Element(Cac + "AccountingSupplierParty")?.Element(Cac + "Party") ?? root.Element(Cac + "SenderParty");
        var customer = root.Element(Cac + "AccountingCustomerParty")?.Element(Cac + "Party") ?? root.Element(Cac + "ReceiverParty");
        return new UblDocumentInfo(
            root.Name.NamespaceName,
            root.Name.LocalName,
            V(root, "CustomizationID"),
            V(root, "ProfileID"),
            V(root, "ID"),
            Date(V(root, "IssueDate")),
            PartyId(supplier),
            PartyId(customer));
    }

    public static InvoiceDto ReadInvoice(XElement inv)
    {
        var cur = V(inv, "DocumentCurrencyCode") ?? "USD";
        var supplierParty = inv.Element(Cac + "AccountingSupplierParty");
        var customerParty = inv.Element(Cac + "AccountingCustomerParty");
        var order = inv.Element(Cac + "OrderReference");
        var period = inv.Element(Cac + "InvoicePeriod");
        var delivery = inv.Element(Cac + "Delivery");
        var means = inv.Element(Cac + "PaymentMeans");
        var lmt = inv.Element(Cac + "LegalMonetaryTotal");
        var taxTotal = inv.Element(Cac + "TaxTotal");

        var dto = new InvoiceDto
        {
            InvoiceNumber = V(inv, "ID") ?? "",
            IssueDate = Date(V(inv, "IssueDate")),
            DueDate = Date(V(inv, "DueDate")),
            Currency = cur,
            Note = V(inv, "Note"),
            BuyerReference = V(inv, "BuyerReference"),
            AccountingCost = V(inv, "AccountingCost"),
            PurchaseOrderNumber = order is null ? null : V(order, "ID"),
            SalesOrderNumber = order is null ? null : V(order, "SalesOrderID"),
            ContractReference = inv.Element(Cac + "ContractDocumentReference") is { } cdr ? V(cdr, "ID") : null,
            BillingReferences = NullIfEmpty(inv.Elements(Cac + "BillingReference")
                .Select(b => b.Element(Cac + "InvoiceDocumentReference") is { } r ? V(r, "ID") : null)
                .OfType<string>().ToList()),
            DespatchReferences = NullIfEmpty(inv.Elements(Cac + "DespatchDocumentReference").Select(d => V(d, "ID")).OfType<string>().ToList()),
            InvoicePeriod = period is not null && Date(V(period, "StartDate")) is { } s && Date(V(period, "EndDate")) is { } e
                ? new PeriodDto { StartDate = s, EndDate = e }
                : null,
            Seller = Party(supplierParty?.Element(Cac + "Party"), V(supplierParty, "CustomerAssignedAccountID"), null),
            Buyer = Party(customerParty?.Element(Cac + "Party"), V(customerParty, "CustomerAssignedAccountID"),
                V(customerParty, "SupplierAssignedAccountID")),
            Delivery = delivery is null ? null : new DeliveryDto
            {
                Date = Date(V(delivery, "ActualDeliveryDate")),
                Address = Address(delivery.Element(Cac + "DeliveryLocation")?.Element(Cac + "Address")),
                PartyName = delivery.Element(Cac + "DeliveryParty")?.Element(Cac + "PartyName") is { } pn ? V(pn, "Name") : null
            },
            Payment = means is null && inv.Element(Cac + "PaymentTerms") is null ? null : new PaymentDto
            {
                MeansCode = V(means, "PaymentMeansCode"),
                PaymentId = V(means, "PaymentID"),
                AccountNumber = V(means?.Element(Cac + "PayeeFinancialAccount"), "ID"),
                AccountName = V(means?.Element(Cac + "PayeeFinancialAccount"), "Name"),
                RoutingNumber = V(means?.Element(Cac + "PayeeFinancialAccount")?.Element(Cac + "FinancialInstitutionBranch"), "ID"),
                Terms = V(inv.Element(Cac + "PaymentTerms"), "Note")
            },
            AllowanceCharges = NullIfEmpty(inv.Elements(Cac + "AllowanceCharge").Select(AllowanceCharge).ToList()),
            Taxes = taxTotal is null ? null : NullIfEmpty(taxTotal.Elements(Cac + "TaxSubtotal").Select(ts => new TaxDto
            {
                TaxableAmount = Dec(V(ts, "TaxableAmount")),
                Amount = Dec(V(ts, "TaxAmount")),
                CategoryCode = V(ts.Element(Cac + "TaxCategory"), "ID") ?? "",
                Percent = Dec(V(ts.Element(Cac + "TaxCategory"), "Percent")),
                ExemptionReason = V(ts.Element(Cac + "TaxCategory"), "TaxExemptionReason"),
                TaxScheme = V(ts.Element(Cac + "TaxCategory")?.Element(Cac + "TaxScheme"), "ID")
            }).ToList()),
            PrepaidAmount = Dec(V(lmt, "PrepaidAmount")),
            Lines = inv.Elements(Cac + "InvoiceLine").Select(Line).ToList(),
            Totals = lmt is null ? null : new TotalsDto
            {
                LineExtensionAmount = Dec(V(lmt, "LineExtensionAmount")) ?? 0,
                AllowanceTotalAmount = Dec(V(lmt, "AllowanceTotalAmount")) ?? 0,
                ChargeTotalAmount = Dec(V(lmt, "ChargeTotalAmount")) ?? 0,
                TaxExclusiveAmount = Dec(V(lmt, "TaxExclusiveAmount")) ?? 0,
                TaxAmount = Dec(V(taxTotal, "TaxAmount")) ?? 0,
                TaxInclusiveAmount = Dec(V(lmt, "TaxInclusiveAmount")) ?? 0,
                PrepaidAmount = Dec(V(lmt, "PrepaidAmount")) ?? 0,
                PayableAmount = Dec(V(lmt, "PayableAmount")) ?? 0
            }
        };
        return dto;
    }

    private static InvoiceLineDto Line(XElement l)
    {
        var qty = l.Element(Cbc + "InvoicedQuantity");
        var item = l.Element(Cac + "Item");
        var price = l.Element(Cac + "Price");
        var tax = l.Element(Cac + "TaxTotal");
        var taxCat = tax?.Element(Cac + "TaxSubtotal")?.Element(Cac + "TaxCategory");
        return new InvoiceLineDto
        {
            Id = V(l, "ID"),
            Note = V(l, "Note"),
            Quantity = Dec(qty?.Value) ?? 0,
            UnitCode = qty?.Attribute("unitCode")?.Value,
            LineAmount = Dec(V(l, "LineExtensionAmount")),
            AccountingCost = V(l, "AccountingCost"),
            OrderLineId = V(l.Element(Cac + "OrderLineReference"), "LineID"),
            AllowanceCharges = NullIfEmpty(l.Elements(Cac + "AllowanceCharge").Select(AllowanceCharge).ToList()),
            Tax = tax is null ? null : new LineTaxDto
            {
                Amount = Dec(V(tax, "TaxAmount")) ?? 0,
                CategoryCode = V(taxCat, "ID") ?? "",
                CategoryScheme = taxCat?.Element(Cbc + "ID")?.Attribute("schemeID")?.Value ?? "X12-TaxType",
                Percent = Dec(V(taxCat, "Percent")),
                ExemptionReason = V(taxCat, "TaxExemptionReason")
            },
            ItemName = V(item, "Name") ?? "",
            ItemDescription = V(item, "Description"),
            BuyerItemId = V(item?.Element(Cac + "BuyersItemIdentification"), "ID"),
            SellerItemId = V(item?.Element(Cac + "SellersItemIdentification"), "ID"),
            Gtin = V(item?.Element(Cac + "StandardItemIdentification"), "ID"),
            UnitPrice = Dec(V(price, "PriceAmount")) ?? 0,
            BaseQuantity = Dec(V(price, "BaseQuantity"))
        };
    }

    private static AllowanceChargeDto AllowanceCharge(XElement ac) => new()
    {
        IsCharge = string.Equals(V(ac, "ChargeIndicator"), "true", StringComparison.OrdinalIgnoreCase) || V(ac, "ChargeIndicator") == "1",
        ReasonCode = V(ac, "AllowanceChargeReasonCode"),
        Reason = V(ac, "AllowanceChargeReason"),
        Percent = Dec(V(ac, "MultiplierFactorNumeric")),
        Amount = Dec(V(ac, "Amount")),
        BaseAmount = Dec(V(ac, "BaseAmount")),
        TaxCategoryCode = V(ac.Element(Cac + "TaxCategory"), "ID")
    };

    private static PartyDto Party(XElement? party, string? customerAssignedAccountId, string? supplierAssignedAccountId)
    {
        if (party is null) return new PartyDto { Name = "" };
        var legal = party.Element(Cac + "PartyLegalEntity");
        var contact = party.Element(Cac + "Contact");
        var id = PartyId(party);
        return new PartyDto
        {
            Identifier = id?.ToString() ?? RawPartyId(party),
            Name = V(party.Element(Cac + "PartyName"), "Name") ?? V(legal, "RegistrationName") ?? "",
            Address = Address(party.Element(Cac + "PostalAddress")),
            LegalName = V(legal, "RegistrationName"),
            CompanyId = V(legal, "CompanyID"),
            CompanyIdScheme = legal?.Element(Cbc + "CompanyID")?.Attribute("schemeID")?.Value,
            Contact = contact is null ? null : new ContactDto
            {
                Name = V(contact, "Name"), Phone = V(contact, "Telephone"), Email = V(contact, "ElectronicMail")
            },
            CustomerAssignedAccountId = customerAssignedAccountId,
            SupplierAssignedAccountId = supplierAssignedAccountId
        };
    }

    private static AddressDto? Address(XElement? a) => a is null ? null : new AddressDto
    {
        Lines = NullIfEmpty(a.Elements(Cac + "AddressLine").Select(l => V(l, "Line")).OfType<string>().ToList()),
        City = V(a, "CityName"),
        PostalCode = V(a, "PostalZone"),
        State = V(a, "CountrySubentityCode") ?? V(a, "CountrySubentity"),
        Country = V(a.Element(Cac + "Country"), "IdentificationCode") ?? ""
    };

    private static ParticipantIdentifier? PartyId(XElement? party)
    {
        var id = party?.Element(Cac + "PartyIdentification")?.Element(Cbc + "ID");
        if (id is null) return null;
        return ParticipantIdentifier.TryCreate(id.Attribute("schemeID")?.Value, id.Value, out var pid, out _) ? pid : null;
    }

    private static string? RawPartyId(XElement party)
    {
        var id = party.Element(Cac + "PartyIdentification")?.Element(Cbc + "ID");
        if (id is null) return null;
        var scheme = id.Attribute("schemeID")?.Value;
        return scheme is null ? id.Value.Trim() : $"{scheme}::{id.Value.Trim()}";
    }

    private static string? V(XElement? parent, string cbcName)
    {
        var v = parent?.Element(Cbc + cbcName)?.Value;
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    private static decimal? Dec(string? s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateOnly? Date(string? s) =>
        DateOnly.TryParseExact(s?.Length >= 10 ? s[..10] : s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d : null;

    private static List<T>? NullIfEmpty<T>(List<T> list) => list.Count == 0 ? null : list;
}
