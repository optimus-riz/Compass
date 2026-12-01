using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Compass.Api.Dbna;
using Compass.Api.Xhe;

namespace Compass.Api.Ubl;

// Invoice attachments (DBNAlliance "Profile for Extended Invoice v1.0" and "Profile for XHE Envelope v1.0"):
//
//   * Embedded: the file is base64 inside the invoice, in
//     cac:AdditionalDocumentReference/cac:Attachment/cbc:EmbeddedDocumentBinaryObject (@mimeCode, @filename).
//     The invoice is sent as "...##DBNAlliance-1.0-data-Extended-embeddedattachments". Extended Invoice section 3.2:
//     an AdditionalDocumentReference MUST NOT carry an image of the invoice itself, so a PDF copy of the invoice is
//     not allowed here.
//   * Envelope: the file is an extra payload (ID 2, 3, ...) of the XHE envelope, after the invoice (payload 1). The
//     invoice is sent as "...##DBNAlliance-1.0-data-Extended-envelopeattachments". XHE profile section 5.3 allows a
//     PDF rendering of the invoice here. Supporting documents are also listed in the invoice as an
//     AdditionalDocumentReference (ID + description, no content); the invoice copy is not (see above).

/// <summary>How the attachments of an invoice are sent.</summary>
public enum AttachmentMode
{
    /// <summary>Inside the invoice XML (Extended Invoice, embedded attachments).</summary>
    Embedded,

    /// <summary>As extra payloads of the XHE envelope (Extended Invoice, envelope attachments).</summary>
    Envelope
}

/// <summary>A file sent with, or received with, an invoice.</summary>
public sealed class AttachmentDto
{
    /// <summary>
    /// Identifier of the document (cac:AdditionalDocumentReference/cbc:ID), e.g. "TIMESHEET-0042".
    /// Defaults to the file name.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>File name including the extension, e.g. "timesheet.pdf".</summary>
    public string FileName { get; set; } = "";

    /// <summary>MIME type, e.g. "application/pdf", "image/png", "image/jpeg", "text/csv".</summary>
    public string MimeType { get; set; } = "";

    /// <summary>The file, base64 encoded. Required when sending; not returned when receiving (use the download link).</summary>
    public string? Content { get; set; }

    /// <summary>Optional description (cbc:DocumentDescription).</summary>
    public string? Description { get; set; }

    /// <summary>Optional kind of document (cbc:DocumentType), e.g. "Timesheet" or "Proof of delivery".</summary>
    public string? DocumentType { get; set; }

    /// <summary>
    /// true when the file is a copy (PDF, image) of the invoice itself. Only allowed with attachmentMode "envelope":
    /// the Extended Invoice profile forbids an image of the invoice in the invoice XML.
    /// </summary>
    public bool IsInvoiceCopy { get; set; }

    /// <summary>Set by Compass on received documents: "embedded" or "envelope".</summary>
    public string? Source { get; set; }

    /// <summary>Set by Compass on received documents: size of the file in bytes.</summary>
    public long? Size { get; set; }

    /// <summary>Set by Compass on received documents: where to download the file.</summary>
    public string? DownloadUrl { get; set; }

    /// <summary>Set by Compass on received documents: the URL of a file that was referenced instead of attached.</summary>
    public string? ExternalUrl { get; set; }
}

/// <summary>An attachment that passed validation, decoded and ready to be written.</summary>
public sealed record PreparedAttachment(string Id, string FileName, string MimeType, byte[] Content, string? Description,
    string? DocumentType, bool IsInvoiceCopy);

/// <summary>An attachment found in a received or sent document.</summary>
public sealed record FoundAttachment(int Index, string Source, string? Id, string FileName, string MimeType, string? Description,
    string? DocumentType, byte[]? Content, string? ExternalUrl);

public static partial class Attachments
{
    public const int MaxFileBytes = 10 * 1024 * 1024;
    public const int MaxTotalBytes = 25 * 1024 * 1024;
    public const int MaxCount = 20;

    /// <summary>Allows "type/subtype" with the characters RFC 6838 permits, no parameters.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]{0,126}/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]{0,126}$")]
    private static partial Regex MimeTypeRegex();

    public static string DocumentTypeFor(AttachmentMode mode) => mode == AttachmentMode.Embedded
        ? DbnaConstants.DocTypeExtendedInvoiceEmbedded
        : DbnaConstants.DocTypeExtendedInvoiceEnvelope;

    /// <summary>
    /// Validates and decodes the attachments of a send request. Errors are reported with
    /// <paramref name="add"/>(field, message); the result is only complete when no error was reported.
    /// </summary>
    public static List<PreparedAttachment> Prepare(List<AttachmentDto>? attachments, AttachmentMode mode, Action<string, string> add)
    {
        var result = new List<PreparedAttachment>();
        if (attachments is null || attachments.Count == 0) return result;
        if (attachments.Count > MaxCount) add("invoice.attachments", $"At most {MaxCount} attachments are allowed.");

        long total = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < attachments.Count; i++)
        {
            var a = attachments[i];
            var f = $"invoice.attachments[{i}]";
            var ok = true;
            void Error(string field, string message) { ok = false; add(field, message); }

            var fileName = a.FileName?.Trim() ?? "";
            if (fileName.Length == 0) Error($"{f}.fileName", "File name is required, e.g. \"timesheet.pdf\".");
            else if (fileName.Length > 200) Error($"{f}.fileName", "File name must be at most 200 characters.");
            else if (fileName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || fileName.Any(char.IsControl))
                Error($"{f}.fileName", "File name must not contain a path or any of / \\ : * ? \" < > |.");

            var mime = a.MimeType?.Trim() ?? "";
            if (!MimeTypeRegex().IsMatch(mime))
                Error($"{f}.mimeType", "MIME type is required, e.g. \"application/pdf\", \"image/png\", \"image/jpeg\" or \"text/csv\".");

            byte[] bytes = [];
            if (string.IsNullOrWhiteSpace(a.Content)) Error($"{f}.content", "Content (the file, base64 encoded) is required.");
            else if (!TryDecodeBase64(a.Content, out bytes)) Error($"{f}.content", "Content is not valid base64.");
            else if (bytes.Length == 0) Error($"{f}.content", "The file is empty.");
            else if (bytes.Length > MaxFileBytes)
                Error($"{f}.content", $"The file is {bytes.Length:N0} bytes; the limit is {MaxFileBytes:N0} bytes (10 MB).");

            if (a.IsInvoiceCopy && mode == AttachmentMode.Embedded)
                Error($"{f}.isInvoiceCopy", "A copy of the invoice itself cannot be embedded in the invoice (Extended Invoice " +
                                            "profile, AdditionalDocumentReference). Send it with \"attachmentMode\": \"envelope\".");

            var id = string.IsNullOrWhiteSpace(a.Id) ? fileName : a.Id.Trim();
            if (id.Length > 200) Error($"{f}.id", "Id must be at most 200 characters.");
            else if (id.Length > 0 && !ids.Add(id)) Error($"{f}.id", $"Two attachments have the id '{id}'. Give each a unique id or file name.");

            if (ok && mode == AttachmentMode.Envelope && IsXmlMimeType(mime) && (!TryParseXml(bytes, out _) || !IsXmlSafeText(bytes)))
                Error($"{f}.content", $"A '{mime}' file must be well-formed UTF-8 XML (it is sent as XML inside the envelope).");
            else if (ok && mode == AttachmentMode.Envelope && IsTextualMimeType(mime) && !IsXmlMimeType(mime) && !IsXmlSafeText(bytes))
                Error($"{f}.content", $"A '{mime}' file must be UTF-8 text without control characters (it is sent as text " +
                                      "inside the envelope). Use application/octet-stream to send it as binary.");

            total += bytes.Length;
            if (ok)
                result.Add(new PreparedAttachment(id, fileName, mime, bytes, Trim(a.Description), Trim(a.DocumentType), a.IsInvoiceCopy));
        }
        if (total > MaxTotalBytes)
            add("invoice.attachments", $"The attachments are {total:N0} bytes in total; the limit is {MaxTotalBytes:N0} bytes (25 MB).");
        return result;
    }

    /// <summary>
    /// XHE profile, PayloadContent: XML is included as XML, entirely textual content as (escaped) text and binary
    /// content base64 encoded. The same split as phase4 / dbnalliance-xhe (DBNAllianceXHEDataReader.isTextualPayloadContent).
    /// </summary>
    public static bool IsTextualMimeType(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime)) return false;
        var m = mime.Trim().ToLowerInvariant();
        var semicolon = m.IndexOf(';');
        if (semicolon >= 0) m = m[..semicolon].Trim();
        return m.StartsWith("text/", StringComparison.Ordinal) || m is "application/xml" or "application/json" or "application/yaml" ||
               m.EndsWith("+xml", StringComparison.Ordinal) || m.EndsWith("+json", StringComparison.Ordinal);
    }

    public static bool IsXmlMimeType(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime)) return false;
        var m = mime.Trim().ToLowerInvariant();
        var semicolon = m.IndexOf(';');
        if (semicolon >= 0) m = m[..semicolon].Trim();
        return m is "application/xml" or "text/xml" || m.EndsWith("+xml", StringComparison.Ordinal);
    }

    /// <summary>The cac:AdditionalDocumentReference elements for the invoice (UBL element order).</summary>
    public static IEnumerable<XElement> DocumentReferences(IReadOnlyList<PreparedAttachment> attachments, AttachmentMode mode)
    {
        XNamespace cac = Ns.Cac, cbc = Ns.Cbc;
        var payload = 1;
        foreach (var a in attachments)
        {
            if (mode == AttachmentMode.Envelope) payload++;
            // A copy of the invoice must not be conveyed through an AdditionalDocumentReference (Extended Invoice 3.2).
            if (a.IsInvoiceCopy) continue;
            yield return new XElement(cac + "AdditionalDocumentReference",
                new XElement(cbc + "ID", a.Id),
                a.DocumentType is null ? null : new XElement(cbc + "DocumentType", a.DocumentType),
                mode == AttachmentMode.Envelope
                    ? new XElement(cbc + "DocumentDescription",
                        $"{a.Description ?? a.FileName} (sent as payload {payload} of the XHE envelope, file '{a.FileName}', {a.MimeType})")
                    : a.Description is null ? null : new XElement(cbc + "DocumentDescription", a.Description),
                mode == AttachmentMode.Embedded
                    ? new XElement(cac + "Attachment",
                        new XElement(cbc + "EmbeddedDocumentBinaryObject",
                            new XAttribute("mimeCode", a.MimeType),
                            new XAttribute("filename", a.FileName),
                            Convert.ToBase64String(a.Content)))
                    : null);
        }
    }

    /// <summary>The extra XHE payloads (ID 2, 3, ...) for envelope attachments.</summary>
    public static List<XheAttachmentPayload> EnvelopePayloads(IReadOnlyList<PreparedAttachment> attachments) =>
        attachments.Select(a => new XheAttachmentPayload(a.FileName, a.MimeType, a.Content)).ToList();

    /// <summary>
    /// Every attachment of a document: files embedded in the UBL (AdditionalDocumentReference) and extra payloads
    /// of the XHE envelope. External references are listed with their URL and no content.
    /// </summary>
    public static List<FoundAttachment> Find(XElement? ubl, XheEnvelope? envelope)
    {
        XNamespace cac = Ns.Cac, cbc = Ns.Cbc;
        var found = new List<FoundAttachment>();

        foreach (var adr in ubl?.Elements(cac + "AdditionalDocumentReference") ?? [])
        {
            var id = V(adr, cbc + "ID");
            var description = V(adr, cbc + "DocumentDescription");
            var documentType = V(adr, cbc + "DocumentType");
            var attachment = adr.Element(cac + "Attachment");
            var binary = attachment?.Element(cbc + "EmbeddedDocumentBinaryObject");
            var external = V(attachment?.Element(cac + "ExternalReference"), cbc + "URI");
            if (binary is not null)
            {
                var mime = binary.Attribute("mimeCode")?.Value.Trim() ?? "application/octet-stream";
                var name = SafeFileName(binary.Attribute("filename")?.Value) ?? DefaultFileName(id, found.Count + 1, mime);
                byte[]? content = TryDecodeBase64(binary.Value, out var bytes) ? bytes : null;
                found.Add(new FoundAttachment(found.Count + 1, "embedded", id, name, mime, description, documentType, content, null));
            }
            else if (external is not null)
            {
                found.Add(new FoundAttachment(found.Count + 1, "external", id, SafeFileName(Path.GetFileName(external)) ?? id ?? "external",
                    V(attachment?.Element(cac + "ExternalReference"), cbc + "MimeCode") ?? "application/octet-stream",
                    description, documentType, null, external));
            }
        }

        foreach (var p in envelope?.Payloads.Skip(1) ?? [])
        {
            var mime = string.IsNullOrWhiteSpace(p.ContentType) ? "application/octet-stream" : p.ContentType;
            var name = SafeFileName(p.Description) ?? DefaultFileName(null, found.Count + 1, mime);
            if (p.ExternalReference is not null)
            {
                found.Add(new FoundAttachment(found.Count + 1, "external", null, name, mime, p.Description, null, null, p.ExternalReference));
                continue;
            }
            byte[]? content = null;
            if (p.Encrypted) content = null;
            else if (p.XmlContent is not null)
                content = XheSerializer.ToUtf8Bytes(new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement(p.XmlContent)));
            else if (IsTextualMimeType(mime)) content = Encoding.UTF8.GetBytes(p.TextContent ?? "");
            else if (TryDecodeBase64(p.TextContent, out var bytes)) content = bytes;
            found.Add(new FoundAttachment(found.Count + 1, "envelope", null, name, mime,
                p.Encrypted ? "Encrypted payload (cannot be opened by this Access Point)" : p.Description, null, content, null));
        }
        return found;
    }

    /// <summary>The JSON form of a found attachment (no content; <paramref name="downloadBase"/> + index to download).</summary>
    public static AttachmentDto ToDto(FoundAttachment a, string downloadBase) => new()
    {
        Id = a.Id,
        FileName = a.FileName,
        MimeType = a.MimeType,
        Description = a.Description,
        DocumentType = a.DocumentType,
        Source = a.Source,
        Size = a.Content?.LongLength,
        DownloadUrl = a.Content is null ? null : $"{downloadBase}/{a.Index}",
        ExternalUrl = a.ExternalUrl
    };

    public static bool TryDecodeBase64(string? text, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        // Accept a data URL ("data:application/pdf;base64,....") as pasted from a browser.
        if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && s.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is var at and > 0)
            s = s[(at + 8)..];
        var clean = new StringBuilder(s.Length);
        foreach (var c in s)
            if (!char.IsWhiteSpace(c)) clean.Append(c);
        try
        {
            bytes = Convert.FromBase64String(clean.ToString());
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static bool TryParseXml(byte[] bytes, out XElement? root)
    {
        root = null;
        try
        {
            root = XheSerializer.ParseXml(bytes).Root;
            return root is not null;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>Valid UTF-8 that contains only characters allowed in XML 1.0 (tab, CR and LF are fine).</summary>
    internal static bool IsXmlSafeText(byte[] bytes)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        try
        {
            XmlConvert.VerifyXmlChars(text);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static string? SafeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim().Replace('\\', '/');
        n = n[(n.LastIndexOf('/') + 1)..];
        n = new string(n.Where(c => !char.IsControl(c) && c is not (':' or '*' or '?' or '"' or '<' or '>' or '|')).ToArray()).Trim();
        return n.Length == 0 || n.Length > 200 || !n.Contains('.') ? null : n;
    }

    private static string DefaultFileName(string? id, int index, string mime)
    {
        var ext = mime.ToLowerInvariant() switch
        {
            "application/pdf" => ".pdf",
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/tiff" => ".tif",
            "text/csv" => ".csv",
            "text/plain" => ".txt",
            "application/xml" or "text/xml" => ".xml",
            "application/json" => ".json",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
            _ => ".bin"
        };
        return (SafeFileName(id + ext) ?? $"attachment-{index}{ext}");
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? V(XElement? parent, XName name)
    {
        var v = parent?.Element(name)?.Value;
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }
}
