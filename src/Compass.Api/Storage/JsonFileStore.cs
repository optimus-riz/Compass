using System.Text.Json;
using System.Text.Json.Serialization;
using Compass.Api.Configuration;
using Microsoft.Extensions.Options;

namespace Compass.Api.Storage;

/// <summary>
/// Single-instance store: in-memory collections persisted as JSON files under the data directory.
/// Every mutation rewrites the affected collection file atomically (write to temp + rename).
/// </summary>
public sealed class JsonFileStore : ICompassStore
{
    /// <summary>The JSON format of the data files (also used by the SQL Server import).</summary>
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dir;
    private readonly DocumentFiles _documents;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, Customer> _customers;
    private readonly Dictionary<string, Partner> _partners;
    private readonly Dictionary<string, OutboundMessage> _outbound;
    private readonly Dictionary<string, InboundMessage> _inbound;
    private readonly Dictionary<string, WebhookDelivery> _webhooks;

    public JsonFileStore(IOptions<CompassOptions> options)
    {
        _dir = Path.GetFullPath(options.Value.DataDirectory);
        _documents = new DocumentFiles(_dir);
        _customers = Load<Customer>("customers.json", c => c.Id);
        _partners = Load<Partner>("partners.json", p => p.Id);
        _outbound = Load<OutboundMessage>("outbound.json", m => m.Id);
        _inbound = Load<InboundMessage>("inbound.json", m => m.Id);
        _webhooks = Load<WebhookDelivery>("webhooks.json", w => w.Id);
    }

    private Dictionary<string, T> Load<T>(string file, Func<T, string> key)
    {
        var path = Path.Combine(_dir, file);
        if (!File.Exists(path)) return new Dictionary<string, T>();
        var items = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), Json) ?? [];
        return items.ToDictionary(key);
    }

    private void Persist<T>(string file, Dictionary<string, T> items)
    {
        var path = Path.Combine(_dir, file);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(items.Values.ToList(), Json));
        File.Move(tmp, path, overwrite: true);
    }

    private static T Clone<T>(T item) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(item, Json), Json)!;

    private async Task<TResult> Read<TResult>(Func<TResult> read)
    {
        await _lock.WaitAsync();
        try { return read(); }
        finally { _lock.Release(); }
    }

    private async Task Write(Action write)
    {
        await _lock.WaitAsync();
        try { write(); }
        finally { _lock.Release(); }
    }

    // ---- Customers ----
    public Task<Customer?> GetCustomerAsync(string id) =>
        Read(() => _customers.TryGetValue(id, out var c) ? Clone(c) : null);

    public Task<Customer?> FindCustomerByApiKeyHashAsync(string apiKeyHash) =>
        Read(() => _customers.Values.FirstOrDefault(c => c.ApiKeyHash == apiKeyHash) is { } c ? Clone(c) : null);

    public Task<Customer?> FindCustomerByParticipantAsync(string participantId) =>
        Read(() => _customers.Values.FirstOrDefault(c => string.Equals(c.ParticipantId, participantId, StringComparison.OrdinalIgnoreCase))
            is { } c ? Clone(c) : null);

    public Task<IReadOnlyList<Customer>> ListCustomersAsync(string? partnerId = null) =>
        Read<IReadOnlyList<Customer>>(() => _customers.Values
            .Where(c => partnerId is null || c.PartnerId == partnerId)
            .OrderBy(c => c.CreatedAt).Select(Clone).ToList());

    public Task SaveCustomerAsync(Customer customer) =>
        Write(() => { _customers[customer.Id] = Clone(customer); Persist("customers.json", _customers); });

    public Task DeleteCustomerAsync(string id) =>
        Write(() => { if (_customers.Remove(id)) Persist("customers.json", _customers); });

    // ---- Partners ----
    public Task<Partner?> GetPartnerAsync(string id) =>
        Read(() => _partners.TryGetValue(id, out var p) ? Clone(p) : null);

    public Task<Partner?> FindPartnerByApiKeyHashAsync(string apiKeyHash) =>
        Read(() => _partners.Values.FirstOrDefault(p => p.ApiKeyHash == apiKeyHash) is { } p ? Clone(p) : null);

    public Task<IReadOnlyList<Partner>> ListPartnersAsync() =>
        Read<IReadOnlyList<Partner>>(() => _partners.Values.OrderBy(p => p.CreatedAt).Select(Clone).ToList());

    public Task SavePartnerAsync(Partner partner) =>
        Write(() => { _partners[partner.Id] = Clone(partner); Persist("partners.json", _partners); });

    // ---- Outbound ----
    public Task<OutboundMessage?> GetOutboundAsync(string id) =>
        Read(() => _outbound.TryGetValue(id, out var m) ? Clone(m) : null);

    public Task<OutboundMessage?> FindOutboundByIdempotencyKeyAsync(string customerId, string key) =>
        Read(() => _outbound.Values.FirstOrDefault(m => m.CustomerId == customerId && m.IdempotencyKey == key) is { } m ? Clone(m) : null);

    public Task<OutboundMessage?> FindOutboundByXheHeaderAsync(string senderId, string xheHeaderId) =>
        Read(() => _outbound.Values.FirstOrDefault(m =>
            string.Equals(m.SenderId, senderId, StringComparison.OrdinalIgnoreCase) && m.XheHeaderId == xheHeaderId) is { } m ? Clone(m) : null);

    public Task<IReadOnlyList<OutboundMessage>> ListOutboundAsync(string? customerId, int limit) =>
        Read<IReadOnlyList<OutboundMessage>>(() => _outbound.Values
            .Where(m => customerId is null || m.CustomerId == customerId)
            .OrderByDescending(m => m.CreatedAt).Take(limit).Select(Clone).ToList());

    public Task<IReadOnlyList<OutboundMessage>> GetDueOutboundAsync(DateTimeOffset now, int max) =>
        Read<IReadOnlyList<OutboundMessage>>(() => _outbound.Values
            .Where(m => m.Status is OutboundStatus.Queued or OutboundStatus.Retrying && m.NextAttemptAt <= now)
            .OrderBy(m => m.NextAttemptAt).Take(max).Select(Clone).ToList());

    public Task SaveOutboundAsync(OutboundMessage message) =>
        Write(() => { _outbound[message.Id] = Clone(message); Persist("outbound.json", _outbound); });

    // ---- Inbound ----
    public Task<InboundMessage?> GetInboundAsync(string id) =>
        Read(() => _inbound.TryGetValue(id, out var m) ? Clone(m) : null);

    public Task<InboundMessage?> FindInboundAsync(string senderId, string xheHeaderId) =>
        Read(() => _inbound.Values.FirstOrDefault(m =>
            string.Equals(m.SenderId, senderId, StringComparison.OrdinalIgnoreCase) && m.XheHeaderId == xheHeaderId) is { } m ? Clone(m) : null);

    public Task<IReadOnlyList<InboundMessage>> ListInboundAsync(string? customerId, InboundStatus? status, int limit) =>
        Read<IReadOnlyList<InboundMessage>>(() => _inbound.Values
            .Where(m => (customerId is null || m.CustomerId == customerId) && (status is null || m.Status == status))
            .OrderByDescending(m => m.ReceivedAt).Take(limit).Select(Clone).ToList());

    public Task SaveInboundAsync(InboundMessage message) =>
        Write(() => { _inbound[message.Id] = Clone(message); Persist("inbound.json", _inbound); });

    // ---- Webhooks ----
    public Task<IReadOnlyList<WebhookDelivery>> GetDueWebhooksAsync(DateTimeOffset now, int max) =>
        Read<IReadOnlyList<WebhookDelivery>>(() => _webhooks.Values
            .Where(w => w.Status == WebhookStatus.Pending && w.NextAttemptAt <= now)
            .OrderBy(w => w.NextAttemptAt).Take(max).Select(Clone).ToList());

    public Task<IReadOnlyList<WebhookDelivery>> ListWebhooksAsync(string customerId, int limit) =>
        Read<IReadOnlyList<WebhookDelivery>>(() => _webhooks.Values
            .Where(w => w.CustomerId == customerId && w.PartnerId == null)
            .OrderByDescending(w => w.CreatedAt).Take(limit).Select(Clone).ToList());

    public Task<IReadOnlyList<WebhookDelivery>> ListPartnerWebhooksAsync(string partnerId, int limit) =>
        Read<IReadOnlyList<WebhookDelivery>>(() => _webhooks.Values
            .Where(w => w.PartnerId == partnerId)
            .OrderByDescending(w => w.CreatedAt).Take(limit).Select(Clone).ToList());

    public Task<WebhookDelivery?> GetWebhookAsync(string id) =>
        Read(() => _webhooks.TryGetValue(id, out var w) ? Clone(w) : null);

    public Task SaveWebhookAsync(WebhookDelivery delivery) =>
        Write(() => { _webhooks[delivery.Id] = Clone(delivery); Persist("webhooks.json", _webhooks); });

    // ---- Documents ----
    public Task SaveDocumentAsync(string key, byte[] content) => _documents.SaveAsync(key, content);

    public Task<byte[]?> ReadDocumentAsync(string key) => _documents.ReadAsync(key);
}
