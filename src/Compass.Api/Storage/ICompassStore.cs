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
    Task<IReadOnlyList<Customer>> ListCustomersAsync();
    Task SaveCustomerAsync(Customer customer);
    Task DeleteCustomerAsync(string id);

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
    Task<IReadOnlyList<WebhookDelivery>> ListWebhooksAsync(string customerId, int limit);
    Task<WebhookDelivery?> GetWebhookAsync(string id);
    Task SaveWebhookAsync(WebhookDelivery delivery);

    // Raw documents (UBL, XHE) by key, e.g. "out_xxx.xhe.xml"
    Task SaveDocumentAsync(string key, byte[] content);
    Task<byte[]?> ReadDocumentAsync(string key);
}
