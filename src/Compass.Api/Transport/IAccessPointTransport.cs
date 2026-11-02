using Compass.Api.Dbna;
using Compass.Api.Discovery;

namespace Compass.Api.Transport;

public sealed record TransportRequest(
    string MessageId,
    ParticipantIdentifier Sender,
    ParticipantIdentifier Receiver,
    string DocumentTypeId,
    string ProcessId,
    string XheHeaderId,
    byte[] XheBytes,
    DocumentRoute? Route);

public sealed record TransportResult(
    bool Success,
    bool Permanent,
    string? Error,
    string? As4MessageId = null,
    string? EndpointUrl = null,
    string? ReceiverAccessPoint = null,
    string? RawReport = null)
{
    public static TransportResult Ok(string? as4MessageId, string? endpoint, string? receiverAp, string? raw = null) =>
        new(true, false, null, as4MessageId, endpoint, receiverAp, raw);

    public static TransportResult Transient(string error, string? raw = null) => new(false, false, error, RawReport: raw);

    public static TransportResult Fatal(string error, string? raw = null) => new(false, true, error, RawReport: raw);
}

/// <summary>
/// Moves an XHE envelope from our Access Point (Corner 2) to the receiver's Access Point (Corner 3).
/// In DBNAlliance this is AS4 (Profile for AS4 v1.0: BDXR AS4, SOAP 1.2, WS-Security RSA-SHA256 signing,
/// AES-256-GCM encryption, signed non-repudiation receipts). AS4 itself is delegated to a gateway.
/// </summary>
public interface IAccessPointTransport
{
    string Name { get; }

    /// <summary>Whether Compass should resolve SML/SMP itself before calling the transport.</summary>
    bool RequiresDiscovery { get; }

    Task<TransportResult> SendAsync(TransportRequest request, CancellationToken ct);
}
