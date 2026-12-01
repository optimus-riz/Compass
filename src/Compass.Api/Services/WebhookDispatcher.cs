using System.Text;
using Compass.Api.Storage;

namespace Compass.Api.Services;

/// <summary>Background delivery of webhook events with retries.</summary>
public sealed class WebhookDispatcher(
    IServiceScopeFactory scopes,
    IHttpClientFactory httpFactory,
    ILogger<WebhookDispatcher> logger) : BackgroundService
{
    public const string HttpClientName = "webhooks";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Webhook dispatcher iteration failed");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICompassStore>();
        var webhooks = scope.ServiceProvider.GetRequiredService<WebhookService>();
        var due = await store.GetDueWebhooksAsync(DateTimeOffset.UtcNow, 20);
        foreach (var delivery in due)
            await DeliverAsync(delivery, store, webhooks, ct);
    }

    private async Task DeliverAsync(WebhookDelivery d, ICompassStore store, WebhookService webhooks, CancellationToken ct)
    {
        var (url, secret, recipient) = await TargetAsync(store, d);
        if (string.IsNullOrWhiteSpace(url))
        {
            d.Status = WebhookStatus.Failed;
            d.LastError = d.PartnerId is null ? "Customer or webhook URL no longer exists." : "Partner webhook URL no longer exists.";
            await store.SaveWebhookAsync(d);
            return;
        }

        d.Attempts++;
        var http = httpFactory.CreateClient(HttpClientName);
        http.Timeout = TimeSpan.FromSeconds(webhooks.Options.Webhooks.TimeoutSeconds);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(d.Payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Compass-Event", d.EventType);
        request.Headers.Add("X-Compass-Delivery", d.Id);
        request.Headers.Add("X-Compass-Signature", WebhookService.Sign(secret!, timestamp, d.Payload));
        request.Headers.UserAgent.ParseAdd("Compass-Webhooks/1.0");

        try
        {
            using var response = await http.SendAsync(request, ct);
            d.LastStatusCode = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                d.Status = WebhookStatus.Delivered;
                d.DeliveredAt = DateTimeOffset.UtcNow;
                d.LastError = null;
                await store.SaveWebhookAsync(d);
                await MarkInboundDeliveredAsync(store, d);
                logger.LogInformation("Webhook {Event} {Id} delivered to {Recipient}", d.EventType, d.Id, recipient);
                return;
            }
            d.LastError = $"HTTP {(int)response.StatusCode}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            d.LastError = ex.Message;
        }

        var schedule = webhooks.Options.Webhooks.RetrySchedule;
        if (d.Attempts > schedule.Count)
        {
            d.Status = WebhookStatus.Failed;
            logger.LogWarning("Webhook {Id} to {Recipient} failed permanently: {Error}", d.Id, recipient, d.LastError);
        }
        else
        {
            d.NextAttemptAt = DateTimeOffset.UtcNow + schedule[d.Attempts - 1];
            logger.LogInformation("Webhook {Id} attempt {Attempt} failed ({Error}); retrying at {Next}", d.Id, d.Attempts, d.LastError, d.NextAttemptAt);
        }
        await store.SaveWebhookAsync(d);
    }

    /// <summary>The partner's webhook for a partner delivery, otherwise the customer's own.</summary>
    private static async Task<(string? Url, string? Secret, string Recipient)> TargetAsync(ICompassStore store, WebhookDelivery d)
    {
        if (d.PartnerId is { } partnerId)
            return await store.GetPartnerAsync(partnerId) is { } p ? (p.WebhookUrl, p.WebhookSecret, partnerId) : (null, null, partnerId);
        return d.CustomerId is { } customerId && await store.GetCustomerAsync(customerId) is { } c
            ? (c.WebhookUrl, c.WebhookSecret, customerId)
            : (null, null, d.CustomerId ?? "");
    }

    private static async Task MarkInboundDeliveredAsync(ICompassStore store, WebhookDelivery d)
    {
        if (d.RelatedId is null || !d.RelatedId.StartsWith("in_", StringComparison.Ordinal)) return;
        if (d.EventType is not (WebhookEvents.InvoiceReceived or WebhookEvents.DocumentReceived)) return;
        var inbound = await store.GetInboundAsync(d.RelatedId);
        if (inbound is { Status: InboundStatus.Received })
        {
            inbound.Status = InboundStatus.Delivered;
            inbound.DeliveredAt = DateTimeOffset.UtcNow;
            await store.SaveInboundAsync(inbound);
        }
    }
}
