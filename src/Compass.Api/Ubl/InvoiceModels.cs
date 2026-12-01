using System.ComponentModel.DataAnnotations;

namespace Compass.Api.Ubl;

// The simple JSON shape Compass exposes for invoices. The same shape is used:
//   * as the request body of POST /api/v1/invoices (Compass converts it to a DBNAlliance Core Invoice), and
//   * inside invoice.received webhook events (Compass converts the received UBL back into it).
// Field names map 1:1 to the DBNAlliance "Profile for Core Invoice v1.1" (UBL 2.3).

/// <summary>An invoice in Compass JSON form.</summary>
public sealed class InvoiceDto
{
    /// <summary>Invoice number (cbc:ID). Must be unique per seller.</summary>
    [Required, MaxLength(200)]
    public string InvoiceNumber { get; set; } = "";

    /// <summary>Issue date (cbc:IssueDate). Defaults to today (UTC).</summary>
    public DateOnly? IssueDate { get; set; }

    /// <summary>Payment due date (cbc:DueDate).</summary>
    public DateOnly? DueDate { get; set; }

    /// <summary>ISO 4217 currency code (cbc:DocumentCurrencyCode). Defaults to USD.</summary>
    [MaxLength(3)]
    public string Currency { get; set; } = "USD";

    public string? Note { get; set; }

    /// <summary>Reference provided by the buyer, e.g. a cost center (cbc:BuyerReference).</summary>
    public string? BuyerReference { get; set; }

    /// <summary>Accounting cost text (cbc:AccountingCost).</summary>
    public string? AccountingCost { get; set; }

    /// <summary>Buyer's purchase order number (cac:OrderReference/cbc:ID).</summary>
    public string? PurchaseOrderNumber { get; set; }

    /// <summary>Seller's sales order number (cac:OrderReference/cbc:SalesOrderID).</summary>
    public string? SalesOrderNumber { get; set; }

    public string? ContractReference { get; set; }

    /// <summary>Numbers of earlier invoices this invoice refers to (cac:BillingReference).</summary>
    public List<string>? BillingReferences { get; set; }

    /// <summary>Despatch advice / packing slip numbers (cac:DespatchDocumentReference).</summary>
    public List<string>? DespatchReferences { get; set; }

    public PeriodDto? InvoicePeriod { get; set; }

    /// <summary>
    /// The seller (Supplier - Accounts Receivable). On send, Compass fills in the identifier with the
    /// sending customer's DBNAlliance Participant ID; you only provide name, address etc.
    /// </summary>
    [Required]
    public PartyDto Seller { get; set; } = new();

    /// <summary>
    /// The buyer (Customer - Accounts Payable). If no identifier is given, Compass uses the receiver's
    /// Participant ID.
    /// </summary>
    [Required]
    public PartyDto Buyer { get; set; } = new();

    public DeliveryDto? Delivery { get; set; }

    public PaymentDto? Payment { get; set; }

    /// <summary>Document level allowances (discounts) and charges.</summary>
    public List<AllowanceChargeDto>? AllowanceCharges { get; set; }

    /// <summary>Document level tax subtotals. Amount is computed from Percent when omitted.</summary>
    public List<TaxDto>? Taxes { get; set; }

    /// <summary>Amount already paid (cbc:PrepaidAmount), subtracted from the payable amount.</summary>
    public decimal? PrepaidAmount { get; set; }

    [Required, MinLength(1)]
    public List<InvoiceLineDto> Lines { get; set; } = [];

    /// <summary>Totals. Computed by Compass when sending; read from the document when receiving.</summary>
    public TotalsDto? Totals { get; set; }

    /// <summary>
    /// Files sent with the invoice (timesheets, proof of delivery, a PDF copy of the invoice, ...). When present,
    /// Compass sends a DBNAlliance Extended Invoice instead of a Core Invoice; see SendInvoiceRequest.AttachmentMode.
    /// On received invoices this lists the attachments without their content (see each DownloadUrl).
    /// </summary>
    public List<AttachmentDto>? Attachments { get; set; }
}

public sealed class PartyDto
{
    /// <summary>
    /// Identifier in "{scheme}::{value}" form, e.g. "DUNS::028916588" (cac:PartyIdentification/cbc:ID).
    /// </summary>
    public string? Identifier { get; set; }

    [Required, MaxLength(500)]
    public string Name { get; set; } = "";

    public AddressDto? Address { get; set; }

    /// <summary>Full legal name (cac:PartyLegalEntity/cbc:RegistrationName). Requires CompanyId.</summary>
    public string? LegalName { get; set; }

    /// <summary>Legal registration identifier (cac:PartyLegalEntity/cbc:CompanyID).</summary>
    public string? CompanyId { get; set; }

    public string? CompanyIdScheme { get; set; }

    public ContactDto? Contact { get; set; }

    /// <summary>The account number the other party uses for this party (cbc:CustomerAssignedAccountID).</summary>
    public string? CustomerAssignedAccountId { get; set; }

    /// <summary>Buyer only: the account number the seller uses for the buyer (cbc:SupplierAssignedAccountID).</summary>
    public string? SupplierAssignedAccountId { get; set; }
}

public sealed class AddressDto
{
    public List<string>? Lines { get; set; }
    public string? City { get; set; }
    public string? PostalCode { get; set; }

    /// <summary>State / province code, e.g. "CA" (cbc:CountrySubentityCode).</summary>
    public string? State { get; set; }

    /// <summary>ISO 3166-1 alpha-2 country code. Defaults to US.</summary>
    [MaxLength(2)]
    public string Country { get; set; } = "US";
}

public sealed class ContactDto
{
    public string? Name { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
}

public sealed class PeriodDto
{
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
}

public sealed class DeliveryDto
{
    public DateOnly? Date { get; set; }
    public AddressDto? Address { get; set; }
    public string? PartyName { get; set; }
}

public sealed class PaymentDto
{
    /// <summary>
    /// X12 payment method type code (cbc:PaymentMeansCode), e.g. "30" (credit transfer) or "31" (debit transfer).
    /// Allowed values: CodeLists.IsPaymentMeans. "ZZ" (mutually defined) when empty.
    /// </summary>
    public string? MeansCode { get; set; }

    /// <summary>Remittance reference the payer should quote (cbc:PaymentID).</summary>
    public string? PaymentId { get; set; }

    /// <summary>Payee bank account number (cac:PayeeFinancialAccount/cbc:ID).</summary>
    public string? AccountNumber { get; set; }

    public string? AccountName { get; set; }

    /// <summary>Bank branch / routing number (cac:FinancialInstitutionBranch/cbc:ID).</summary>
    public string? RoutingNumber { get; set; }

    /// <summary>Free text payment terms, e.g. "Net 30" (cac:PaymentTerms/cbc:Note).</summary>
    public string? Terms { get; set; }
}

public sealed class AllowanceChargeDto
{
    /// <summary>true = charge (adds to the total), false = allowance / discount.</summary>
    public bool IsCharge { get; set; }

    /// <summary>X12 special charge/allowance code (cbc:AllowanceChargeReasonCode).</summary>
    public string? ReasonCode { get; set; }

    public string? Reason { get; set; }

    /// <summary>Amount. Computed from Percent × BaseAmount when omitted.</summary>
    public decimal? Amount { get; set; }

    public decimal? Percent { get; set; }

    public decimal? BaseAmount { get; set; }

    /// <summary>Optional X12 tax type code of the allowance/charge (document level only).</summary>
    public string? TaxCategoryCode { get; set; }
}

public sealed class TaxDto
{
    /// <summary>X12 tax type code (cac:TaxCategory/cbc:ID), e.g. "LT" or "ST".</summary>
    [Required]
    public string CategoryCode { get; set; } = "";

    /// <summary>Tax rate in percent, e.g. 8.25.</summary>
    public decimal? Percent { get; set; }

    /// <summary>Taxable amount. Defaults to the invoice's tax exclusive amount.</summary>
    public decimal? TaxableAmount { get; set; }

    /// <summary>Tax amount. Computed as TaxableAmount × Percent / 100 when omitted.</summary>
    public decimal? Amount { get; set; }

    public string? ExemptionReason { get; set; }

    /// <summary>Tax scheme identifier (cac:TaxScheme/cbc:ID). Defaults to "TAX".</summary>
    public string? TaxScheme { get; set; }
}

public sealed class InvoiceLineDto
{
    /// <summary>Line number. Defaults to the position in the list.</summary>
    public string? Id { get; set; }

    public string? Note { get; set; }

    [Required]
    public decimal Quantity { get; set; }

    /// <summary>X12 unit of measure code, e.g. "EA".</summary>
    public string? UnitCode { get; set; }

    /// <summary>Net unit price (cac:Price/cbc:PriceAmount).</summary>
    [Required]
    public decimal UnitPrice { get; set; }

    /// <summary>Number of units the unit price applies to (cac:Price/cbc:BaseQuantity).</summary>
    public decimal? BaseQuantity { get; set; }

    [Required, MaxLength(500)]
    public string ItemName { get; set; } = "";

    public string? ItemDescription { get; set; }
    public string? SellerItemId { get; set; }
    public string? BuyerItemId { get; set; }

    /// <summary>GTIN of the item (cac:StandardItemIdentification, schemeID="GTIN").</summary>
    public string? Gtin { get; set; }

    public string? AccountingCost { get; set; }

    /// <summary>Line number on the buyer's purchase order (cac:OrderLineReference/cbc:LineID).</summary>
    public string? OrderLineId { get; set; }

    public List<AllowanceChargeDto>? AllowanceCharges { get; set; }

    /// <summary>Line tax (informational, cac:InvoiceLine/cac:TaxTotal).</summary>
    public LineTaxDto? Tax { get; set; }

    /// <summary>Net line amount. Computed by Compass when sending.</summary>
    public decimal? LineAmount { get; set; }
}

public sealed class LineTaxDto
{
    [Required]
    public string CategoryCode { get; set; } = "";

    /// <summary>Code list of the category code: "X12-TaxType" (default) or "X12-Exempt".</summary>
    public string CategoryScheme { get; set; } = "X12-TaxType";

    public decimal? Percent { get; set; }

    public decimal Amount { get; set; }

    public string? ExemptionReason { get; set; }
}

public sealed class TotalsDto
{
    public decimal LineExtensionAmount { get; set; }
    public decimal AllowanceTotalAmount { get; set; }
    public decimal ChargeTotalAmount { get; set; }
    public decimal TaxExclusiveAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal TaxInclusiveAmount { get; set; }
    public decimal PrepaidAmount { get; set; }
    public decimal PayableAmount { get; set; }
}
