using System.Globalization;
using System.Xml.Linq;
using Compass.Api.Dbna;

namespace Compass.Api.Ubl;

/// <summary>MLR status reason codes (Profile for Message Level Response v1.0, section 6.2).</summary>
public static class MlrReason
{
    /// <summary>Network violation, e.g. unknown recipient or unsupported document type.</summary>
    public const string NetworkViolation = "NV";
    /// <summary>Syntax violation, e.g. XML that cannot be parsed.</summary>
    public const string SyntaxViolation = "SV";
    /// <summary>Data integrity constraint violation, e.g. wrong totals or code list values.</summary>
    public const string BusinessViolation = "BV";
}

public sealed record MlrError(string ReasonCode, string Description);

/// <summary>A document referenced by an MLR (BUS = business document, XHE = envelope, AS4 = AS4 message).</summary>
public sealed record MlrReference(string TypeCode, string Id, ParticipantIdentifier? Issuer, DateTimeOffset? IssuedAt = null);

/// <summary>Writers for the DBNAlliance response documents (UBL 2.3 ApplicationResponse).</summary>
public static class ResponseDocuments
{
    private static readonly XNamespace Ar = Ns.UblApplicationResponse;
    private static readonly XNamespace Cac = Ns.Cac;
    private static readonly XNamespace Cbc = Ns.Cbc;

    /// <summary>
    /// Receipt Acknowledgement (Profile for Receipt Acknowledgement v1.0): sent by Corner 4 to Corner 1
    /// and only means "RECEIVED". The profile's table and example name the root DocumentStatus, while its
    /// document type identifier is an ApplicationResponse; Compass follows the identifier.
    /// </summary>
    public static XDocument ReceiptAcknowledgement(string id, ParticipantIdentifier corner4, ParticipantIdentifier corner1,
        string referencedDocumentId, DateOnly? referencedIssueDate, string? note, DateTimeOffset now) =>
        Doc(new XElement(Ar + "ApplicationResponse",
            new XAttribute(XNamespace.Xmlns + "cac", Ns.Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Ns.Cbc),
            Cb("UBLVersionID", DbnaConstants.UblVersion),
            Cb("CustomizationID", DbnaConstants.DocTypeReceiptAcknowledgement),
            Cb("ID", id),
            Cb("IssueDate", now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            Cb("IssueTime", now.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "Z"),
            string.IsNullOrWhiteSpace(note) ? null : Cb("Note", note),
            PartyRef("SenderParty", corner4),
            PartyRef("ReceiverParty", corner1),
            new XElement(Cac + "DocumentResponse",
                new XElement(Cac + "Response", Cb("ResponseCode", "RECEIVED")),
                new XElement(Cac + "DocumentReference",
                    Cb("ID", referencedDocumentId),
                    referencedIssueDate is { } d ? Cb("IssueDate", d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) : null))));

    /// <summary>
    /// Message Level Response (Profile for Message Level Response v1.0): sent by Corner 3 to Corner 2
    /// within 24 hours when a received message cannot be delivered. One DocumentResponse per error.
    /// </summary>
    public static XDocument MessageLevelResponse(string id, ParticipantIdentifier corner3Ap, ParticipantIdentifier corner2Ap,
        IReadOnlyList<MlrError> errors, IReadOnlyList<MlrReference> references, DateTimeOffset now)
    {
        if (errors.Count == 0) throw new ArgumentException("An MLR must contain at least one error.", nameof(errors));
        if (!references.Any(r => r.TypeCode == "AS4"))
            throw new ArgumentException("An MLR must reference the AS4 message.", nameof(references));

        return Doc(new XElement(Ar + "ApplicationResponse",
            new XAttribute(XNamespace.Xmlns + "cac", Ns.Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Ns.Cbc),
            Cb("UBLVersionID", DbnaConstants.UblVersion),
            Cb("CustomizationID", DbnaConstants.DocTypeMessageLevelResponse),
            Cb("ID", id),
            Cb("IssueDate", now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            Cb("IssueTime", now.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "Z"),
            PartyRef("SenderParty", corner3Ap),
            PartyRef("ReceiverParty", corner2Ap),
            errors.Select(e => new XElement(Cac + "DocumentResponse",
                new XElement(Cac + "Response",
                    Cb("ResponseCode", "RE"),
                    Cb("Description", e.Description),
                    new XElement(Cac + "Status", Cb("StatusReasonCode", e.ReasonCode))),
                references.Select(r => new XElement(Cac + "DocumentReference",
                    Cb("ID", r.Id),
                    r.IssuedAt is { } at ? Cb("IssueDate", at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) : null,
                    r.IssuedAt is { } at2 ? Cb("IssueTime", at2.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "Z") : null,
                    Cb("DocumentTypeCode", r.TypeCode),
                    r.Issuer is { } issuer ? PartyRef("IssuerParty", issuer) : null))))));
    }

    private static XElement PartyRef(string name, ParticipantIdentifier id) =>
        new(Cac + name, new XElement(Cac + "PartyIdentification",
            new XElement(Cbc + "ID", new XAttribute("schemeID", id.Scheme), id.Value)));

    private static XElement Cb(string name, string value) => new(Cbc + name, value);

    private static XDocument Doc(XElement root) => new(new XDeclaration("1.0", "UTF-8", null), root);
}
