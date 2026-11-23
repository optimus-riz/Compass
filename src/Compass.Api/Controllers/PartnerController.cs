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
    IOptions<CompassOptions> options) : CustomerManagementController(store, registration, audit, options)
{
    protected override string? PartnerScope => User.PartnerId();

    /// <summary>The calling partner.</summary>
    [HttpGet]
    public async Task<IActionResult> Me() =>
        await Store.GetPartnerAsync(User.PartnerId()) is { } p ? Ok(PartnerView.From(p)) : NotFound();
}
