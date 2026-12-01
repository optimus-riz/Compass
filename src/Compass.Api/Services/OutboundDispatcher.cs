using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Compass.Api.Discovery;
using Compass.Api.Storage;
using Compass.Api.Transport;
using Compass.Api.Xhe;
using Microsoft.Extensions.Options;

namespace Compass.Api.Services;

/// <summary>
/// Sends queued outbound messages: discovery (SML → SMP) and hand-over to the AS4 transport, with the
/// retry policy of the DBNAlliance AS4 profile (section 4.2.3) and failure notification (4.2.5).
/// </summary>
public sealed class OutboundDispatcher(
    IServiceScopeFactory scopes,
    IAccessPointTransport transport,
    IOptions<CompassOptions> options,
    ILogger<OutboundDispatcher> logger) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0);

    /// <summary>Wakes the dispatcher immediately (after a new message was queued).</summary>
    public void Nudge()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverInterruptedAsync();
        logger.LogInformation("Outbound dispatcher started (transport: {Transport}, SML zone: {Zone})", transport.Name, options.Value.SmlZone);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Outbound dispatcher iteration failed");
            }
            await _wake.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private async Task RecoverInterruptedAsync()
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICompassStore>();
        foreach (var m in await store.ListOutboundAsync(null, int.MaxValue))
        {
            if (m.Status != OutboundStatus.Sending) continue;
            m.Status = OutboundStatus.Retrying;
            m.NextAttemptAt = DateTimeOffset.UtcNow;
            await store.SaveOutboundAsync(m);
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<ICompassStore>();
        foreach (var message in await store.GetDueOutboundAsync(DateTimeOffset.UtcNow, 10))
            await SendAsync(message, store, sp.GetRequiredService<DiscoveryService>(), sp.GetRequiredService<WebhookService>(), ct);
    }

    private async Task SendAsync(OutboundMessage m, ICompassStore store, DiscoveryService discovery, WebhookService webhooks, CancellationToken ct)
    {
        m.Status = OutboundStatus.Sending;
        m.Attempts++;
        await store.SaveOutboundAsync(m);

        var sender = ParticipantIdentifier.Parse(m.SenderId);
        var receiver = ParticipantIdentifier.Parse(m.ReceiverId);
        var xhe = await store.ReadDocumentAsync($"{m.Id}.xhe.xml");
        if (xhe is null)
        {
            await FinishAsync(m, store, webhooks, TransportResult.Fatal("Stored envelope is missing."));
            return;
        }

        TransportResult result;
        try
        {
            DocumentRoute? route = null;
            if (transport.RequiresDiscovery)
            {
                route = await discovery.ResolveAsync(receiver, m.DocumentTypeId, ct);
                m.ReceiverEndpointUrl = route.Endpoint.AddressUri;
                if (!string.Equals(route.DocumentTypeId, m.DocumentTypeId, StringComparison.Ordinal))
                    xhe = await UseReceiverSpellingAsync(m, route.DocumentTypeId, xhe, store);
                if (!route.SignerTrusted)
                    logger.LogWarning("SMP signer for {Receiver} is not chained to a configured DBNAlliance CA", receiver);
            }
            result = await transport.SendAsync(new TransportRequest(m.Id, sender, receiver, m.DocumentTypeId, m.ProcessId,
                m.XheHeaderId, xhe, route), ct);
        }
        catch (ReceiverNotReachableException ex)
        {
            result = ex.Permanent ? TransportResult.Fatal(ex.Message) : TransportResult.Transient(ex.Message);
        }
        catch (Exception ex) when (ex is DnsLookupException or SmpException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            result = TransportResult.Transient($"Discovery failed: {ex.Message}");
        }

        await FinishAsync(m, store, webhooks, result);
    }

    /// <summary>
    /// The receiver registered another spelling of a response document type (see DbnaConstants.SpellingsOf):
    /// rewrites the stored envelope and document so the message is sent with the receiver's spelling.
    /// </summary>
    private async Task<byte[]> UseReceiverSpellingAsync(OutboundMessage m, string spelling, byte[] xhe, ICompassStore store)
    {
        logger.LogInformation("{Receiver} registered '{Spelling}'; sending {Id} with that document type instead of '{Original}'",
            m.ReceiverId, spelling, m.Id, m.DocumentTypeId);
        xhe = ReplaceDocumentType(xhe, m.DocumentTypeId, spelling);
        await store.SaveDocumentAsync($"{m.Id}.xhe.xml", xhe);
        if (await store.ReadDocumentAsync($"{m.Id}.ubl.xml") is { } ubl)
            await store.SaveDocumentAsync($"{m.Id}.ubl.xml", ReplaceDocumentType(ubl, m.DocumentTypeId, spelling));
        m.DocumentTypeId = spelling;
        await store.SaveOutboundAsync(m);
        return xhe;
    }

    /// <summary>Replaces the document type in every CustomizationID element (the XHE payload and the UBL document).</summary>
    internal static byte[] ReplaceDocumentType(byte[] xml, string from, string to)
    {
        var doc = XheSerializer.ParseXml(xml);
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "CustomizationID" &&
                                                       string.Equals(e.Value.Trim(), from, StringComparison.OrdinalIgnoreCase)))
            e.Value = to;
        return XheSerializer.ToUtf8Bytes(doc);
    }

    private async Task FinishAsync(OutboundMessage m, ICompassStore store, WebhookService webhooks, TransportResult result)
    {
        m.TransportReport = result.RawReport;
        m.As4MessageId = result.As4MessageId ?? m.As4MessageId;
        m.ReceiverEndpointUrl = result.EndpointUrl ?? m.ReceiverEndpointUrl;
        m.ReceiverAccessPoint = result.ReceiverAccessPoint ?? m.ReceiverAccessPoint;

        string? eventType = null;
        if (result.Success)
        {
            m.Status = OutboundStatus.Sent;
            m.SentAt = DateTimeOffset.UtcNow;
            m.LastError = null;
            eventType = WebhookEvents.DocumentSent;
            logger.LogInformation("Sent {Id} to {Receiver} (AS4 {As4})", m.Id, m.ReceiverId, m.As4MessageId);
        }
        else
        {
            m.LastError = result.Error;
            var schedule = options.Value.Transport.RetrySchedule;
            var next = m.Attempts <= schedule.Count ? DateTimeOffset.UtcNow + schedule[m.Attempts - 1] : (DateTimeOffset?)null;
            var withinWindow = next is not null && next.Value - m.CreatedAt <= options.Value.Transport.MaxRetryWindow;
            if (result.Permanent || !withinWindow)
            {
                m.Status = OutboundStatus.Failed;
                eventType = WebhookEvents.DocumentFailed;
                logger.LogWarning("Delivery of {Id} to {Receiver} failed permanently: {Error}", m.Id, m.ReceiverId, result.Error);
            }
            else
            {
                m.Status = OutboundStatus.Retrying;
                m.NextAttemptAt = next!.Value;
                logger.LogInformation("Delivery of {Id} failed (attempt {Attempt}): {Error}. Next attempt {Next}", m.Id, m.Attempts, result.Error, next);
            }
        }
        await store.SaveOutboundAsync(m);

        if (eventType is not null && !string.IsNullOrEmpty(m.CustomerId) && await store.GetCustomerAsync(m.CustomerId) is { } customer)
        {
            await webhooks.EnqueueAsync(customer, eventType, new
            {
                outboundId = m.Id,
                kind = m.Kind,
                status = m.Status,
                documentNumber = m.DocumentNumber,
                receiverId = m.ReceiverId,
                documentTypeId = m.DocumentTypeId,
                attempts = m.Attempts,
                as4MessageId = m.As4MessageId,
                receiverEndpointUrl = m.ReceiverEndpointUrl,
                error = m.LastError,
                sentAt = m.SentAt
            }, m.Id);
        }
    }
}
