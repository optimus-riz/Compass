using System.Text.Json;
using Compass.Api.Security;
using Compass.Api.Services;
using Compass.Api.Storage;
using Compass.Api.Ubl;
using Compass.Api.Xhe;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Compass.Api.Controllers;

/// <summary>
/// Documents received for you from the DBNAlliance network (you are Corner 4). Every document is also
/// pushed to your webhook; the inbox is the pull alternative and the place to fetch originals.
/// </summary>
[ApiController]
[Authorize(Roles = Roles.Customer)]
[Route("api/v1/inbox")]
[Produces("application/json")]
public sealed class InboxController(ICompassStore store, InboundProcessor inbound, OutboundDispatcher dispatcher) : ControllerBase
{
    /// <summary>List received documents. Filter by status: Received, Delivered, Acknowledged, Rejected.</summary>
    [HttpGet]
    public async Task<IEnumerable<InboundView>> List([FromQuery] InboundStatus? status, [FromQuery] int limit = 50) =>
        (await store.ListInboundAsync(User.CustomerId(), status, Math.Clamp(limit, 1, 500))).Select(InboundView.From);

    /// <summary>One received document: sender, document number, status and dates.</summary>
    [HttpGet("{id}")]
    [ProducesResponseType<InboundView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id) =>
        await OwnedAsync(id) is { } m ? Ok(InboundView.From(m)) : NotFound();

    /// <summary>A received invoice in Compass JSON form.</summary>
    [HttpGet("{id}/invoice")]
    [ProducesResponseType<InvoiceDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetInvoice(string id)
    {
        var m = await OwnedAsync(id);
        if (m is null) return NotFound();
        if (m.Kind != "invoice") return Conflict(new { error = $"Document {id} is a {m.Kind}, not an invoice." });
        var bytes = await store.ReadDocumentAsync($"{id}.ubl.xml");
        if (bytes is null) return NotFound();
        var invoice = UblInvoiceReader.ReadInvoice(XheSerializer.ParseXml(bytes).Root!);
        var found = await AttachmentFiles.FindAsync(store, id);
        if (found is { Count: > 0 })
            invoice.Attachments = found.Select(a => Attachments.ToDto(a, $"/api/v1/inbox/{id}/attachments")).ToList();
        return Ok(invoice);
    }

    /// <summary>
    /// Files received with a document: embedded in the invoice (Extended Invoice, embedded attachments) and extra
    /// payloads of the XHE envelope (envelope attachments, e.g. a PDF copy of the invoice). Without their content;
    /// download each with its downloadUrl.
    /// </summary>
    [HttpGet("{id}/attachments")]
    [ProducesResponseType<IEnumerable<AttachmentDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListAttachments(string id)
    {
        if (await OwnedAsync(id) is null) return NotFound();
        var found = await AttachmentFiles.FindAsync(store, id);
        return found is null ? NotFound() : Ok(found.Select(a => Attachments.ToDto(a, $"/api/v1/inbox/{id}/attachments")));
    }

    /// <summary>Download one received attachment (index from the list, starting at 1).</summary>
    [HttpGet("{id}/attachments/{index:int}")]
    public async Task<IActionResult> GetAttachment(string id, int index)
    {
        if (await OwnedAsync(id) is null) return NotFound();
        return AttachmentFiles.Download(await AttachmentFiles.FindAsync(store, id), index, this);
    }

    /// <summary>The original UBL business document.</summary>
    [HttpGet("{id}/ubl")]
    public Task<IActionResult> GetUbl(string id) => Document(id, "ubl");

    /// <summary>The XHE envelope as received.</summary>
    [HttpGet("{id}/xhe")]
    public Task<IActionResult> GetXhe(string id) => Document(id, "xhe");

    /// <summary>
    /// Mark a document as processed by your system and (by default) send a DBNAlliance Receipt
    /// Acknowledgement ("RECEIVED") back to the sender.
    /// </summary>
    [HttpPost("{id}/ack")]
    public async Task<IActionResult> Acknowledge(string id, [FromBody] AcknowledgeRequest? request)
    {
        request ??= new AcknowledgeRequest();
        var m = await OwnedAsync(id);
        if (m is null) return NotFound();
        if (m.Status == InboundStatus.Acknowledged) return Ok(InboundView.From(m));

        string? receiptId = null;
        if (request.SendReceiptAcknowledgement && m.Kind is "invoice" or "credit-note" or "document")
        {
            var customer = await store.GetCustomerAsync(User.CustomerId());
            var queued = await inbound.SendReceiptAcknowledgementAsync(customer!, m, request.Note);
            receiptId = queued.Id;
            dispatcher.Nudge();
        }
        m.Status = InboundStatus.Acknowledged;
        m.AcknowledgedAt = DateTimeOffset.UtcNow;
        await store.SaveInboundAsync(m);
        return Ok(new { inbound = InboundView.From(m), receiptAcknowledgementOutboundId = receiptId });
    }

    private async Task<IActionResult> Document(string id, string type)
    {
        if (await OwnedAsync(id) is null) return NotFound();
        var bytes = await store.ReadDocumentAsync($"{id}.{type}.xml");
        return bytes is null ? NotFound() : File(bytes, "application/xml", $"{id}.{type}.xml");
    }

    private async Task<InboundMessage?> OwnedAsync(string id) =>
        await store.GetInboundAsync(id) is { } m && m.CustomerId == User.CustomerId() ? m : null;
}

/// <summary>Your customer profile and webhook settings.</summary>
[ApiController]
[Authorize(Roles = Roles.Customer)]
[Route("api/v1/me")]
[Produces("application/json")]
public sealed class MeController(ICompassStore store, WebhookService webhooks, AuditTrail audit) : ControllerBase
{
    /// <summary>Your customer profile: name, Participant ID, webhook URL and network registration.</summary>
    [HttpGet]
    public async Task<IActionResult> Get() =>
        await store.GetCustomerAsync(User.CustomerId()) is { } c ? Ok(CustomerView.From(c)) : NotFound();

    /// <summary>Set the URL Compass POSTs events to. Returns the signing secret.</summary>
    [HttpPut("webhook")]
    public async Task<IActionResult> SetWebhook([FromBody] WebhookConfigRequest request)
    {
        var c = (await store.GetCustomerAsync(User.CustomerId()))!;
        if (c.PartnerId is not null) return Conflict(new { error = CustomerManagementController.PartnerWebhookOnly });
        if (!string.IsNullOrWhiteSpace(request.Url) && !Uri.TryCreate(request.Url, UriKind.Absolute, out _))
            return BadRequest(new { error = "url must be an absolute URL." });
        var before = AuditTrail.Snapshot(c);
        c.WebhookUrl = string.IsNullOrWhiteSpace(request.Url) ? null : request.Url;
        if (request.RotateSecret) c.WebhookSecret = Ids.Secret("whsec");
        await store.SaveCustomerAsync(c);
        var changes = AuditTrail.Changes(before, AuditTrail.Snapshot(c)) ?? [];
        if (request.RotateSecret) changes["webhookSecret"] = "rotated"; // never the secret itself
        if (changes.Count > 0) await audit.RecordAsync(AuditActions.CustomerUpdated, AuditTargets.Customer, c.Id, changes);
        return Ok(new { webhookUrl = c.WebhookUrl, webhookSecret = c.WebhookSecret });
    }

    /// <summary>Queue a webhook.test event to check your endpoint and signature verification.</summary>
    [HttpPost("webhook/test")]
    public async Task<IActionResult> TestWebhook()
    {
        var c = (await store.GetCustomerAsync(User.CustomerId()))!;
        if (c.PartnerId is not null) return Conflict(new { error = CustomerManagementController.PartnerWebhookOnly });
        var delivery = await webhooks.EnqueueAsync(c, WebhookEvents.Test, new { message = "Hello from Compass" }, null);
        return delivery is null ? BadRequest(new { error = "No webhook URL configured." }) : Accepted(new { deliveryId = delivery.Id });
    }

    /// <summary>Recent webhook deliveries and their status.</summary>
    [HttpGet("webhook/deliveries")]
    public async Task<IActionResult> Deliveries([FromQuery] int limit = 50) =>
        Ok((await store.ListWebhooksAsync(User.CustomerId(), Math.Clamp(limit, 1, 500))).Select(d => new
        {
            d.Id, d.EventType, status = d.Status.ToString(), d.Attempts, d.CreatedAt, d.DeliveredAt, d.NextAttemptAt, d.LastStatusCode,
            d.LastError, payload = JsonDocument.Parse(d.Payload).RootElement
        }));
}
