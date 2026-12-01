using Compass.Api.Dbna;
using Compass.Api.Discovery;
using Compass.Api.Security;
using Compass.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Compass.Api.Controllers;

/// <summary>
/// The inbound webhook for the DBNAlliance network. The AS4 gateway (Corner 3 transport) POSTs every
/// verified, decrypted XHE envelope here; Compass routes it to the right customer.
/// </summary>
[ApiController]
[Authorize(Roles = Roles.Gateway)]
[Route("api/v1/network")]
public sealed class NetworkController(InboundProcessor inbound, OutboundDispatcher dispatcher) : ControllerBase
{
    /// <summary>
    /// Receive an XHE envelope from the AS4 gateway. Body: the XHE XML.
    /// Headers: X-Gateway-Token (required), X-AS4-Message-Id and X-Sending-Access-Point (needed to answer
    /// with a Message Level Response).
    /// Returns 200 when the message was taken over (including when it is rejected with an MLR, which is the
    /// asynchronous DBNAlliance way of reporting message level errors) and 5xx when the gateway should
    /// fail the AS4 exchange so that the sender retries.
    /// </summary>
    [HttpPost("inbound")]
    [Consumes("application/xml", "text/xml", "application/octet-stream")]
    [RequestSizeLimit(100_000_000)]
    public async Task<IActionResult> Inbound(
        [FromHeader(Name = "X-AS4-Message-Id")] string? as4MessageId,
        [FromHeader(Name = "X-Sending-Access-Point")] string? sendingAccessPoint)
    {
        using var ms = new MemoryStream();
        await Request.Body.CopyToAsync(ms);
        var result = await inbound.ProcessAsync(ms.ToArray(), new InboundMetadata(as4MessageId, sendingAccessPoint, "gateway"));
        if (result.MlrOutboundId is not null) dispatcher.Nudge();
        return Ok(new
        {
            accepted = result.Accepted,
            duplicate = result.Duplicate,
            inboundId = result.InboundId,
            errors = result.Errors.Select(e => new { reasonCode = e.ReasonCode, description = e.Description }),
            messageLevelResponseId = result.MlrOutboundId
        });
    }
}

/// <summary>Look up any company on the DBNAlliance network.</summary>
[ApiController]
[Authorize(Roles = $"{Roles.Customer},{Roles.Partner},{Roles.Admin}")]
[Route("api/v1/lookup")]
[Produces("application/json")]
public sealed class LookupController(DiscoveryService discovery) : ControllerBase
{
    /// <summary>
    /// Is this participant registered, and which document types does it accept? Uses the SML (DNS) and the
    /// participant's SMP. Pass documentTypeId to also resolve the receiving Access Point endpoint.
    /// </summary>
    /// <param name="participantId">e.g. DUNS::376061359 (URL-encode the colons if your client requires it).</param>
    /// <param name="documentTypeId">Optional document type, e.g. the Core Invoice identifier.</param>
    /// <param name="ct"></param>
    [HttpGet("{participantId}")]
    public async Task<IActionResult> Lookup(string participantId, [FromQuery] string? documentTypeId, CancellationToken ct)
    {
        if (!ParticipantIdentifier.TryParse(Uri.UnescapeDataString(participantId), out var id, out var error))
            return BadRequest(new { error });

        var result = await discovery.LookupAsync(id, ct);
        object? route = null;
        if (documentTypeId is not null && result.Registered)
        {
            try
            {
                var r = await discovery.ResolveAsync(id, documentTypeId, ct);
                route = new { r.DocumentTypeId, r.ProcessId, r.Endpoint, smpSignerTrusted = r.SignerTrusted };
            }
            catch (Exception ex) when (ex is ReceiverNotReachableException or SmpException or HttpRequestException)
            {
                route = new { error = ex.Message };
            }
        }

        return Ok(new
        {
            participantId = id.ToString(),
            result.SmlZone,
            result.SmlDnsName,
            result.Registered,
            result.SmpUrl,
            acceptsCoreInvoice = result.SupportedDocumentTypes.Any(s =>
                s.DocumentTypeId.Equals(DbnaConstants.DocTypeCoreInvoice, StringComparison.OrdinalIgnoreCase)),
            supportedDocumentTypes = result.SupportedDocumentTypes,
            route,
            result.Error
        });
    }
}
