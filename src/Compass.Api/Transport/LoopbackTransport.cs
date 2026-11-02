using Compass.Api.Configuration;
using Compass.Api.Services;
using Compass.Api.Storage;
using Microsoft.Extensions.Options;

namespace Compass.Api.Transport;

/// <summary>
/// Development transport: delivers envelopes addressed to customers of this Compass instance directly to
/// the inbound pipeline, so the full send → receive → webhook flow can be tried without network access,
/// certificates or an AS4 gateway. Anything addressed elsewhere fails.
/// </summary>
public sealed class LoopbackTransport(IServiceScopeFactory scopes, IOptions<CompassOptions> options, ILogger<LoopbackTransport> logger)
    : IAccessPointTransport
{
    public string Name => "loopback";

    public bool RequiresDiscovery => false;

    public async Task<TransportResult> SendAsync(TransportRequest request, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICompassStore>();
        var inbound = scope.ServiceProvider.GetRequiredService<InboundProcessor>();
        var ap = options.Value.AccessPoint.ServiceProviderId;

        var local = await store.FindCustomerByParticipantAsync(request.Receiver.ToString());
        var isApMessage = ap is not null && string.Equals(request.Receiver.ToString(), ap, StringComparison.OrdinalIgnoreCase);
        if (local is null && !isApMessage)
            return TransportResult.Fatal(
                $"Loopback mode only delivers to customers of this Compass instance and {request.Receiver} is not one. " +
                "Set Compass:Transport:Mode to Phase4Gateway to send over the DBNAlliance network.");

        var as4Id = $"{Guid.NewGuid()}@loopback.compass";
        var result = await inbound.ProcessAsync(request.XheBytes, new InboundMetadata(as4Id, ap, "loopback"));
        logger.LogInformation("Loopback delivery of {Message} → {Receiver}: accepted={Accepted}", request.MessageId, request.Receiver, result.Accepted);

        // Like AS4: the transport succeeds once the receiving side has taken the message. Message level
        // problems are reported asynchronously with an MLR, not as a transport failure.
        return TransportResult.Ok(as4Id, "loopback://compass", ap, null);
    }
}
