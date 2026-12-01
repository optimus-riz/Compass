namespace Compass.Api.Dbna;

/// <summary>
/// Normative identifiers and values taken from the DBNAlliance published documents
/// (https://github.com/dbnalliance/published-documents).
/// </summary>
public static class DbnaConstants
{
    // ---- SML (Profile for SML v1.2, section 4.1) ----
    public const string SmlZoneProduction = "sml.dbnalliance.net";
    public const string SmlZoneTest = "sml.dbnalliance.com";
    public const string SmlZonePilot = "sml.dbnalliancepilot.net";

    /// <summary>NAPTR service value pointing to an SMP 2.0 service (SMP Profile v1.0, section 8).</summary>
    public const string SmlNaptrService = "oasis-bdxr-smp-2#dbnalliance-1.1";

    // ---- AS4 (Profile for AS4 v1.0) ----
    public const string As4TransportProfileId = "bdxr-as4-1.0#dbnalliance-1.0";
    public const string As4AgreementRef = "https://dbnalliance.org/agreements/access_point.html";

    // ---- Identifier schemes (Policy for Using Identifiers v1.2.1) ----
    public const string DocIdSchemeQns = "bdx-docid-qns";
    public const string DocIdSchemeJson = "bdx-docid-json";

    /// <summary>The process identifier used by all current DBNAlliance document types (Appendix B).</summary>
    public const string NoProcess = "bdx:noprocess";

    // ---- Business document types (Policy for Using Identifiers, Appendix B) ----
    public const string DocTypeCoreInvoice =
        "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##DBNAlliance-1.0-data-Core";
    public const string DocTypeCoreCreditNote =
        "urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2::CreditNote##DBNAlliance-1.0-data-Core";
    public const string DocTypeExtendedInvoiceEmbedded =
        "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##DBNAlliance-1.0-data-Extended-embeddedattachments";
    public const string DocTypeExtendedInvoiceEnvelope =
        "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##DBNAlliance-1.0-data-Extended-envelopeattachments";
    public const string DocTypeMessageLevelResponse =
        "urn:oasis:names:specification:ubl:schema:xsd:ApplicationResponse-2::ApplicationResponse##DBNAlliance-1.0-data-messagelevelresponse";
    public const string DocTypeReceiptAcknowledgement =
        "urn:oasis:names:specification:ubl:schema:xsd:ApplicationResponse-2::ApplicationResponse##DBNAlliance-1.0-data-receiptacknowledgement";
    public const string DocTypeInvoiceStatusRequest =
        "urn:oasis:names:specification:ubl:schema:xsd:DocumentStatusRequest-2::DocumentStatusRequest##DBNAlliance-1.0-data-invoicestatusrequest";
    public const string DocTypeInvoiceStatus =
        "urn:oasis:names:specification:ubl:schema:xsd:DocumentStatus-2::DocumentStatus##DBNAlliance-1.0-data-invoicestatus";

    // ---- Other spellings of the response document types ----
    // Some Access Points register the responses without "data-" and with a lowercase "dbnalliance" (Avalara's
    // Test SMP, November 2026), and the Receipt Acknowledgement profile's own example writes
    // "receipt-acknowledgement". Compass accepts all of them and sends whichever one the receiver registered.
    private const string ApplicationResponsePrefix =
        "urn:oasis:names:specification:ubl:schema:xsd:ApplicationResponse-2::ApplicationResponse##";

    public const string DocTypeReceiptAcknowledgementAlt = ApplicationResponsePrefix + "dbnalliance-1.0-receiptacknowledgement";
    public const string DocTypeMessageLevelResponseAlt = ApplicationResponsePrefix + "dbnalliance-1.0-messagelevelresponse";

    public static readonly IReadOnlyList<string> ReceiptAcknowledgementSpellings =
    [
        DocTypeReceiptAcknowledgement, DocTypeReceiptAcknowledgementAlt,
        ApplicationResponsePrefix + "DBNAlliance-1.0-data-receipt-acknowledgement"
    ];

    public static readonly IReadOnlyList<string> MessageLevelResponseSpellings =
        [DocTypeMessageLevelResponse, DocTypeMessageLevelResponseAlt];

    public static bool IsReceiptAcknowledgement(string? documentTypeId) => Matches(ReceiptAcknowledgementSpellings, documentTypeId);

    public static bool IsMessageLevelResponse(string? documentTypeId) => Matches(MessageLevelResponseSpellings, documentTypeId);

    /// <summary>Every accepted spelling of a document type, the profile's spelling first.</summary>
    public static IReadOnlyList<string> SpellingsOf(string documentTypeId) =>
        IsReceiptAcknowledgement(documentTypeId) ? ReceiptAcknowledgementSpellings
        : IsMessageLevelResponse(documentTypeId) ? MessageLevelResponseSpellings
        : [documentTypeId];

    /// <summary>The receiver's own spelling of a document type, taken from the types it registered; null when absent.</summary>
    public static string? FindRegisteredSpelling(string documentTypeId, IEnumerable<string> registered)
    {
        var list = registered.ToList();
        foreach (var spelling in SpellingsOf(documentTypeId))
            if (list.FirstOrDefault(r => string.Equals(r, spelling, StringComparison.OrdinalIgnoreCase)) is { } hit)
                return hit;
        return null;
    }

    private static bool Matches(IReadOnlyList<string> spellings, string? documentTypeId) =>
        documentTypeId is not null && spellings.Contains(documentTypeId.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>All business document types listed in Appendix B of the identifier policy.</summary>
    public static readonly IReadOnlyList<string> KnownDocumentTypes =
    [
        DocTypeCoreInvoice, DocTypeCoreCreditNote, DocTypeExtendedInvoiceEmbedded, DocTypeExtendedInvoiceEnvelope,
        DocTypeMessageLevelResponse, DocTypeReceiptAcknowledgement, DocTypeInvoiceStatusRequest, DocTypeInvoiceStatus
    ];

    // ---- XHE envelope (Profile for XHE Envelope v1.0) ----
    public const string XheProfileId = "dbnalliance-envelope-1.0";
    public const string XheCustomizationId =
        "http://docs.oasis-open.org/bdxr/ns/XHE/1/ExchangeHeaderEnvelope::XHE##dbnalliance-envelope-1.0";
    public const string XheEncryptionCertificateTypeCode = "dbnalliance-envelope-1.0#encryption";

    // ---- UBL ----
    public const string UblVersion = "2.3";
}

/// <summary>XML namespaces used by Compass.</summary>
public static class Ns
{
    public const string UblInvoice = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    public const string UblCreditNote = "urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2";
    public const string UblApplicationResponse = "urn:oasis:names:specification:ubl:schema:xsd:ApplicationResponse-2";
    public const string Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    public const string Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    public const string Xhe = "http://docs.oasis-open.org/bdxr/ns/XHE/1/ExchangeHeaderEnvelope";
    public const string Xha = "http://docs.oasis-open.org/bdxr/ns/XHE/1/AggregateComponents";
    public const string Xhb = "http://docs.oasis-open.org/bdxr/ns/XHE/1/BasicComponents";
    public const string XheExt = "http://docs.oasis-open.org/bdxr/ns/XHE/1/ExtensionComponents";

    public const string SmpServiceGroup = "http://docs.oasis-open.org/bdxr/ns/SMP/2/ServiceGroup";
    public const string SmpServiceMetadata = "http://docs.oasis-open.org/bdxr/ns/SMP/2/ServiceMetadata";
    public const string Sma = "http://docs.oasis-open.org/bdxr/ns/SMP/2/AggregateComponents";
    public const string Smb = "http://docs.oasis-open.org/bdxr/ns/SMP/2/BasicComponents";

    public const string XmlDsig = "http://www.w3.org/2000/09/xmldsig#";
}
