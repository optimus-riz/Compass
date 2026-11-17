using Compass.Api.Dbna;

namespace Compass.Api.Ubl;

/// <summary>Validates an <see cref="InvoiceDto"/> and computes its line amounts, taxes and totals.</summary>
public static class InvoiceCalculator
{
    public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    /// <summary>Fills in computed values (line amounts, allowance amounts, tax amounts, totals).</summary>
    public static void Compute(InvoiceDto invoice)
    {
        for (var i = 0; i < invoice.Lines.Count; i++)
        {
            var line = invoice.Lines[i];
            line.Id ??= (i + 1).ToString();
            var baseQty = line.BaseQuantity is > 0 ? line.BaseQuantity.Value : 1m;
            var gross = Round(line.Quantity * line.UnitPrice / baseQty);
            foreach (var ac in line.AllowanceCharges ?? [])
                ComputeAllowanceCharge(ac, gross);
            var adjustments = (line.AllowanceCharges ?? []).Sum(a => a.IsCharge ? a.Amount!.Value : -a.Amount!.Value);
            line.LineAmount = Round(gross + adjustments);
        }

        var lineTotal = invoice.Lines.Sum(l => l.LineAmount!.Value);
        foreach (var ac in invoice.AllowanceCharges ?? [])
            ComputeAllowanceCharge(ac, lineTotal);

        var allowances = Round((invoice.AllowanceCharges ?? []).Where(a => !a.IsCharge).Sum(a => a.Amount!.Value));
        var charges = Round((invoice.AllowanceCharges ?? []).Where(a => a.IsCharge).Sum(a => a.Amount!.Value));
        var taxExclusive = Round(lineTotal - allowances + charges);

        foreach (var tax in invoice.Taxes ?? [])
        {
            tax.TaxableAmount ??= taxExclusive;
            tax.Amount ??= Round(tax.TaxableAmount.Value * (tax.Percent ?? 0m) / 100m);
        }
        var taxAmount = Round((invoice.Taxes ?? []).Sum(t => t.Amount!.Value));
        var taxInclusive = Round(taxExclusive + taxAmount);
        var prepaid = Round(invoice.PrepaidAmount ?? 0m);

        invoice.Totals = new TotalsDto
        {
            LineExtensionAmount = Round(lineTotal),
            AllowanceTotalAmount = allowances,
            ChargeTotalAmount = charges,
            TaxExclusiveAmount = taxExclusive,
            TaxAmount = taxAmount,
            TaxInclusiveAmount = taxInclusive,
            PrepaidAmount = prepaid,
            PayableAmount = Round(taxInclusive - prepaid)
        };
    }

    private static void ComputeAllowanceCharge(AllowanceChargeDto ac, decimal defaultBase)
    {
        if (ac.Amount is null && ac.Percent is not null)
        {
            ac.BaseAmount ??= defaultBase;
            ac.Amount = Round(ac.BaseAmount.Value * ac.Percent.Value / 100m);
        }
        ac.Amount ??= 0m;
    }

    /// <summary>Business validation beyond data annotations. Returns field → messages.</summary>
    public static Dictionary<string, string[]> Validate(InvoiceDto invoice)
    {
        var errors = new Dictionary<string, List<string>>();
        void Add(string field, string message)
        {
            if (!errors.TryGetValue(field, out var list)) errors[field] = list = [];
            list.Add(message);
        }

        if (string.IsNullOrWhiteSpace(invoice.InvoiceNumber)) Add("invoiceNumber", "Invoice number is required.");
        if (!CodeLists.IsCurrency(invoice.Currency))
            Add("currency", $"'{invoice.Currency}' is not an ISO 4217 currency code.");
        if (invoice.DueDate is not null && invoice.IssueDate is not null && invoice.DueDate < invoice.IssueDate)
            Add("dueDate", "Due date is before the issue date.");
        if (invoice.InvoicePeriod is { } p && p.EndDate < p.StartDate)
            Add("invoicePeriod", "End date is before the start date.");
        if (!string.IsNullOrWhiteSpace(invoice.Payment?.MeansCode) && !CodeLists.IsPaymentMeans(invoice.Payment.MeansCode))
            Add("payment.meansCode", $"'{invoice.Payment.MeansCode}' is not an X12 payment method type code " +
                                     "(e.g. 30 credit transfer, 31 debit transfer, 20 check, ZZ mutually defined).");

        ValidateParty(invoice.Seller, "seller", Add, identifierRequired: false);
        ValidateParty(invoice.Buyer, "buyer", Add, identifierRequired: false);

        if (invoice.Lines.Count == 0) Add("lines", "At least one invoice line is required.");
        for (var i = 0; i < invoice.Lines.Count; i++)
        {
            var line = invoice.Lines[i];
            if (string.IsNullOrWhiteSpace(line.ItemName)) Add($"lines[{i}].itemName", "Item name is required.");
            if (line.UnitPrice < 0) Add($"lines[{i}].unitPrice", "Unit price must not be negative (use an allowance).");
            if (line.Gtin is not null && !line.Gtin.All(char.IsDigit))
                Add($"lines[{i}].gtin", "GTIN must be numeric.");
            foreach (var ac in line.AllowanceCharges ?? [])
                if (ac.Amount is null && ac.Percent is null)
                    Add($"lines[{i}].allowanceCharges", "Amount or percent is required.");
        }
        foreach (var ac in invoice.AllowanceCharges ?? [])
            if (ac.Amount is null && ac.Percent is null)
                Add("allowanceCharges", "Amount or percent is required.");
        foreach (var tax in invoice.Taxes ?? [])
        {
            if (string.IsNullOrWhiteSpace(tax.CategoryCode)) Add("taxes", "Tax category code is required.");
            if (tax.Amount is null && tax.Percent is null) Add("taxes", "Tax amount or percent is required.");
        }

        var duplicateLineIds = invoice.Lines.Where(l => l.Id is not null).GroupBy(l => l.Id).Where(g => g.Count() > 1);
        foreach (var g in duplicateLineIds) Add("lines", $"Duplicate line id '{g.Key}'.");

        return errors.ToDictionary(e => e.Key, e => e.Value.ToArray());
    }

    private static void ValidateParty(PartyDto party, string name, Action<string, string> add, bool identifierRequired)
    {
        if (string.IsNullOrWhiteSpace(party.Name)) add($"{name}.name", "Name is required.");
        if (party.Identifier is not null && !ParticipantIdentifier.TryParse(party.Identifier, out _, out var error))
            add($"{name}.identifier", error);
        else if (identifierRequired && party.Identifier is null)
            add($"{name}.identifier", "Identifier is required.");
        if (party.Address is { } a && !CodeLists.IsCountry(a.Country))
            add($"{name}.address.country", $"'{a.Country}' is not an ISO 3166-1 alpha-2 country code.");
        if (!string.IsNullOrWhiteSpace(party.LegalName) && string.IsNullOrWhiteSpace(party.CompanyId))
            add($"{name}.companyId", "CompanyId is required when LegalName is given (PartyLegalEntity/CompanyID is 1..1).");
    }
}
