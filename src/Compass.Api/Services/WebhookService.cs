using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Compass.Api.Configuration;
using Compass.Api.Storage;
using Microsoft.Extensions.Options;

namespace Compass.Api.Services;

/// <summary>Event types Compass POSTs to a customer's webhook URL (or, for a partner's customers, to the partner's).</summary>
public static class WebhookEvents
{
    /// <summary>An invoice addressed to the customer arrived from the DBNAlliance network.</summary>
    public const string InvoiceReceived = "invoice.received";
    /// <summary>Another business document (credit note, encrypted payload, ...) arrived.</summary>
    public const string DocumentReceived = "document.received";
    /// <summary>A document the customer sent was accepted by the receiver's Access Point (AS4 receipt).</summary>
    public const string DocumentSent = "document.sent";
    /// <summary>A document the customer sent could not be delivered.</summary>
    public const string DocumentFailed = "document.failed";
    /// <summary>The receiver sent a Receipt Acknowledgement for a document the customer sent.</summary>
    public const string DocumentAcknowledged = "document.acknowledged";
    /// <summary>The receiver's Access Point sent a Message Level Response rejecting a document.</summary>
    public const string DocumentRejected = "document.rejected";
    public const string Test = "webhook.test";
}

/// <summary>Queues webhook events and signs them. Delivery happens in <see cref="WebhookDispatcher"/>.</summary>
public sealed class WebhookService(ICompassStore store, IOptions<CompassOptions> options, ILogger<WebhookService> logger)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public CompassOptions Options => options.Value;

    /// <summary>
    /// Queues an event about a customer. A partner's customer: to the partner's webhook (the customer's own URL
    /// is not used). Any other customer: to its own webhook. Returns null when there is no URL to send to.
    /// </summary>
    public async Task<WebhookDelivery?> EnqueueAsync(Customer customer, string eventType, object data, string? relatedId)
    {
        string? partnerId = null;
        if (customer.PartnerId is { } id)
        {
            var partner = await store.GetPartnerAsync(id);
            if (string.IsNullOrWhiteSpace(partner?.WebhookUrl))
            {
                logger.LogDebug("Partner {Partner} of customer {Customer} has no webhook URL; {Event} is only available via the API",
                    id, customer.Id, eventType);
                return null;
            }
            partnerId = id;
        }
        else if (string.IsNullOrWhiteSpace(customer.WebhookUrl))
        {
            logger.LogDebug("Customer {Customer} has no webhook URL; {Event} is only available via the API", customer.Id, eventType);
            return null;
        }

        return await SaveAsync(new WebhookDelivery { CustomerId = customer.Id, PartnerId = partnerId, EventType = eventType, RelatedId = relatedId },
            new { id = customer.Id, participantId = customer.ParticipantId }, data);
    }

    /// <summary>Queues a webhook.test event to a partner's webhook. Returns null when the partner has no URL.</summary>
    public async Task<WebhookDelivery?> EnqueuePartnerTestAsync(Partner partner)
    {
        if (string.IsNullOrWhiteSpace(partner.WebhookUrl)) return null;
        return await SaveAsync(new WebhookDelivery { PartnerId = partner.Id, EventType = WebhookEvents.Test }, null,
            new { message = "Hello from Compass" });
    }

    private async Task<WebhookDelivery> SaveAsync(WebhookDelivery delivery, object? customer, object data)
    {
        delivery.Payload = JsonSerializer.Serialize(new
        {
            id = delivery.Id,
            type = delivery.EventType,
            createdAt = delivery.CreatedAt,
            environment = options.Value.Environment.ToString().ToLowerInvariant(),
            customer, // which customer the event is about (left out of a partner's test event)
            data
        }, Json);
        await store.SaveWebhookAsync(delivery);
        return delivery;
    }

    /// <summary>
    /// Signature header value: "t={unix seconds},v1={hex HMAC-SHA256(secret, "{t}.{body}")}".
    /// Receivers recompute it with their webhook secret and reject stale timestamps.
    /// </summary>
    public static string Sign(string secret, long timestamp, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}"));
        return $"t={timestamp},v1={Convert.ToHexString(mac).ToLowerInvariant()}";
    }
}
