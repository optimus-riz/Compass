using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Compass.Api.Dbna;

namespace Compass.Api.Xhe;

/// <summary>One payload of an XHE envelope.</summary>
public sealed record XhePayload(
    int Id,
    string ContentType,
    string? DocumentTypeId,
    string? ProcessId,
    string? Description,
    bool Encrypted,
    XElement? XmlContent,
    string? TextContent,
    string? ExternalReference);

/// <summary>A parsed or to-be-written DBNAlliance XHE envelope (Profile for XHE Envelope v1.0).</summary>
public sealed record XheEnvelope(
    string HeaderId,
    DateTimeOffset CreatedAt,
    ParticipantIdentifier From,
    IReadOnlyList<ParticipantIdentifier> To,
    IReadOnlyList<XhePayload> Payloads)
{
    public XhePayload Principal => Payloads[0];
}

public sealed class XheException(string message) : Exception(message);

/// <summary>
/// An additional payload (an attachment) written after the principal business document. The XHE profile has no
/// file name field, so the file name goes into Payload/Description.
/// </summary>
public sealed record XheAttachmentPayload(string FileName, string MimeType, byte[] Content);

public static class XheSerializer
{
    private static readonly XNamespace X = Ns.Xhe;
    private static readonly XNamespace Xha = Ns.Xha;
    private static readonly XNamespace Xhb = Ns.Xhb;

    /// <summary>
    /// Creates an envelope with an unencrypted XML business document as principal payload (ID 1) and, optionally,
    /// attachments as further payloads (ID 2, 3, ...; XHE profile section 5.3).
    /// </summary>
    public static XDocument Create(string headerId, DateTimeOffset createdAt, ParticipantIdentifier from,
        ParticipantIdentifier to, XElement businessDocument, string documentTypeId, string? processId, string? description,
        IReadOnlyList<XheAttachmentPayload>? attachments = null)
    {
        var root = new XElement(X + "XHE",
            new XAttribute(XNamespace.Xmlns + "xha", Ns.Xha),
            new XAttribute(XNamespace.Xmlns + "xhb", Ns.Xhb),
            new XElement(Xhb + "XHEVersionID", "1.0"),
            new XElement(Xhb + "CustomizationID", new XAttribute("schemeID", DbnaConstants.DocIdSchemeQns), DbnaConstants.XheCustomizationId),
            new XElement(Xhb + "ProfileID", DbnaConstants.XheProfileId),
            new XElement(Xha + "Header",
                new XElement(Xhb + "ID", headerId),
                new XElement(Xhb + "CreationDateTime", createdAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                new XElement(Xha + "FromParty", PartyIdentification(from)),
                new XElement(Xha + "ToParty", PartyIdentification(to))),
            new XElement(Xha + "Payloads",
                new XElement(Xha + "Payload",
                    new XElement(Xhb + "ID", "1"),
                    description is null ? null : new XElement(Xhb + "Description", description),
                    new XElement(Xhb + "ContentTypeCode", new XAttribute("listID", "MIME"), "application/xml"),
                    new XElement(Xhb + "CustomizationID", new XAttribute("schemeID", DbnaConstants.DocIdSchemeQns), documentTypeId),
                    processId is null ? null : new XElement(Xhb + "ProfileID", processId),
                    new XElement(Xhb + "InstanceEncryptionIndicator", "false"),
                    new XElement(Xha + "PayloadContent", new XElement(businessDocument))),
                (attachments ?? []).Select((a, i) => AttachmentPayload(i + 2, a))));
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
    }

    /// <summary>
    /// XHE profile, payload table: ContentTypeCode is the IANA MIME type; CustomizationID and ProfileID are only used
    /// when the payload has a DBNAlliance business document profile (attachments have none). PayloadContent holds XML
    /// as XML, entirely textual content as text, and anything else base64 encoded.
    /// </summary>
    private static XElement AttachmentPayload(int id, XheAttachmentPayload a)
    {
        object content;
        // PayloadContent only accepts elements from another namespace (XHE 1.0 XSD: ##other). XML without a namespace
        // (or in the XHE namespace) would break schema validation of the envelope, so it is sent as (escaped) text.
        var xmlRoot = Compass.Api.Ubl.Attachments.IsXmlMimeType(a.MimeType) ? ParseXml(a.Content).Root : null;
        if (xmlRoot is not null && xmlRoot.Name.NamespaceName.Length > 0 && xmlRoot.Name.Namespace != Xha)
            content = new XElement(xmlRoot);
        else if (Compass.Api.Ubl.Attachments.IsTextualMimeType(a.MimeType))
            content = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(a.Content);
        else
            content = Convert.ToBase64String(a.Content);

        return new XElement(Xha + "Payload",
            new XElement(Xhb + "ID", id.ToString(CultureInfo.InvariantCulture)),
            new XElement(Xhb + "Description", a.FileName),
            new XElement(Xhb + "ContentTypeCode", new XAttribute("listID", "MIME"), a.MimeType),
            new XElement(Xhb + "InstanceEncryptionIndicator", "false"),
            new XElement(Xha + "PayloadContent", content));
    }

    private static XElement PartyIdentification(ParticipantIdentifier id) =>
        new(Xha + "PartyIdentification", new XElement(Xhb + "ID", new XAttribute("schemeID", id.Scheme), id.Value));

    public static byte[] ToUtf8Bytes(XDocument doc)
    {
        using var ms = new MemoryStream();
        using (var w = XmlWriter.Create(ms, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false }))
            doc.Save(w);
        return ms.ToArray();
    }

    /// <summary>Safe XML parsing (no DTDs / external entities).</summary>
    public static XDocument ParseXml(byte[] bytes)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 200_000_000
        };
        using var ms = new MemoryStream(bytes);
        using var reader = XmlReader.Create(ms, settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    /// <summary>Parses and validates an XHE envelope against the DBNAlliance XHE profile rules.</summary>
    public static XheEnvelope Parse(XDocument doc)
    {
        var root = doc.Root ?? throw new XheException("Empty document.");
        if (root.Name != X + "XHE") throw new XheException($"Root element is {root.Name}, expected {X + "XHE"}.");

        var version = root.Element(Xhb + "XHEVersionID")?.Value.Trim();
        if (version != "1.0") throw new XheException($"XHEVersionID must be 1.0 (was '{version}').");
        var profile = root.Element(Xhb + "ProfileID")?.Value.Trim();
        if (!string.Equals(profile, DbnaConstants.XheProfileId, StringComparison.OrdinalIgnoreCase))
            throw new XheException($"Envelope ProfileID must be '{DbnaConstants.XheProfileId}' (was '{profile}').");

        var header = root.Element(Xha + "Header") ?? throw new XheException("Header is missing.");
        var headerId = header.Element(Xhb + "ID")?.Value.Trim();
        if (string.IsNullOrEmpty(headerId)) throw new XheException("Header/ID is missing.");
        var created = DateTimeOffset.TryParse(header.Element(Xhb + "CreationDateTime")?.Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var c) ? c : throw new XheException("Header/CreationDateTime is missing or invalid.");

        var from = ParseParty(header.Element(Xha + "FromParty"), "FromParty");
        var to = header.Elements(Xha + "ToParty").Select(p => ParseParty(p, "ToParty")).ToList();
        if (to.Count == 0) throw new XheException("At least one ToParty is required.");

        var payloads = new List<XhePayload>();
        foreach (var p in root.Element(Xha + "Payloads")?.Elements(Xha + "Payload") ?? [])
        {
            var id = int.TryParse(p.Element(Xhb + "ID")?.Value, out var pid) ? pid : -1;
            if (id != payloads.Count + 1) throw new XheException("Payload IDs must be numbered sequentially starting with 1.");
            var content = p.Element(Xha + "PayloadContent");
            var external = p.Element(Xha + "PayloadExternalReference")?.Element(Xhb + "ID")?.Value.Trim();
            if ((content is null) == (external is null))
                throw new XheException($"Payload {id} must have exactly one of PayloadContent or PayloadExternalReference.");
            var encrypted = string.Equals(p.Element(Xhb + "InstanceEncryptionIndicator")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            var xml = content?.Elements().FirstOrDefault();
            payloads.Add(new XhePayload(
                id,
                p.Element(Xhb + "ContentTypeCode")?.Value.Trim() ?? "application/xml",
                p.Element(Xhb + "CustomizationID")?.Value.Trim(),
                p.Element(Xhb + "ProfileID")?.Value.Trim(),
                p.Element(Xhb + "Description")?.Value.Trim(),
                encrypted,
                xml,
                xml is null ? content?.Value : null,
                external));
        }

        if (payloads.Count == 0) throw new XheException("An envelope must contain at least one payload.");
        if (payloads[0].ExternalReference is not null)
            throw new XheException("The principal business document (payload 1) must be conveyed inside the envelope.");

        return new XheEnvelope(headerId, created, from, to, payloads);
    }

    private static ParticipantIdentifier ParseParty(XElement? party, string name)
    {
        var id = party?.Element(Xha + "PartyIdentification")?.Element(Xhb + "ID")
                 ?? throw new XheException($"{name}/PartyIdentification/ID is missing.");
        if (!ParticipantIdentifier.TryCreate(id.Attribute("schemeID")?.Value, id.Value, out var pid, out var error))
            throw new XheException($"{name}: {error}");
        return pid;
    }
}
