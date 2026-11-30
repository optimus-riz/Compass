using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Compass.Api.Registration;
using Compass.Api.Security;
using Compass.Api.Services;
using Compass.Api.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Compass.Api.Controllers;

/// <summary>
/// Customer management shared by the admin API (every customer) and the partner API (only the partner's own
/// customers). The endpoints are the same; <see cref="PartnerScope"/> decides which customers are visible.
/// A customer outside the scope answers 404, exactly like one that does not exist.
/// </summary>
public abstract class CustomerManagementController(
    ICompassStore store,
    DbnaRegistrationClient registration,
    AuditTrail audit,
    IOptions<CompassOptions> options) : ControllerBase
{
    protected ICompassStore Store => store;
    protected AuditTrail Audit => audit;
    protected DbnaRegistrationClient Registration => registration;
    protected CompassOptions Options => options.Value;

    /// <summary>The partner whose customers this API manages, or null for the admin (every customer).</summary>
    protected abstract string? PartnerScope { get; }

    /// <summary>The customer, if it exists and is inside this API's scope.</summary>
    protected async Task<Customer?> FindCustomerAsync(string id)
    {
        var c = await store.GetCustomerAsync(id);
        return c is null || (PartnerScope is { } partnerId && c.PartnerId != partnerId) ? null : c;
    }

    /// <summary>Customers, oldest first. The admin can filter by partnerId; a partner always sees only its own.</summary>
    [HttpGet("customers")]
    public async Task<IEnumerable<CustomerView>> ListCustomers([FromQuery] string? partnerId) =>
        (await store.ListCustomersAsync(PartnerScope ?? partnerId)).Select(CustomerView.From);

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
        if (!IsValidWebhookUrl(request.WebhookUrl))
            return BadRequest(new { error = "webhookUrl must be an absolute URL." });
        if (PartnerScope is not null && !string.IsNullOrEmpty(request.WebhookUrl))
            return BadRequest(new { error = PartnerWebhookOnly });

        var (key, hash, prefix) = ApiKeyAuthenticationHandler.NewApiKey(Options.Environment);
        var customer = new Customer
        {
            Name = request.Name.Trim(),
            ParticipantId = pid.ToString(),
            ContactEmail = request.ContactEmail,
            PartnerId = PartnerScope,
            WebhookUrl = string.IsNullOrEmpty(request.WebhookUrl) ? null : request.WebhookUrl,
            AutoReceiptAcknowledgement = request.AutoReceiptAcknowledgement,
            ApiKeyHash = hash,
            ApiKeyPrefix = prefix
        };
        await store.SaveCustomerAsync(customer);
        await audit.RecordAsync(AuditActions.CustomerCreated, AuditTargets.Customer, customer.Id, new
        {
            customer.Name, customer.ParticipantId, customer.ContactEmail, customer.PartnerId, customer.WebhookUrl,
            customer.AutoReceiptAcknowledgement, apiKeyPrefix = customer.ApiKeyPrefix, request.RegisterOnNetwork
        });
        if (request.RegisterOnNetwork) await RegisterAndAuditAsync(customer);

        return CreatedAtAction(nameof(GetCustomer), new { id = customer.Id },
            new CustomerCredentials(CustomerView.From(customer), key, customer.WebhookSecret));
    }

    /// <summary>One customer.</summary>
    [HttpGet("customers/{id}")]
    public async Task<IActionResult> GetCustomer(string id) =>
        await FindCustomerAsync(id) is { } c ? Ok(CustomerView.From(c)) : NotFound();

    /// <summary>
    /// Change a customer: name, contact email, webhook URL, receipt setting or active flag. Only the fields you send
    /// change. A partner's customers cannot have a webhook URL (their events go to the partner's webhook).
    /// </summary>
    [HttpPatch("customers/{id}")]
    public async Task<IActionResult> UpdateCustomer(string id, [FromBody] UpdateCustomerRequest request)
    {
        var c = await FindCustomerAsync(id);
        if (c is null) return NotFound();
        if (!IsValidWebhookUrl(request.WebhookUrl)) return BadRequest(new { error = "webhookUrl must be an absolute URL (or \"\" to remove it)." });
        if (c.PartnerId is not null && !string.IsNullOrEmpty(request.WebhookUrl))
            return BadRequest(new { error = PartnerWebhookOnly });
        var before = AuditTrail.Snapshot(c);
        if (request.Name is not null) c.Name = request.Name;
        if (request.ContactEmail is not null) c.ContactEmail = request.ContactEmail;
        if (request.WebhookUrl is not null) c.WebhookUrl = request.WebhookUrl.Length == 0 ? null : request.WebhookUrl;
        if (request.AutoReceiptAcknowledgement is not null) c.AutoReceiptAcknowledgement = request.AutoReceiptAcknowledgement;
        if (request.Active is not null) c.Active = request.Active.Value;
        await store.SaveCustomerAsync(c);
        if (AuditTrail.Changes(before, AuditTrail.Snapshot(c)) is { } changes)
            await audit.RecordAsync(AuditActions.CustomerUpdated, AuditTargets.Customer, c.Id, changes);
        return Ok(CustomerView.From(c));
    }

    /// <summary>Delete a customer: its API key stops working at once. Its messages stay in the history.</summary>
    [HttpDelete("customers/{id}")]
    public async Task<IActionResult> DeleteCustomer(string id)
    {
        if (await FindCustomerAsync(id) is not { } c) return NotFound();
        await store.DeleteCustomerAsync(id);
        await audit.RecordAsync(AuditActions.CustomerDeleted, AuditTargets.Customer, id, new { c.Name, c.ParticipantId });
        return NoContent();
    }

    /// <summary>Issue a new API key (the old one stops working immediately).</summary>
    [HttpPost("customers/{id}/rotate-key")]
    public async Task<IActionResult> RotateKey(string id)
    {
        var c = await FindCustomerAsync(id);
        if (c is null) return NotFound();
        var (key, hash, prefix) = ApiKeyAuthenticationHandler.NewApiKey(Options.Environment);
        var oldPrefix = c.ApiKeyPrefix;
        c.ApiKeyHash = hash;
        c.ApiKeyPrefix = prefix;
        await store.SaveCustomerAsync(c);
        // Only the display prefixes (also shown in GET customers), never the key.
        await audit.RecordAsync(AuditActions.CustomerKeyRotated, AuditTargets.Customer, c.Id,
            new { oldApiKeyPrefix = oldPrefix, newApiKeyPrefix = prefix });
        return Ok(new CustomerCredentials(CustomerView.From(c), key, c.WebhookSecret));
    }

    /// <summary>
    /// Register the customer in the DBNAlliance SML (pointing to your SMP) and publish its accepted
    /// document types in the SMP, via the mTLS registration API.
    /// </summary>
    [HttpPost("customers/{id}/register")]
    public async Task<IActionResult> Register(string id)
    {
        var c = await FindCustomerAsync(id);
        if (c is null) return NotFound();
        if (!registration.IsConfigured)
            return Problem("Registration is not configured: set Compass:Registration:ClientCertificatePath and SmpUrl.", statusCode: 409);
        if (registration.CertificateError is { } certificateError)
            return Problem($"The registration client certificate cannot be used: {certificateError}", statusCode: 409);
        var results = await RegisterAndAuditAsync(c);
        return Ok(new { customer = CustomerView.From(c), results });
    }

    /// <summary>Remove the customer's SMP records and SML registration.</summary>
    [HttpPost("customers/{id}/unregister")]
    public async Task<IActionResult> Unregister(string id)
    {
        var c = await FindCustomerAsync(id);
        if (c is null) return NotFound();
        if (!registration.IsConfigured) return Problem("Registration is not configured.", statusCode: 409);
        var pid = ParticipantIdentifier.Parse(c.ParticipantId);
        var results = new List<RegistrationStep>();
        foreach (var docType in c.Registration.SmpDocumentTypes.ToList())
        {
            var r = await registration.CancelSmpAsync(pid, docType);
            results.Add(new RegistrationStep($"smp-cancel {docType}", r.Success, r.StatusCode, r.Body));
            if (r.Success) c.Registration.SmpDocumentTypes.Remove(docType);
        }
        var sml = await registration.CancelSmlAsync(pid);
        results.Add(new RegistrationStep("sml-cancel", sml.Success, sml.StatusCode, sml.Body));
        if (sml.Success) c.Registration.SmlRegistered = false;
        c.Registration.LastAttemptAt = DateTimeOffset.UtcNow;
        await store.SaveCustomerAsync(c);
        await audit.RecordAsync(results.All(r => r.Success) ? AuditActions.CustomerUnregistered : AuditActions.CustomerUnregistrationFailed,
            AuditTargets.Customer, c.Id, RegistrationDetails(c, results));
        return Ok(new { customer = CustomerView.From(c), results });
    }

    /// <summary>Why a partner's customer cannot have its own webhook URL.</summary>
    internal const string PartnerWebhookOnly =
        "A partner's customers have no webhook of their own: their events go to the partner's webhook (PUT /api/v1/partner/webhook).";

    private static bool IsValidWebhookUrl(string? url) =>
        string.IsNullOrEmpty(url) || Uri.TryCreate(url, UriKind.Absolute, out _);

    private async Task<List<RegistrationStep>> RegisterAndAuditAsync(Customer c)
    {
        var results = await RegisterAsync(c);
        var ok = c.Registration.LastError is null && c.Registration.SmlRegistered &&
                 Options.Registration.DocumentTypes.All(c.Registration.SmpDocumentTypes.Contains);
        await audit.RecordAsync(ok ? AuditActions.CustomerRegistered : AuditActions.CustomerRegistrationFailed,
            AuditTargets.Customer, c.Id, RegistrationDetails(c, results));
        return results;
    }

    /// <summary>The outcome without the response bodies (those are in the API response and the customer's lastError).</summary>
    private static object RegistrationDetails(Customer c, List<RegistrationStep> steps) => new
    {
        c.ParticipantId,
        c.Registration.SmlRegistered,
        c.Registration.SmpDocumentTypes,
        error = c.Registration.LastError,
        steps = steps.Select(s => new { s.Step, s.Success, s.StatusCode })
    };

    private async Task<List<RegistrationStep>> RegisterAsync(Customer c)
    {
        var results = new List<RegistrationStep>();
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
            results.Add(new RegistrationStep("sml", sml.Success, sml.StatusCode, sml.Body));
            c.Registration.SmlRegistered = sml.Success;
            if (!sml.Success) c.Registration.LastError = $"SML: {sml.StatusCode} {sml.Body}";
        }

        if (c.Registration.SmlRegistered)
        {
            foreach (var docType in Options.Registration.DocumentTypes)
            {
                if (c.Registration.SmpDocumentTypes.Contains(docType)) continue;
                var smp = await registration.RegisterSmpAsync(pid, docType);
                results.Add(new RegistrationStep($"smp {docType}", smp.Success, smp.StatusCode, smp.Body));
                if (smp.Success) c.Registration.SmpDocumentTypes.Add(docType);
                else c.Registration.LastError = $"SMP {docType}: {smp.StatusCode} {smp.Body}";
            }
        }
        await store.SaveCustomerAsync(c);
        return results;
    }
}
