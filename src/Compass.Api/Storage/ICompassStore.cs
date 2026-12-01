namespace Compass.Api.Storage;

/// <summary>
/// Persistence used by Compass. The default <see cref="JsonFileStore"/> keeps everything in memory and
/// writes JSON files to the data directory, which is fine for development and a single instance.
/// For production implement this interface on a database (e.g. EF Core + SQL Server / PostgreSQL)
/// and register it in Program.cs instead.
/// </summary>
public interface ICompassStore
{
    // Customers
    Task<Customer?> GetCustomerAsync(string id);
    Task<Customer?> FindCustomerByApiKeyHashAsync(string apiKeyHash);
    Task<Customer?> FindCustomerByParticipantAsync(string participantId);
    /// <summary>Oldest first. With a partner ID: only that partner's customers.</summary>
    Task<IReadOnlyList<Customer>> ListCustomersAsync(string? partnerId = null);
    Task SaveCustomerAsync(Customer customer);
    Task DeleteCustomerAsync(string id);

    // Partners (no delete: a partner is disabled instead)
    Task<Partner?> GetPartnerAsync(string id);
    Task<Partner?> FindPartnerByApiKeyHashAsync(string apiKeyHash);
    Task<IReadOnlyList<Partner>> ListPartnersAsync();
    Task SavePartnerAsync(Partner partner);

    // Outbound
    Task<OutboundMessage?> GetOutboundAsync(string id);
    Task<OutboundMessage?> FindOutboundByIdempotencyKeyAsync(string customerId, string key);
    Task<OutboundMessage?> FindOutboundByXheHeaderAsync(string senderId, string xheHeaderId);
    Task<IReadOnlyList<OutboundMessage>> ListOutboundAsync(string? customerId, int limit);
    Task<IReadOnlyList<OutboundMessage>> GetDueOutboundAsync(DateTimeOffset now, int max);
    Task SaveOutboundAsync(OutboundMessage message);

    // Inbound
    Task<InboundMessage?> GetInboundAsync(string id);
    Task<InboundMessage?> FindInboundAsync(string senderId, string xheHeaderId);
    Task<IReadOnlyList<InboundMessage>> ListInboundAsync(string? customerId, InboundStatus? status, int limit);
    Task SaveInboundAsync(InboundMessage message);

    // Webhooks
    Task<IReadOnlyList<WebhookDelivery>> GetDueWebhooksAsync(DateTimeOffset now, int max);
    /// <summary>Deliveries to the customer's own webhook (not those sent to its partner), newest first.</summary>
    Task<IReadOnlyList<WebhookDelivery>> ListWebhooksAsync(string customerId, int limit);
    /// <summary>Deliveries to the partner's webhook, newest first.</summary>
    Task<IReadOnlyList<WebhookDelivery>> ListPartnerWebhooksAsync(string partnerId, int limit);
    Task<WebhookDelivery?> GetWebhookAsync(string id);
    Task SaveWebhookAsync(WebhookDelivery delivery);

    // Raw documents (UBL, XHE) by key, e.g. "out_xxx.xhe.xml"
    Task SaveDocumentAsync(string key, byte[] content);
    Task<byte[]?> ReadDocumentAsync(string key);
}
