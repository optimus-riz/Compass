using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Compass.Api.Registration;
using Compass.Api.Security;
using Compass.Api.Storage;
using Compass.Api.Transport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Compass.Api.Controllers;

/// <summary>
/// Access Point operator API: onboard customers (Participants), issue their API keys and register them in
/// the DBNAlliance SML/SMP so they can receive documents.
/// </summary>
[ApiController]
[Authorize(Roles = Roles.Admin)]
[Route("api/v1/admin")]
[Produces("application/json")]
public sealed class AdminController(
    ICompassStore store,
    DbnaRegistrationClient registration,
    IAccessPointTransport transport,
    IOptions<CompassOptions> options) : ControllerBase
{
    /// <summary>Configuration summary and onboarding checklist.</summary>
    [HttpGet("status")]
    public IActionResult Status()
    {
        var o = options.Value;
        var checklist = new List<string>();
        if (string.IsNullOrWhiteSpace(o.AccessPoint.ServiceProviderId)) checklist.Add("Set Compass:AccessPoint:ServiceProviderId (needed for Message Level Responses).");
        if (o.Transport.Mode == TransportMode.Loopback) checklist.Add("Transport is Loopback: nothing is sent to the network. Use Phase4Gateway for real traffic.");
        if (o.Transport.Mode == TransportMode.Phase4Gateway && string.IsNullOrWhiteSpace(o.Transport.Phase4Token)) checklist.Add("Set Compass:Transport:Phase4Token.");
        if (string.IsNullOrWhiteSpace(o.Security.GatewayToken)) checklist.Add("Set Compass:Security:GatewayToken so the AS4 gateway can deliver inbound documents.");
        if (o.Discovery.SmpTrustAnchorFiles.Count == 0) checklist.Add("Add the DBNAlliance CA certificates to Compass:Discovery:SmpTrustAnchorFiles.");
        if (!registration.IsConfigured) checklist.Add("Configure Compass:Registration (client certificate + SmpUrl) to register customers in the SML/SMP.");
        var certificateError = registration.CertificateError;
        if (certificateError is not null) checklist.Add($"Compass:Registration:ClientCertificatePath cannot be used: {certificateError}");
        if (string.IsNullOrWhiteSpace(o.AccessPoint.As4EndpointUrl)) checklist.Add("Set Compass:AccessPoint:As4EndpointUrl (public AS4 URL of the gateway).");

        return Ok(new
        {
            environment = o.Environment.ToString(),
            smlZone = o.SmlZone,
            transport = transport.Name,
            accessPoint = o.AccessPoint,
            registrationConfigured = registration.IsConfigured && certificateError is null,
            registrationCertificateError = certificateError,
            smpTrustAnchors = o.Discovery.SmpTrustAnchorFiles.Count,
            checklist
        });
    }

    [HttpGet("customers")]
    public async Task<IEnumerable<CustomerView>> ListCustomers() =>
        (await store.ListCustomersAsync()).Select(CustomerView.From);

    /// <summary>
    /// Onboard a customer. Returns its API key and webhook secret once; store them safely.
    /// </summary>
    [HttpPost("customers")]
    [ProducesResponseType<CustomerCredentials>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateCustomer([FromBody] CreateCustomerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) return BadRequest(new { error = "name is required." });
        if (!ParticipantIdentifier.TryParse(request.ParticipantId, out var pid, out var error)) return BadRequest(new { error });
        if (await store.FindCustomerByParticipantAsync(pid.ToString()) is not null)
            return Conflict(new { error = $"A customer with Participant ID {pid} already exists." });
        if (request.WebhookUrl is not null && !Uri.TryCreate(request.WebhookUrl, UriKind.Absolute, out _))
            return BadRequest(new { error = "webhookUrl must be an absolute URL." });

        var (key, hash, prefix) = ApiKeyAuthenticationHandler.NewApiKey(options.Value.Environment);
        var customer = new Customer
        {
            Name = request.Name.Trim(),
            ParticipantId = pid.ToString(),
            ContactEmail = request.ContactEmail,
            WebhookUrl = request.WebhookUrl,
            AutoReceiptAcknowledgement = request.AutoReceiptAcknowledgement,
            ApiKeyHash = hash,
            ApiKeyPrefix = prefix
        };
        await store.SaveCustomerAsync(customer);
        if (request.RegisterOnNetwork) await RegisterAsync(customer);

        return CreatedAtAction(nameof(GetCustomer), new { id = customer.Id },
            new CustomerCredentials(CustomerView.From(customer), key, customer.WebhookSecret));
    }

    [HttpGet("customers/{id}")]
    public async Task<IActionResult> GetCustomer(string id) =>
        await store.GetCustomerAsync(id) is { } c ? Ok(CustomerView.From(c)) : NotFound();

    [HttpPatch("customers/{id}")]
    public async Task<IActionResult> UpdateCustomer(string id, [FromBody] UpdateCustomerRequest request)
    {
        var c = await store.GetCustomerAsync(id);
        if (c is null) return NotFound();
        if (request.Name is not null) c.Name = request.Name;
        if (request.ContactEmail is not null) c.ContactEmail = request.ContactEmail;
        if (request.WebhookUrl is not null) c.WebhookUrl = request.WebhookUrl.Length == 0 ? null : request.WebhookUrl;
        if (request.AutoReceiptAcknowledgement is not null) c.AutoReceiptAcknowledgement = request.AutoReceiptAcknowledgement;
        if (request.Active is not null) c.Active = request.Active.Value;
        await store.SaveCustomerAsync(c);
        return Ok(CustomerView.From(c));
    }

    [HttpDelete("customers/{id}")]
    public async Task<IActionResult> DeleteCustomer(string id)
    {
        if (await store.GetCustomerAsync(id) is null) return NotFound();
        await store.DeleteCustomerAsync(id);
        return NoContent();
    }

    /// <summary>Issue a new API key (the old one stops working immediately).</summary>
    [HttpPost("customers/{id}/rotate-key")]
    public async Task<IActionResult> RotateKey(string id)
    {
        var c = await store.GetCustomerAsync(id);
        if (c is null) return NotFound();
        var (key, hash, prefix) = ApiKeyAuthenticationHandler.NewApiKey(options.Value.Environment);
        c.ApiKeyHash = hash;
        c.ApiKeyPrefix = prefix;
        await store.SaveCustomerAsync(c);
        return Ok(new CustomerCredentials(CustomerView.From(c), key, c.WebhookSecret));
    }

    /// <summary>
    /// Register the customer in the DBNAlliance SML (pointing to your SMP) and publish its accepted
    /// document types in the SMP, via the mTLS registration API.
    /// </summary>
    [HttpPost("customers/{id}/register")]
    public async Task<IActionResult> Register(string id)
    {
        var c = await store.GetCustomerAsync(id);
        if (c is null) return NotFound();
        if (!registration.IsConfigured)
            return Problem("Registration is not configured: set Compass:Registration:ClientCertificatePath and SmpUrl.", statusCode: 409);
        if (registration.CertificateError is { } certificateError)
            return Problem($"The registration client certificate cannot be used: {certificateError}", statusCode: 409);
        var results = await RegisterAsync(c);
        return Ok(new { customer = CustomerView.From(c), results });
    }

    /// <summary>Remove the customer's SMP records and SML registration.</summary>
    [HttpPost("customers/{id}/unregister")]
    public async Task<IActionResult> Unregister(string id)
    {
        var c = await store.GetCustomerAsync(id);
        if (c is null) return NotFound();
        if (!registration.IsConfigured) return Problem("Registration is not configured.", statusCode: 409);
        var pid = ParticipantIdentifier.Parse(c.ParticipantId);
        var results = new List<object>();
        foreach (var docType in c.Registration.SmpDocumentTypes.ToList())
        {
            var r = await registration.CancelSmpAsync(pid, docType);
            results.Add(new { step = $"smp-cancel {docType}", r.Success, r.StatusCode, r.Body });
            if (r.Success) c.Registration.SmpDocumentTypes.Remove(docType);
        }
        var sml = await registration.CancelSmlAsync(pid);
        results.Add(new { step = "sml-cancel", sml.Success, sml.StatusCode, sml.Body });
        if (sml.Success) c.Registration.SmlRegistered = false;
        c.Registration.LastAttemptAt = DateTimeOffset.UtcNow;
        await store.SaveCustomerAsync(c);
        return Ok(new { customer = CustomerView.From(c), results });
    }

    /// <summary>All outbound messages across customers.</summary>
    [HttpGet("outbound")]
    public async Task<IEnumerable<OutboundView>> Outbound([FromQuery] int limit = 100) =>
        (await store.ListOutboundAsync(null, Math.Clamp(limit, 1, 1000))).Select(OutboundView.From);

    /// <summary>All inbound messages across customers.</summary>
    [HttpGet("inbound")]
    public async Task<IEnumerable<InboundView>> Inbound([FromQuery] int limit = 100) =>
        (await store.ListInboundAsync(null, null, Math.Clamp(limit, 1, 1000))).Select(InboundView.From);

    private async Task<List<object>> RegisterAsync(Customer c)
    {
        var results = new List<object>();
        if (!registration.IsConfigured)
        {
            c.Registration.LastError = "Registration not configured.";
            await store.SaveCustomerAsync(c);
            return results;
        }

        var pid = ParticipantIdentifier.Parse(c.ParticipantId);
        c.Registration.LastAttemptAt = DateTimeOffset.UtcNow;
        c.Registration.LastError = null;

        if (!c.Registration.SmlRegistered)
        {
            var sml = await registration.RegisterSmlAsync(pid, c.Name, c.ContactEmail);
            results.Add(new { step = "sml", sml.Success, sml.StatusCode, sml.Body });
            c.Registration.SmlRegistered = sml.Success;
            if (!sml.Success) c.Registration.LastError = $"SML: {sml.StatusCode} {sml.Body}";
        }

        if (c.Registration.SmlRegistered)
        {
            foreach (var docType in options.Value.Registration.DocumentTypes)
            {
                if (c.Registration.SmpDocumentTypes.Contains(docType)) continue;
                var smp = await registration.RegisterSmpAsync(pid, docType);
                results.Add(new { step = $"smp {docType}", smp.Success, smp.StatusCode, smp.Body });
                if (smp.Success) c.Registration.SmpDocumentTypes.Add(docType);
                else c.Registration.LastError = $"SMP {docType}: {smp.StatusCode} {smp.Body}";
            }
        }
        await store.SaveCustomerAsync(c);
        return results;
    }
}
