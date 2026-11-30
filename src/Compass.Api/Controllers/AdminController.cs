using Compass.Api.Configuration;
using Compass.Api.Registration;
using Compass.Api.Security;
using Compass.Api.Services;
using Compass.Api.Storage;
using Compass.Api.Transport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Compass.Api.Controllers;

/// <summary>
/// Access Point operator API: onboard partners and customers (Participants), issue their keys and register
/// customers in the DBNAlliance SML/SMP so they can receive documents. The customer endpoints are in
/// <see cref="CustomerManagementController"/>; the admin sees every customer.
/// </summary>
[ApiController]
[Authorize(Roles = Roles.Admin)]
[Route("api/v1/admin")]
[Produces("application/json")]
public sealed class AdminController(
    ICompassStore store,
    DbnaRegistrationClient registration,
    IAccessPointTransport transport,
    AuditTrail audit,
    IAuditLog auditLog,
    IOptions<CompassOptions> options) : CustomerManagementController(store, registration, audit, options)
{
    protected override string? PartnerScope => null;

    /// <summary>Configuration summary and onboarding checklist.</summary>
    [HttpGet("status")]
    public IActionResult Status()
    {
        var o = Options;
        var checklist = new List<string>();
        if (string.IsNullOrWhiteSpace(o.AccessPoint.ServiceProviderId)) checklist.Add("Set Compass:AccessPoint:ServiceProviderId (needed for Message Level Responses).");
        if (o.Transport.Mode == TransportMode.Loopback) checklist.Add("Transport is Loopback: nothing is sent to the network. Use Phase4Gateway for real traffic.");
        if (o.Transport.Mode == TransportMode.Phase4Gateway && string.IsNullOrWhiteSpace(o.Transport.Phase4Token)) checklist.Add("Set Compass:Transport:Phase4Token.");
        if (string.IsNullOrWhiteSpace(o.Security.GatewayToken)) checklist.Add("Set Compass:Security:GatewayToken so the AS4 gateway can deliver inbound documents.");
        if (o.Discovery.SmpTrustAnchorFiles.Count == 0) checklist.Add("Add the DBNAlliance CA certificates to Compass:Discovery:SmpTrustAnchorFiles.");
        if (!Registration.IsConfigured) checklist.Add("Configure Compass:Registration (client certificate + SmpUrl) to register customers in the SML/SMP.");
        var certificateError = Registration.CertificateError;
        if (certificateError is not null) checklist.Add($"Compass:Registration:ClientCertificatePath cannot be used: {certificateError}");
        if (string.IsNullOrWhiteSpace(o.AccessPoint.As4EndpointUrl)) checklist.Add("Set Compass:AccessPoint:As4EndpointUrl (public AS4 URL of the gateway).");

        return Ok(new
        {
            environment = o.Environment.ToString(),
            smlZone = o.SmlZone,
            transport = transport.Name,
            accessPoint = o.AccessPoint,
            registrationConfigured = Registration.IsConfigured && certificateError is null,
            registrationCertificateError = certificateError,
            smpTrustAnchors = o.Discovery.SmpTrustAnchorFiles.Count,
            checklist
        });
    }

    // ---------- Partners ----------

    /// <summary>All partners, oldest first.</summary>
    [HttpGet("partners")]
    public async Task<IEnumerable<PartnerView>> ListPartners() =>
        (await Store.ListPartnersAsync()).Select(PartnerView.From);

    /// <summary>
    /// Create a partner (an application that manages its own customers). Returns the partner key once;
    /// give it to the partner over a safe channel.
    /// </summary>
    [HttpPost("partners")]
    [ProducesResponseType<PartnerCredentials>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreatePartner([FromBody] CreatePartnerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) return BadRequest(new { error = "name is required." });
        var (key, hash, prefix) = ApiKeyAuthenticationHandler.NewPartnerKey(Options.Environment);
        var partner = new Partner { Name = request.Name.Trim(), ContactEmail = request.ContactEmail, ApiKeyHash = hash, ApiKeyPrefix = prefix };
        await Store.SavePartnerAsync(partner);
        await Audit.RecordAsync(AuditActions.PartnerCreated, AuditTargets.Partner, partner.Id,
            new { partner.Name, partner.ContactEmail, apiKeyPrefix = prefix });
        return CreatedAtAction(nameof(GetPartner), new { id = partner.Id }, new PartnerCredentials(PartnerView.From(partner), key));
    }

    /// <summary>One partner, with its webhook URL (never its key or webhook secret).</summary>
    [HttpGet("partners/{id}")]
    public async Task<IActionResult> GetPartner(string id) =>
        await Store.GetPartnerAsync(id) is { } p ? Ok(PartnerView.From(p)) : NotFound();

    /// <summary>Change the name or contact email, or disable / enable the partner (active).</summary>
    [HttpPatch("partners/{id}")]
    public async Task<IActionResult> UpdatePartner(string id, [FromBody] UpdatePartnerRequest request)
    {
        var p = await Store.GetPartnerAsync(id);
        if (p is null) return NotFound();
        if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name)) return BadRequest(new { error = "name cannot be empty." });
        var before = AuditTrail.Snapshot(p);
        if (request.Name is not null) p.Name = request.Name.Trim();
        if (request.ContactEmail is not null) p.ContactEmail = request.ContactEmail.Length == 0 ? null : request.ContactEmail;
        if (request.Active is not null) p.Active = request.Active.Value;
        await Store.SavePartnerAsync(p);
        if (AuditTrail.Changes(before, AuditTrail.Snapshot(p)) is { } changes)
        {
            var action = changes.ContainsKey("active")
                ? (p.Active ? AuditActions.PartnerEnabled : AuditActions.PartnerDisabled)
                : AuditActions.PartnerUpdated;
            await Audit.RecordAsync(action, AuditTargets.Partner, p.Id, changes);
        }
        return Ok(PartnerView.From(p));
    }

    /// <summary>Issue a new partner key (the old one stops working immediately).</summary>
    [HttpPost("partners/{id}/rotate-key")]
    public async Task<IActionResult> RotatePartnerKey(string id)
    {
        var p = await Store.GetPartnerAsync(id);
        if (p is null) return NotFound();
        var (key, hash, prefix) = ApiKeyAuthenticationHandler.NewPartnerKey(Options.Environment);
        var oldPrefix = p.ApiKeyPrefix;
        p.ApiKeyHash = hash;
        p.ApiKeyPrefix = prefix;
        await Store.SavePartnerAsync(p);
        await Audit.RecordAsync(AuditActions.PartnerKeyRotated, AuditTargets.Partner, p.Id,
            new { oldApiKeyPrefix = oldPrefix, newApiKeyPrefix = prefix });
        return Ok(new PartnerCredentials(PartnerView.From(p), key));
    }

    // ---------- Messages and audit ----------

    /// <summary>All outbound messages across customers.</summary>
    [HttpGet("outbound")]
    public async Task<IEnumerable<OutboundView>> Outbound([FromQuery] int limit = 100) =>
        (await Store.ListOutboundAsync(null, Math.Clamp(limit, 1, 1000))).Select(OutboundView.From);

    /// <summary>All inbound messages across customers.</summary>
    [HttpGet("inbound")]
    public async Task<IEnumerable<InboundView>> Inbound([FromQuery] int limit = 100) =>
        (await Store.ListInboundAsync(null, null, Math.Clamp(limit, 1, 1000))).Select(InboundView.From);

    /// <summary>
    /// The audit log, newest first. Filter by target (targetType=customer|partner, targetId=cus_… or ptn_…), action,
    /// actor (actorId=admin, a partner ID or a customer ID) and time (from inclusive, to exclusive). For the next
    /// page pass beforeId = the last id returned. Kept only when Compass:Storage:Provider is SqlServer.
    /// </summary>
    [HttpGet("audit")]
    public async Task<IActionResult> AuditLog([FromQuery] string? targetType, [FromQuery] string? targetId, [FromQuery] string? action,
        [FromQuery] string? actorId, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] long? beforeId,
        [FromQuery] int limit = 100)
    {
        if (!auditLog.IsEnabled)
            return Problem("The audit log is kept only when Compass:Storage:Provider is SqlServer.", statusCode: 409);
        var entries = await auditLog.ListAsync(
            new AuditQuery(targetType, targetId, action, actorId, from, to, beforeId, Math.Clamp(limit, 1, 1000)));
        return Ok(entries.Select(AuditView.From));
    }
}
