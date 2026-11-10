using System.Xml.Linq;
using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Compass.Api.Storage;
using Compass.Api.Ubl;
using Compass.Api.Xhe;
using Microsoft.Extensions.Options;

namespace Compass.Api.Services;

/// <summary>Request body of POST /api/v1/invoices.</summary>
public sealed class SendInvoiceRequest
{
    /// <summary>The receiver's DBNAlliance Participant ID, e.g. "DUNS::376061359".</summary>
    public string ReceiverId { get; set; } = "";

    public InvoiceDto Invoice { get; set; } = new();
}

public sealed class OutboundValidationException(string message, IDictionary<string, string[]>? errors = null) : Exception(message)
{
    public IDictionary<string, string[]> Errors { get; } = errors ?? new Dictionary<string, string[]>();
}

public sealed record PreparedInvoice(InvoiceDto Invoice, XDocument Ubl, ParticipantIdentifier Sender, ParticipantIdentifier Receiver);

/// <summary>Turns customer requests into queued outbound DBNAlliance messages (UBL inside an XHE envelope).</summary>
public sealed class OutboundService(ICompassStore store, IOptions<CompassOptions> options, ILogger<OutboundService> logger)
{
    /// <summary>Validates and converts the JSON invoice into a DBNAlliance Core Invoice (no sending).</summary>
    public PreparedInvoice PrepareInvoice(Customer customer, SendInvoiceRequest request)
    {
        var sender = ParticipantIdentifier.Parse(customer.ParticipantId);
        if (!ParticipantIdentifier.TryParse(request.ReceiverId, out var receiver, out var receiverError))
            throw new OutboundValidationException("Invalid receiver.", new Dictionary<string, string[]> { ["receiverId"] = [receiverError] });

        var invoice = request.Invoice;
        if (invoice.Seller.Identifier is not null &&
            (!ParticipantIdentifier.TryParse(invoice.Seller.Identifier, out var sellerId, out _) || !sellerId.Equals(sender)))
            throw new OutboundValidationException("Invalid seller.", new Dictionary<string, string[]>
            {
                ["invoice.seller.identifier"] = [$"You can only send as your own Participant ID ({sender}). Leave it empty."]
            });

        var errors = InvoiceCalculator.Validate(invoice);
        if (errors.Count > 0) throw new OutboundValidationException("The invoice is not valid.", errors);

        invoice.IssueDate ??= DateOnly.FromDateTime(DateTime.UtcNow);
        invoice.Seller.Identifier = sender.ToString();
        invoice.Buyer.Identifier ??= receiver.ToString();
        InvoiceCalculator.Compute(invoice);
        if (invoice.Totals!.PayableAmount < 0)
            throw new OutboundValidationException("The payable amount is negative; send a credit note instead.");

        var ubl = UblInvoiceWriter.Write(invoice, sender, receiver);
        return new PreparedInvoice(invoice, ubl, sender, receiver);
    }

    public async Task<(OutboundMessage Message, bool Duplicate)> SendInvoiceAsync(Customer customer, SendInvoiceRequest request,
        string? idempotencyKey)
    {
        if (await FindIdempotentAsync(customer, idempotencyKey) is { } existing) return (existing, true);
        var prepared = PrepareInvoice(customer, request);
        var message = await QueueAsync(customer.Id, "invoice", prepared.Sender, prepared.Receiver,
            DbnaConstants.DocTypeCoreInvoice, DbnaConstants.NoProcess, prepared.Ubl.Root!, prepared.Invoice.InvoiceNumber,
            idempotencyKey, inReplyTo: null, description: $"Invoice {prepared.Invoice.InvoiceNumber}");
        return (message, false);
    }

    /// <summary>Sends a ready-made UBL business document (e.g. a Core Credit Note) as-is.</summary>
    public async Task<(OutboundMessage Message, bool Duplicate)> SendDocumentAsync(Customer customer, string receiverId, byte[] xml,
        string? idempotencyKey)
    {
        if (await FindIdempotentAsync(customer, idempotencyKey) is { } existing) return (existing, true);
        var sender = ParticipantIdentifier.Parse(customer.ParticipantId);
        if (!ParticipantIdentifier.TryParse(receiverId, out var receiver, out var receiverError))
            throw new OutboundValidationException(receiverError);

        XElement root;
        try
        {
            root = XheSerializer.ParseXml(xml).Root ?? throw new OutboundValidationException("Empty XML document.");
        }
        catch (System.Xml.XmlException ex)
        {
            throw new OutboundValidationException($"The document is not well-formed XML: {ex.Message}");
        }

        if (root.Name.NamespaceName == Ns.Xhe)
            throw new OutboundValidationException("Send the business document itself; Compass creates the XHE envelope.");
        var info = UblInvoiceReader.Inspect(root);
        var knownSpelling = info.CustomizationId is null ? null
            : DbnaConstants.KnownDocumentTypes.FirstOrDefault(t => DbnaConstants.SpellingsOf(t).Contains(info.CustomizationId, StringComparer.OrdinalIgnoreCase));
        if (knownSpelling is null)
            throw new OutboundValidationException(
                $"cbc:CustomizationID '{info.CustomizationId}' is not a DBNAlliance document type. Known types: " +
                string.Join(", ", DbnaConstants.KnownDocumentTypes));
        if (info.DocumentId is null) throw new OutboundValidationException("cbc:ID is missing.");
        if (info.SupplierId is not null && !info.SupplierId.Equals(sender))
            throw new OutboundValidationException(
                $"The document's supplier/sender party is {info.SupplierId} but you can only send as {sender}.");

        // Keep the document's own spelling of a response type so the envelope matches it.
        var docType = knownSpelling.Equals(info.CustomizationId!.Trim(), StringComparison.OrdinalIgnoreCase)
            ? knownSpelling : info.CustomizationId.Trim();
        var message = await QueueAsync(customer.Id, "document", sender, receiver, docType, info.ProfileId ?? DbnaConstants.NoProcess,
            root, info.DocumentId, idempotencyKey, inReplyTo: null, description: $"{info.RootName} {info.DocumentId}");
        return (message, false);
    }

    /// <summary>Queues a response document generated by Compass (receipt acknowledgement or MLR).</summary>
    public Task<OutboundMessage> QueueResponseAsync(string customerId, string kind, ParticipantIdentifier from, ParticipantIdentifier to,
        string documentTypeId, XDocument document, string documentNumber, string inReplyTo) =>
        QueueAsync(customerId, kind, from, to, documentTypeId, DbnaConstants.NoProcess, document.Root!, documentNumber, null, inReplyTo,
            kind == "message-level-response" ? "Message Level Response" : "Receipt Acknowledgement");

    private async Task<OutboundMessage?> FindIdempotentAsync(Customer customer, string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : await store.FindOutboundByIdempotencyKeyAsync(customer.Id, key);

    private async Task<OutboundMessage> QueueAsync(string customerId, string kind, ParticipantIdentifier sender,
        ParticipantIdentifier receiver, string documentTypeId, string processId, XElement document, string documentNumber,
        string? idempotencyKey, string? inReplyTo, string description)
    {
        var message = new OutboundMessage
        {
            CustomerId = customerId,
            Kind = kind,
            SenderId = sender.ToString(),
            ReceiverId = receiver.ToString(),
            DocumentTypeId = documentTypeId,
            ProcessId = processId,
            DocumentNumber = documentNumber,
            IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey,
            InReplyTo = inReplyTo
        };
        // XHE Header/ID + FromParty must be unique (XHE profile section 6).
        message.XheHeaderId = message.Id;

        var xhe = XheSerializer.Create(message.XheHeaderId, DateTimeOffset.UtcNow, sender, receiver, document, documentTypeId,
            processId, description);
        await store.SaveDocumentAsync($"{message.Id}.ubl.xml", XheSerializer.ToUtf8Bytes(new XDocument(new XDeclaration("1.0", "UTF-8", null), document)));
        await store.SaveDocumentAsync($"{message.Id}.xhe.xml", XheSerializer.ToUtf8Bytes(xhe));
        await store.SaveOutboundAsync(message);
        logger.LogInformation("Queued {Kind} {Id} {Sender} → {Receiver} ({Number}) on {Env}", kind, message.Id, sender, receiver,
            documentNumber, options.Value.Environment);
        return message;
    }
}
