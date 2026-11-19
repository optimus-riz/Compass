using System.Xml.Linq;
using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Compass.Api.Storage;
using Compass.Api.Ubl;
using Compass.Api.Xhe;
using Microsoft.Extensions.Options;

namespace Compass.Api.Services;

/// <summary>Transport metadata supplied by the AS4 gateway together with the XHE envelope.</summary>
public sealed record InboundMetadata(string? As4MessageId, string? SendingAccessPoint, string Channel);

public sealed record InboundResult(bool Accepted, bool Duplicate, string? InboundId, IReadOnlyList<MlrError> Errors, string? MlrOutboundId);

/// <summary>
/// Corner 3 → Corner 4: validates a received XHE envelope, matches the recipient to a Compass customer,
/// stores it, converts invoices to JSON and notifies the customer by webhook. Problems that prevent
/// delivery are reported back to the sending Access Point with a Message Level Response.
/// </summary>
public sealed class InboundProcessor(
    ICompassStore store,
    WebhookService webhooks,
    OutboundService outbound,
    IOptions<CompassOptions> options,
    ILogger<InboundProcessor> logger)
{
    public async Task<InboundResult> ProcessAsync(byte[] xheBytes, InboundMetadata meta)
    {
        XDocument doc;
        try
        {
            doc = XheSerializer.ParseXml(xheBytes);
        }
        catch (System.Xml.XmlException ex)
        {
            return await RejectAsync(null, meta, [new MlrError(MlrReason.SyntaxViolation, $"The envelope is not well-formed XML: {ex.Message}")]);
        }

        XheEnvelope envelope;
        try
        {
            envelope = XheSerializer.Parse(doc);
        }
        catch (XheException ex)
        {
            return await RejectAsync(null, meta, [new MlrError(MlrReason.SyntaxViolation, $"Invalid XHE envelope: {ex.Message}")]);
        }

        // Duplicate detection (AS4 profile 4.2.4 / XHE Header ID + FromParty uniqueness).
        if (await store.FindInboundAsync(envelope.From.ToString(), envelope.HeaderId) is { } dup)
        {
            logger.LogInformation("Duplicate envelope {HeaderId} from {From} ignored (inbound {Id})", envelope.HeaderId, envelope.From, dup.Id);
            return new InboundResult(true, true, dup.Id, [], null);
        }

        var payload = envelope.Principal;
        var isResponseToAccessPoint = DbnaConstants.IsMessageLevelResponse(payload.DocumentTypeId);

        Customer? customer = null;
        foreach (var to in envelope.To)
            if ((customer = await store.FindCustomerByParticipantAsync(to.ToString())) is { Active: true }) break;

        if (customer is null && !isResponseToAccessPoint)
            return await RejectAsync(envelope, meta, [new MlrError(MlrReason.NetworkViolation,
                $"The recipient {string.Join(", ", envelope.To)} is not served by this Access Point.")]);

        var inbound = new InboundMessage
        {
            CustomerId = customer?.Id,
            SenderId = envelope.From.ToString(),
            ReceiverId = envelope.To[0].ToString(),
            DocumentTypeId = payload.DocumentTypeId,
            ProcessId = payload.ProcessId,
            XheHeaderId = envelope.HeaderId,
            As4MessageId = meta.As4MessageId,
            SendingAccessPoint = meta.SendingAccessPoint
        };
        await store.SaveDocumentAsync($"{inbound.Id}.xhe.xml", xheBytes);

        if (payload.Encrypted || payload.XmlContent is null)
        {
            if (customer is null)
                return await RejectAsync(envelope, meta, [new MlrError(MlrReason.NetworkViolation,
                    "Encrypted or non-XML payloads are only accepted for customers of this Access Point.")]);
            // End-to-end encrypted payloads (XHE profile 7) can only be opened by Corner 4.
            inbound.Kind = payload.Encrypted ? "encrypted-document" : "document";
            await store.SaveInboundAsync(inbound);
            await NotifyReceivedAsync(customer!, inbound, null, null);
            return new InboundResult(true, false, inbound.Id, [], null);
        }

        var root = payload.XmlContent;
        var info = UblInvoiceReader.Inspect(root);
        inbound.DocumentNumber = info.DocumentId;
        inbound.DocumentIssueDate = info.IssueDate;
        inbound.DocumentTypeId ??= info.CustomizationId;
        await store.SaveDocumentAsync($"{inbound.Id}.ubl.xml", XheSerializer.ToUtf8Bytes(new XDocument(new XDeclaration("1.0", "UTF-8", null), root)));

        var docType = inbound.DocumentTypeId ?? "";
        if (DbnaConstants.IsReceiptAcknowledgement(docType) || isResponseToAccessPoint)
            return await HandleResponseAsync(inbound, root, isResponseToAccessPoint);

        InvoiceDto? invoice = null;
        if (info.IsInvoice)
        {
            inbound.Kind = "invoice";
            var errors = ValidateInvoice(root, envelope);
            if (errors.Count > 0)
            {
                inbound.Status = InboundStatus.Rejected;
                inbound.Error = string.Join(" ", errors.Select(e => e.Description));
                await store.SaveInboundAsync(inbound);
                return await RejectAsync(envelope, meta, errors, inbound);
            }
            invoice = UblInvoiceReader.ReadInvoice(root);
            // Extended Invoice: embedded files and extra XHE payloads. Listed without content (download links).
            var attachments = Attachments.Find(root, envelope);
            if (attachments.Count > 0)
            {
                invoice.Attachments = attachments.Select(a => Attachments.ToDto(a, $"/api/v1/inbox/{inbound.Id}/attachments")).ToList();
                logger.LogInformation("Invoice {Number} from {Sender} has {Count} attachment(s): {Files}", info.DocumentId,
                    inbound.SenderId, attachments.Count, string.Join(", ", attachments.Select(a => $"{a.FileName} ({a.Source})")));
            }
        }
        else if (info.RootName == "CreditNote")
        {
            inbound.Kind = "credit-note";
        }

        await store.SaveInboundAsync(inbound);
        await NotifyReceivedAsync(customer!, inbound, invoice, root);
        logger.LogInformation("Received {Kind} {Number} from {Sender} for {Customer} ({Id})", inbound.Kind, inbound.DocumentNumber,
            inbound.SenderId, customer!.Id, inbound.Id);

        if ((customer.AutoReceiptAcknowledgement ?? options.Value.Inbound.AutoReceiptAcknowledgement) &&
            inbound.Kind is "invoice" or "credit-note")
            await SendReceiptAcknowledgementAsync(customer, inbound);

        return new InboundResult(true, false, inbound.Id, [], null);
    }

    /// <summary>Corner 4 → Corner 1 "RECEIVED" business response.</summary>
    public async Task<OutboundMessage> SendReceiptAcknowledgementAsync(Customer customer, InboundMessage inbound, string? note = null)
    {
        var me = ParticipantIdentifier.Parse(customer.ParticipantId);
        var sender = ParticipantIdentifier.Parse(inbound.SenderId);
        var id = Ids.New("ra");
        var doc = ResponseDocuments.ReceiptAcknowledgement(id, me, sender, inbound.DocumentNumber ?? inbound.XheHeaderId,
            inbound.DocumentIssueDate, note, DateTimeOffset.UtcNow);
        return await outbound.QueueResponseAsync(customer.Id, "receipt-acknowledgement", me, sender,
            DbnaConstants.DocTypeReceiptAcknowledgement, doc, id, inbound.Id);
    }

    private static List<MlrError> ValidateInvoice(XElement root, XheEnvelope envelope)
    {
        var errors = new List<MlrError>();
        var info = UblInvoiceReader.Inspect(root);
        XNamespace cbc = Ns.Cbc;
        if (root.Element(cbc + "UBLVersionID")?.Value.Trim() != DbnaConstants.UblVersion)
            errors.Add(new MlrError(MlrReason.BusinessViolation, "cbc:UBLVersionID must be '2.3'."));
        if (!string.Equals(info.CustomizationId, DbnaConstants.DocTypeCoreInvoice, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(info.CustomizationId, DbnaConstants.DocTypeExtendedInvoiceEmbedded, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(info.CustomizationId, DbnaConstants.DocTypeExtendedInvoiceEnvelope, StringComparison.OrdinalIgnoreCase))
            errors.Add(new MlrError(MlrReason.BusinessViolation, $"Unsupported invoice CustomizationID '{info.CustomizationId}'."));
        if (info.DocumentId is null) errors.Add(new MlrError(MlrReason.BusinessViolation, "cbc:ID is missing."));
        if (info.IssueDate is null) errors.Add(new MlrError(MlrReason.BusinessViolation, "cbc:IssueDate is missing or invalid."));
        var currency = root.Element(cbc + "DocumentCurrencyCode")?.Value.Trim();
        if (!CodeLists.IsCurrency(currency))
            errors.Add(new MlrError(MlrReason.BusinessViolation, $"cbc:DocumentCurrencyCode '{currency}' is not an ISO 4217 code."));
        if (envelope.Principal.DocumentTypeId is { } xheType &&
            !string.Equals(xheType, info.CustomizationId, StringComparison.OrdinalIgnoreCase))
            errors.Add(new MlrError(MlrReason.BusinessViolation, "XHE Payload/CustomizationID does not match the invoice's cbc:CustomizationID."));
        return errors;
    }

    private const int MaxWebhookUblBytes = 1_000_000;

    private async Task NotifyReceivedAsync(Customer customer, InboundMessage inbound, InvoiceDto? invoice, XElement? ubl)
    {
        // Embedded attachments can make the UBL many MB; webhooks stay small and link to it instead.
        var ublBytes = options.Value.Webhooks.IncludeUblInPayload && ubl is not null ? XheSerializer.ToUtf8Bytes(new XDocument(ubl)) : null;
        var includeUbl = ublBytes is not null && ublBytes.Length <= MaxWebhookUblBytes;
        var data = new
        {
            inboundId = inbound.Id,
            kind = inbound.Kind,
            senderId = inbound.SenderId,
            receiverId = inbound.ReceiverId,
            documentTypeId = inbound.DocumentTypeId,
            documentNumber = inbound.DocumentNumber,
            xheHeaderId = inbound.XheHeaderId,
            as4MessageId = inbound.As4MessageId,
            receivedAt = inbound.ReceivedAt,
            invoice,
            ublBase64 = includeUbl ? Convert.ToBase64String(ublBytes!) : null,
            links = new
            {
                self = $"/api/v1/inbox/{inbound.Id}",
                ubl = ubl is null ? null : $"/api/v1/inbox/{inbound.Id}/ubl",
                xhe = $"/api/v1/inbox/{inbound.Id}/xhe",
                attachments = invoice?.Attachments is { Count: > 0 } ? $"/api/v1/inbox/{inbound.Id}/attachments" : null,
                acknowledge = $"/api/v1/inbox/{inbound.Id}/ack"
            }
        };
        await webhooks.EnqueueAsync(customer, inbound.Kind == "invoice" ? WebhookEvents.InvoiceReceived : WebhookEvents.DocumentReceived,
            data, inbound.Id);
    }

    /// <summary>Receipt Acknowledgements (to our customer) and MLRs (to our Access Point) about documents we sent.</summary>
    private async Task<InboundResult> HandleResponseAsync(InboundMessage inbound, XElement root, bool isMlr)
    {
        XNamespace cac = Ns.Cac, cbc = Ns.Cbc;
        inbound.Kind = isMlr ? "message-level-response" : "receipt-acknowledgement";
        var responses = root.Elements(cac + "DocumentResponse").ToList();
        var refs = responses.SelectMany(r => r.Elements(cac + "DocumentReference"))
            .Select(r => (Id: r.Element(cbc + "ID")?.Value.Trim(), Type: r.Element(cbc + "DocumentTypeCode")?.Value.Trim()))
            .Where(r => r.Id is not null).ToList();

        // Find the outbound message this responds to: by XHE header ID (= our message id), AS4 id or document number.
        OutboundMessage? original = null;
        foreach (var r in refs)
        {
            original = await store.GetOutboundAsync(r.Id!);
            if (original is not null) break;
        }
        if (original is null)
        {
            var candidates = await store.ListOutboundAsync(inbound.CustomerId, 500);
            original = candidates.FirstOrDefault(o => refs.Any(r => r.Id == o.As4MessageId || (r.Id == o.DocumentNumber &&
                string.Equals(o.ReceiverId, inbound.SenderId, StringComparison.OrdinalIgnoreCase))))
                ?? candidates.FirstOrDefault(o => refs.Any(r => r.Id == o.As4MessageId));
        }

        inbound.RelatedOutboundId = original?.Id;
        inbound.CustomerId ??= original?.CustomerId;
        inbound.Status = InboundStatus.Delivered;
        await store.SaveInboundAsync(inbound);

        var customer = inbound.CustomerId is null ? null : await store.GetCustomerAsync(inbound.CustomerId);
        if (customer is not null && original is not null)
        {
            var reasons = responses.Select(r => r.Element(cac + "Response")).Where(r => r is not null).Select(r => new
            {
                responseCode = r!.Element(cbc + "ResponseCode")?.Value.Trim(),
                description = r.Element(cbc + "Description")?.Value.Trim(),
                statusReasonCode = r.Element(cac + "Status")?.Element(cbc + "StatusReasonCode")?.Value.Trim()
            }).ToList();
            await webhooks.EnqueueAsync(customer, isMlr ? WebhookEvents.DocumentRejected : WebhookEvents.DocumentAcknowledged, new
            {
                outboundId = original.Id,
                documentNumber = original.DocumentNumber,
                receiverId = original.ReceiverId,
                responseInboundId = inbound.Id,
                responses = reasons
            }, original.Id);
        }
        logger.LogInformation("Received {Kind} {Id} referring to {Original}", inbound.Kind, inbound.Id, original?.Id ?? "(unknown)");
        return new InboundResult(true, false, inbound.Id, [], null);
    }

    /// <summary>Records the problem and, when possible, queues an MLR to the sending Access Point.</summary>
    private async Task<InboundResult> RejectAsync(XheEnvelope? envelope, InboundMetadata meta, IReadOnlyList<MlrError> errors,
        InboundMessage? inbound = null)
    {
        logger.LogWarning("Rejecting inbound message (AS4 {As4}, envelope {Envelope}): {Errors}", meta.As4MessageId,
            envelope?.HeaderId, string.Join(" | ", errors.Select(e => $"{e.ReasonCode} {e.Description}")));

        var ap = options.Value.AccessPoint.ServiceProviderId;
        if (meta.As4MessageId is null || meta.SendingAccessPoint is null || ap is null ||
            !ParticipantIdentifier.TryParse(ap, out var me, out _) ||
            !ParticipantIdentifier.TryParse(meta.SendingAccessPoint, out var c2, out _))
        {
            logger.LogWarning("Cannot send a Message Level Response: AS4 message id, sending Access Point id " +
                              "(gateway headers) or Compass:AccessPoint:ServiceProviderId is missing.");
            return new InboundResult(false, false, inbound?.Id, errors, null);
        }

        var references = new List<MlrReference> { new("AS4", meta.As4MessageId, null) };
        if (envelope is not null)
            references.Add(new MlrReference("XHE", envelope.HeaderId, envelope.From, envelope.CreatedAt));
        if (inbound?.DocumentNumber is not null && envelope is not null)
            references.Add(new MlrReference("BUS", inbound.DocumentNumber, envelope.From));

        var id = Ids.New("mlr");
        var mlr = ResponseDocuments.MessageLevelResponse(id, me, c2, errors, references, DateTimeOffset.UtcNow);
        var queued = await outbound.QueueResponseAsync("", "message-level-response", me, c2, DbnaConstants.DocTypeMessageLevelResponse,
            mlr, id, inbound?.Id ?? meta.As4MessageId);
        return new InboundResult(false, false, inbound?.Id, errors, queued.Id);
    }
}
