using Compass.Api.Security;
using Compass.Api.Services;
using Compass.Api.Storage;
using Compass.Api.Ubl;
using Compass.Api.Xhe;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Compass.Api.Controllers;

/// <summary>Send invoices and other documents over the DBNAlliance network (you are Corner 1).</summary>
[ApiController]
[Authorize(Roles = Roles.Customer)]
[Route("api/v1")]
[Produces("application/json")]
public sealed class InvoicesController(
    ICompassStore store,
    OutboundService outbound,
    OutboundDispatcher dispatcher) : ControllerBase
{
    /// <summary>
    /// Send an invoice. Compass validates it, converts it to a DBNAlliance Core Invoice (UBL 2.3), wraps it
    /// in an XHE envelope and delivers it to the receiver's Access Point. Returns 202 with the message to poll,
    /// and reports the outcome with document.sent / document.failed webhooks.
    /// </summary>
    /// <param name="request">Receiver Participant ID and the invoice.</param>
    /// <param name="idempotencyKey">Optional. Repeating a request with the same key returns the original message.</param>
    [HttpPost("invoices")]
    [RequestSizeLimit(MaxInvoiceRequestBytes)]
    [ProducesResponseType<OutboundView>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SendInvoice([FromBody] SendInvoiceRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        var customer = await CurrentCustomerAsync();
        try
        {
            var (message, duplicate) = await outbound.SendInvoiceAsync(customer, request, idempotencyKey);
            if (!duplicate) dispatcher.Nudge();
            return AcceptedAtAction(nameof(GetOutbound), new { id = message.Id }, OutboundView.From(message));
        }
        catch (OutboundValidationException ex)
        {
            return ValidationFailed(ex);
        }
    }

    /// <summary>
    /// Validate an invoice and return the computed totals and the UBL that would be sent, without sending.
    /// </summary>
    [HttpPost("invoices/preview")]
    [RequestSizeLimit(MaxInvoiceRequestBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> PreviewInvoice([FromBody] SendInvoiceRequest request, [FromQuery] string format = "json")
    {
        var customer = await CurrentCustomerAsync();
        try
        {
            var prepared = outbound.PrepareInvoice(customer, request);
            var xml = System.Text.Encoding.UTF8.GetString(XheSerializer.ToUtf8Bytes(prepared.Ubl));
            if (format.Equals("xml", StringComparison.OrdinalIgnoreCase)) return Content(xml, "application/xml");
            // Do not echo the files back; list what will be sent and where.
            foreach (var a in prepared.Invoice.Attachments ?? []) a.Content = null;
            var payload = 1;
            var attachments = prepared.Attachments.Select(a => new
            {
                a.Id, a.FileName, a.MimeType, size = a.Content.Length, a.IsInvoiceCopy,
                sentAs = prepared.Mode == AttachmentMode.Envelope
                    ? $"XHE envelope payload {++payload}" + (a.IsInvoiceCopy ? " (not referenced in the invoice)" : " (referenced in the invoice)")
                    : "embedded in the invoice (AdditionalDocumentReference)"
            }).ToList();
            return Ok(new
            {
                senderId = prepared.Sender.ToString(), receiverId = prepared.Receiver.ToString(),
                documentTypeId = prepared.DocumentTypeId, attachmentMode = prepared.Mode, attachments,
                invoice = prepared.Invoice, ubl = xml
            });
        }
        catch (OutboundValidationException ex)
        {
            return ValidationFailed(ex);
        }
    }

    /// <summary>
    /// Send a ready-made UBL document (e.g. a DBNAlliance Core Credit Note) unchanged. Body: the UBL XML.
    /// Its cbc:CustomizationID must be a DBNAlliance document type.
    /// </summary>
    [HttpPost("documents")]
    [Consumes("application/xml", "text/xml")]
    [ProducesResponseType<OutboundView>(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> SendDocument([FromQuery] string receiverId,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        var customer = await CurrentCustomerAsync();
        using var ms = new MemoryStream();
        await Request.Body.CopyToAsync(ms);
        try
        {
            var (message, duplicate) = await outbound.SendDocumentAsync(customer, receiverId, ms.ToArray(), idempotencyKey);
            if (!duplicate) dispatcher.Nudge();
            return AcceptedAtAction(nameof(GetOutbound), new { id = message.Id }, OutboundView.From(message));
        }
        catch (OutboundValidationException ex)
        {
            return ValidationFailed(ex);
        }
    }

    /// <summary>List documents you sent (newest first).</summary>
    [HttpGet("outbound")]
    public async Task<IEnumerable<OutboundView>> ListOutbound([FromQuery] int limit = 50) =>
        (await store.ListOutboundAsync(User.CustomerId(), Math.Clamp(limit, 1, 500))).Select(OutboundView.From);

    /// <summary>Status of a sent document: Queued, Sending, Retrying, Sent or Failed.</summary>
    [HttpGet("outbound/{id}")]
    [ProducesResponseType<OutboundView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOutbound(string id) =>
        await OwnedOutboundAsync(id) is { } m ? Ok(OutboundView.From(m)) : NotFound();

    /// <summary>The UBL business document that was sent.</summary>
    [HttpGet("outbound/{id}/ubl")]
    public Task<IActionResult> GetOutboundUbl(string id) => OutboundDocument(id, "ubl");

    /// <summary>The XHE envelope that was sent.</summary>
    [HttpGet("outbound/{id}/xhe")]
    public Task<IActionResult> GetOutboundXhe(string id) => OutboundDocument(id, "xhe");

    /// <summary>Attachments of a sent invoice (embedded in the UBL and extra XHE payloads), without their content.</summary>
    [HttpGet("outbound/{id}/attachments")]
    public async Task<IActionResult> ListOutboundAttachments(string id)
    {
        if (await OwnedOutboundAsync(id) is null) return NotFound();
        var found = await AttachmentFiles.FindAsync(store, id);
        return found is null ? NotFound() : Ok(found.Select(a => Attachments.ToDto(a, $"/api/v1/outbound/{id}/attachments")));
    }

    /// <summary>Download one attachment of a sent invoice (index from the list, starting at 1).</summary>
    [HttpGet("outbound/{id}/attachments/{index:int}")]
    public async Task<IActionResult> GetOutboundAttachment(string id, int index)
    {
        if (await OwnedOutboundAsync(id) is null) return NotFound();
        return AttachmentFiles.Download(await AttachmentFiles.FindAsync(store, id), index, this);
    }

    /// <summary>Retry a failed message now.</summary>
    [HttpPost("outbound/{id}/retry")]
    public async Task<IActionResult> Retry(string id)
    {
        var m = await OwnedOutboundAsync(id);
        if (m is null) return NotFound();
        if (m.Status != OutboundStatus.Failed) return Conflict(new { error = $"Only failed messages can be retried (status is {m.Status})." });
        m.Status = OutboundStatus.Retrying;
        m.NextAttemptAt = DateTimeOffset.UtcNow;
        m.Attempts = 0;
        m.CreatedAt = DateTimeOffset.UtcNow; // restarts the 12 hour retry window
        await store.SaveOutboundAsync(m);
        dispatcher.Nudge();
        return Accepted(OutboundView.From(m));
    }

    private async Task<IActionResult> OutboundDocument(string id, string type)
    {
        if (await OwnedOutboundAsync(id) is null) return NotFound();
        var bytes = await store.ReadDocumentAsync($"{id}.{type}.xml");
        return bytes is null ? NotFound() : File(bytes, "application/xml", $"{id}.{type}.xml");
    }

    /// <summary>
    /// 25 MB of attachments are about 34 MB as base64, plus the invoice JSON. Above Kestrel's default of 30 MB.
    /// </summary>
    private const long MaxInvoiceRequestBytes = 40_000_000;

    private async Task<OutboundMessage?> OwnedOutboundAsync(string id) =>
        await store.GetOutboundAsync(id) is { } m && m.CustomerId == User.CustomerId() ? m : null;

    private async Task<Customer> CurrentCustomerAsync() =>
        await store.GetCustomerAsync(User.CustomerId()) ?? throw new UnauthorizedAccessException();

    private IActionResult ValidationFailed(OutboundValidationException ex)
    {
        var problem = new ValidationProblemDetails(ex.Errors) { Title = ex.Message, Status = StatusCodes.Status400BadRequest };
        return BadRequest(problem);
    }
}
