using System.Text.Json;
using Compass.Api.Configuration;
using Compass.Api.Registration;
using Compass.Api.Security;
using Compass.Api.Services;
using Compass.Api.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Compass.Api.Controllers;

/// <summary>
/// Partner API (header X-Partner-Key): an application creates and manages its own customers, for example
/// a merchant and the merchant's buyers. Each customer gets its own API key, which the application uses to
/// send and receive invoices for that customer. A partner never sees or changes another partner's customers,
/// or customers the admin manages directly: those answer 404. The customer endpoints are in
/// <see cref="CustomerManagementController"/>.
/// </summary>
[ApiController]
[Authorize(Roles = Roles.Partner)]
[Route("api/v1/partner")]
[Produces("application/json")]
public sealed class PartnerController(
    ICompassStore store,
    DbnaRegistrationClient registration,
    AuditTrail audit,
    WebhookService webhooks,
    IOptions<CompassOptions> options) : CustomerManagementController(store, registration, audit, options)
{
    protected override string? PartnerScope => User.PartnerId();

    /// <summary>The calling partner.</summary>
    [HttpGet]
    public async Task<IActionResult> Me() =>
        await Store.GetPartnerAsync(User.PartnerId()) is { } p ? Ok(PartnerView.From(p)) : NotFound();

    /// <summary>
    /// Set the URL Compass POSTs the events of all your customers to (invoice.received, document.sent, ...).
    /// Each event's "customer" says which customer it is about. Returns the signing secret. An empty url turns
    /// the webhook off (events are then only available through each customer's API).
    /// </summary>
    [HttpPut("webhook")]
    public async Task<IActionResult> SetWebhook([FromBody] WebhookConfigRequest request)
    {
        if (await Store.GetPartnerAsync(User.PartnerId()) is not { } p) return NotFound();
        if (!string.IsNullOrWhiteSpace(request.Url) && !Uri.TryCreate(request.Url, UriKind.Absolute, out _))
            return BadRequest(new { error = "url must be an absolute URL." });
        var before = AuditTrail.Snapshot(p);
        p.WebhookUrl = string.IsNullOrWhiteSpace(request.Url) ? null : request.Url;
        if (request.RotateSecret || string.IsNullOrEmpty(p.WebhookSecret)) p.WebhookSecret = Ids.Secret("whsec");
        await Store.SavePartnerAsync(p);
        var changes = AuditTrail.Changes(before, AuditTrail.Snapshot(p)) ?? [];
        if (request.RotateSecret) changes["webhookSecret"] = "rotated"; // never the secret itself
        if (changes.Count > 0) await Audit.RecordAsync(AuditActions.PartnerUpdated, AuditTargets.Partner, p.Id, changes);
        return Ok(new { webhookUrl = p.WebhookUrl, webhookSecret = p.WebhookSecret });
    }

    /// <summary>Queue a webhook.test event to check your endpoint and signature verification.</summary>
    [HttpPost("webhook/test")]
    public async Task<IActionResult> TestWebhook()
    {
        if (await Store.GetPartnerAsync(User.PartnerId()) is not { } p) return NotFound();
        var delivery = await webhooks.EnqueuePartnerTestAsync(p);
        return delivery is null ? BadRequest(new { error = "No webhook URL configured." }) : Accepted(new { deliveryId = delivery.Id });
    }

    /// <summary>Recent deliveries to your webhook and their status.</summary>
    [HttpGet("webhook/deliveries")]
    public async Task<IActionResult> Deliveries([FromQuery] int limit = 50) =>
        Ok((await Store.ListPartnerWebhooksAsync(User.PartnerId(), Math.Clamp(limit, 1, 500))).Select(d => new
        {
            d.Id, d.EventType, d.CustomerId, status = d.Status.ToString(), d.Attempts, d.CreatedAt, d.DeliveredAt, d.NextAttemptAt,
            d.LastStatusCode, d.LastError, payload = JsonDocument.Parse(d.Payload).RootElement
        }));
}
