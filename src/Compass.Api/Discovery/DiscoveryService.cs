using System.Collections.Concurrent;
using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Microsoft.Extensions.Options;

namespace Compass.Api.Discovery;

public sealed record ReceiverEndpoint(
    string AddressUri,
    string TransportProfileId,
    string? TechnicalContact,
    string? CertificateSubject,
    string? CertificateBase64,
    DateTime? CertificateNotAfter,
    bool AcceptsEncryptedPayloads);

public sealed record DiscoveryResult(
    ParticipantIdentifier Participant,
    string SmlZone,
    string SmlDnsName,
    bool Registered,
    string? SmpUrl,
    IReadOnlyList<SmpServiceReference> SupportedDocumentTypes,
    string? Error);

public sealed record DocumentRoute(
    ParticipantIdentifier Receiver,
    string DocumentTypeId,
    string ProcessId,
    ReceiverEndpoint Endpoint,
    bool SignerTrusted);

public sealed class ReceiverNotReachableException(string message, bool permanent) : Exception(message)
{
    /// <summary>True when retrying will not help (not registered, document type unsupported, ...).</summary>
    public bool Permanent { get; } = permanent;
}

/// <summary>
/// Dynamic discovery (Terms and Definitions: "by solely knowing the Participant Identifier, a sender
/// can discover what the Participant can receive, how and where"): SML (DNS NAPTR) → SMP 2.0.
/// </summary>
public sealed class DiscoveryService(
    DnsNaptrClient dns,
    SmpClient smp,
    IOptions<CompassOptions> options,
    ILogger<DiscoveryService> logger)
{
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, string? SmpUrl)> _smlCache = new();

    /// <summary>Finds the SMP URL of a participant via the SML (Profile for SML v1.2, section 4).</summary>
    public async Task<string?> FindSmpAsync(ParticipantIdentifier participant, CancellationToken ct)
    {
        var zone = options.Value.SmlZone;
        var dnsName = participant.SmlDnsName(zone);
        if (_smlCache.TryGetValue(dnsName, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.SmpUrl;

        var records = await dns.QueryAsync(dnsName, ct);
        var record = records.FirstOrDefault(r =>
            string.Equals(r.Service, DbnaConstants.SmlNaptrService, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Flags, "U", StringComparison.OrdinalIgnoreCase));

        string? smpUrl = null;
        if (record is not null)
        {
            // Reg.exp. is "!^.*$!{URL}!"; clients SHOULD ignore the regex and use the URL part.
            var parts = record.Regexp.Split('!');
            smpUrl = parts.Length >= 3 ? parts[2] : null;
        }

        // Access Points MUST NOT cache longer than the TTL.
        var ttl = record is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(record.Ttl);
        var max = options.Value.Discovery.CacheDuration;
        _smlCache[dnsName] = (DateTimeOffset.UtcNow + (ttl < max ? ttl : max), smpUrl);
        logger.LogDebug("SML {DnsName} → {Smp}", dnsName, smpUrl ?? "(not registered)");
        return smpUrl;
    }

    /// <summary>Full lookup of a participant for display / diagnostics.</summary>
    public async Task<DiscoveryResult> LookupAsync(ParticipantIdentifier participant, CancellationToken ct)
    {
        var zone = options.Value.SmlZone;
        var dnsName = participant.SmlDnsName(zone);
        try
        {
            var smpUrl = await FindSmpAsync(participant, ct);
            if (smpUrl is null)
                return new DiscoveryResult(participant, zone, dnsName, false, null, [], null);
            var services = await smp.GetServiceGroupAsync(smpUrl, participant, ct);
            return new DiscoveryResult(participant, zone, dnsName, true, smpUrl, services, null);
        }
        catch (Exception ex) when (ex is DnsLookupException or SmpException or HttpRequestException or TaskCanceledException)
        {
            return new DiscoveryResult(participant, zone, dnsName, false, null, [], ex.Message);
        }
    }

    /// <summary>
    /// Resolves where a document must be sent: SML → ServiceGroup (must list the document type) →
    /// signed ServiceMetadata → the AS4 endpoint with a currently valid certificate.
    /// </summary>
    public async Task<DocumentRoute> ResolveAsync(ParticipantIdentifier receiver, string documentTypeId, CancellationToken ct)
    {
        var smpUrl = await FindSmpAsync(receiver, ct)
                     ?? throw new ReceiverNotReachableException(
                         $"{receiver} is not registered in the DBNAlliance SML ({options.Value.SmlZone}).", permanent: true);

        // SMP profile 4.2: call the ServiceGroup first, never guess ServiceMetadata.
        var services = await smp.GetServiceGroupAsync(smpUrl, receiver, ct);
        // Response documents match in any accepted spelling; the route carries the receiver's own spelling.
        var registered = DbnaConstants.FindRegisteredSpelling(documentTypeId, services.Select(s => s.DocumentTypeId));
        var service = services.FirstOrDefault(s => string.Equals(s.DocumentTypeId, registered, StringComparison.Ordinal))
                      ?? throw new ReceiverNotReachableException(
                          $"{receiver} does not accept document type '{documentTypeId}'. Supported: " +
                          (services.Count == 0 ? "none" : string.Join(", ", services.Select(s => s.DocumentTypeId))), permanent: true);

        var metadata = await smp.GetServiceMetadataAsync(smpUrl, receiver, service.DocumentTypeScheme, service.DocumentTypeId, ct)
                       ?? throw new ReceiverNotReachableException($"SMP has no ServiceMetadata for {receiver} / {documentTypeId}.", permanent: true);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var endpoint = metadata.Endpoints
            .Where(e => string.Equals(e.TransportProfileId, DbnaConstants.As4TransportProfileId, StringComparison.OrdinalIgnoreCase))
            .Select(e => (Endpoint: e, Cert: e.Certificates.FirstOrDefault(c =>
                !c.TypeCode.Equals(DbnaConstants.XheEncryptionCertificateTypeCode, StringComparison.OrdinalIgnoreCase) && c.IsCurrentlyValid(today))))
            .FirstOrDefault(x => x.Cert is not null);
        if (endpoint.Endpoint is null)
            throw new ReceiverNotReachableException(
                $"No AS4 endpoint ({DbnaConstants.As4TransportProfileId}) with a valid certificate for {receiver}.", permanent: true);

        var process = metadata.Processes.FirstOrDefault() ?? service.Processes.FirstOrDefault() ?? DbnaConstants.NoProcess;
        var cert = endpoint.Cert!.Certificate;
        return new DocumentRoute(receiver, service.DocumentTypeId, process,
            new ReceiverEndpoint(endpoint.Endpoint.AddressUri, endpoint.Endpoint.TransportProfileId, endpoint.Endpoint.Contact,
                cert.Subject, Convert.ToBase64String(cert.RawData), cert.NotAfter,
                endpoint.Endpoint.Certificates.Any(c => c.TypeCode.Equals(DbnaConstants.XheEncryptionCertificateTypeCode, StringComparison.OrdinalIgnoreCase))),
            metadata.SignerTrusted);
    }
}
