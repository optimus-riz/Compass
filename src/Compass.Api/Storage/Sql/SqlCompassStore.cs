using Compass.Api.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Compass.Api.Storage.Sql;

/// <summary>
/// <see cref="ICompassStore"/> on SQL Server (Entity Framework Core). Behaves like <see cref="JsonFileStore"/>:
/// reads return detached copies, saves insert or update the whole record. Each call uses its own short-lived
/// DbContext, so the store is safe as a singleton. Deleting a customer is a soft delete: the row and its
/// message history stay, but the customer can no longer be found or authenticate.
/// </summary>
public sealed class SqlCompassStore(IDbContextFactory<CompassDbContext> factory, IOptions<CompassOptions> options) : ICompassStore
{
    private readonly DocumentFiles _documents = new(options.Value.DataDirectory);

    // ---- Customers ----
    public Task<Customer?> GetCustomerAsync(string id) => FindCustomerAsync(c => c.Id == id);

    public Task<Customer?> FindCustomerByApiKeyHashAsync(string apiKeyHash) => FindCustomerAsync(c => c.ApiKeyHash == apiKeyHash);

    // The column is case-insensitive, like the participant identifiers themselves.
    public Task<Customer?> FindCustomerByParticipantAsync(string participantId) =>
        FindCustomerAsync(c => c.ParticipantId == participantId);

    public async Task<IReadOnlyList<Customer>> ListCustomersAsync(string? partnerId = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var rows = await LiveCustomers(db).Where(c => partnerId == null || c.PartnerId == partnerId)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).ToListAsync();
        return rows.Select(ToCustomer).ToList();
    }

    public async Task SaveCustomerAsync(Customer customer)
    {
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Customers.Include(c => c.DocumentTypes).FirstOrDefaultAsync(c => c.Id == customer.Id);
        if (row is null)
        {
            row = new CustomerRow { Id = customer.Id };
            db.Customers.Add(row);
        }

        CopyFields(customer, row);

        // Update the document type list in place (position = list index), so no key is deleted and re-added.
        var types = customer.Registration.SmpDocumentTypes;
        var existing = row.DocumentTypes.OrderBy(d => d.Position).ToList();
        for (var i = 0; i < types.Count; i++)
        {
            if (i < existing.Count) existing[i].DocumentTypeId = types[i];
            else row.DocumentTypes.Add(new CustomerDocumentTypeRow { CustomerId = row.Id, Position = i, DocumentTypeId = types[i] });
        }
        foreach (var extra in existing.Skip(types.Count)) db.CustomerDocumentTypes.Remove(extra);

        await db.SaveChangesAsync();
    }

    public async Task DeleteCustomerAsync(string id)
    {
        await using var db = await factory.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        await db.Customers.Where(c => c.Id == id && c.DeletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, now).SetProperty(c => c.Active, false).SetProperty(c => c.UpdatedAt, now));
    }

    private async Task<Customer?> FindCustomerAsync(System.Linq.Expressions.Expression<Func<CustomerRow, bool>> predicate)
    {
        await using var db = await factory.CreateDbContextAsync();
        var row = await LiveCustomers(db).FirstOrDefaultAsync(predicate);
        return row is null ? null : ToCustomer(row);
    }

    /// <summary>Copies everything except the document type list (and DeletedAt) from the customer to its row.</summary>
    internal static void CopyFields(Customer customer, CustomerRow row)
    {
        row.Name = customer.Name;
        row.ParticipantId = customer.ParticipantId;
        row.ContactEmail = customer.ContactEmail;
        row.PartnerId = customer.PartnerId;
        row.ApiKeyHash = customer.ApiKeyHash;
        row.ApiKeyPrefix = customer.ApiKeyPrefix;
        row.WebhookUrl = customer.WebhookUrl;
        row.WebhookSecret = customer.WebhookSecret;
        row.AutoReceiptAcknowledgement = customer.AutoReceiptAcknowledgement;
        row.Active = customer.Active;
        row.CreatedAt = customer.CreatedAt;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.SmlRegistered = customer.Registration.SmlRegistered;
        row.RegLastAttemptAt = customer.Registration.LastAttemptAt;
        row.RegLastError = customer.Registration.LastError;
    }

    private static IQueryable<CustomerRow> LiveCustomers(CompassDbContext db) =>
        db.Customers.AsNoTracking().Include(c => c.DocumentTypes).Where(c => c.DeletedAt == null);

    internal static Customer ToCustomer(CustomerRow r) => new()
    {
        Id = r.Id,
        Name = r.Name,
        ParticipantId = r.ParticipantId,
        ContactEmail = r.ContactEmail,
        PartnerId = r.PartnerId,
        ApiKeyHash = r.ApiKeyHash,
        ApiKeyPrefix = r.ApiKeyPrefix,
        WebhookUrl = r.WebhookUrl,
        WebhookSecret = r.WebhookSecret,
        AutoReceiptAcknowledgement = r.AutoReceiptAcknowledgement,
        Active = r.Active,
        CreatedAt = r.CreatedAt,
        Registration = new RegistrationState
        {
            SmlRegistered = r.SmlRegistered,
            SmpDocumentTypes = r.DocumentTypes.OrderBy(d => d.Position).Select(d => d.DocumentTypeId).ToList(),
            LastAttemptAt = r.RegLastAttemptAt,
            LastError = r.RegLastError
        }
    };

    // ---- Partners ----
    public async Task<Partner?> GetPartnerAsync(string id)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Partners.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
    }

    public async Task<Partner?> FindPartnerByApiKeyHashAsync(string apiKeyHash)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Partners.AsNoTracking().FirstOrDefaultAsync(p => p.ApiKeyHash == apiKeyHash);
    }

    public async Task<IReadOnlyList<Partner>> ListPartnersAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Partners.AsNoTracking().OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).ToListAsync();
    }

    public Task SavePartnerAsync(Partner partner) => UpsertAsync(db => db.Partners, partner, partner.Id);

    // ---- Outbound ----
    public async Task<OutboundMessage?> GetOutboundAsync(string id)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.OutboundMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
    }

    public async Task<OutboundMessage?> FindOutboundByIdempotencyKeyAsync(string customerId, string key)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.OutboundMessages.AsNoTracking().FirstOrDefaultAsync(m => m.CustomerId == customerId && m.IdempotencyKey == key);
    }

    public async Task<OutboundMessage?> FindOutboundByXheHeaderAsync(string senderId, string xheHeaderId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.OutboundMessages.AsNoTracking().FirstOrDefaultAsync(m => m.XheHeaderId == xheHeaderId && m.SenderId == senderId);
    }

    public async Task<IReadOnlyList<OutboundMessage>> ListOutboundAsync(string? customerId, int limit)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.OutboundMessages.AsNoTracking()
            .Where(m => customerId == null || m.CustomerId == customerId)
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(limit).ToListAsync();
    }

    public async Task<IReadOnlyList<OutboundMessage>> GetDueOutboundAsync(DateTimeOffset now, int max)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.OutboundMessages.AsNoTracking()
            .Where(m => (m.Status == OutboundStatus.Queued || m.Status == OutboundStatus.Retrying) && m.NextAttemptAt <= now)
            .OrderBy(m => m.NextAttemptAt).ThenBy(m => m.Id).Take(max).ToListAsync();
    }

    public Task SaveOutboundAsync(OutboundMessage message) => UpsertAsync(db => db.OutboundMessages, message, message.Id);

    // ---- Inbound ----
    public async Task<InboundMessage?> GetInboundAsync(string id)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.InboundMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
    }

    public async Task<InboundMessage?> FindInboundAsync(string senderId, string xheHeaderId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.InboundMessages.AsNoTracking().FirstOrDefaultAsync(m => m.XheHeaderId == xheHeaderId && m.SenderId == senderId);
    }

    public async Task<IReadOnlyList<InboundMessage>> ListInboundAsync(string? customerId, InboundStatus? status, int limit)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.InboundMessages.AsNoTracking()
            .Where(m => (customerId == null || m.CustomerId == customerId) && (status == null || m.Status == status))
            .OrderByDescending(m => m.ReceivedAt).ThenByDescending(m => m.Id).Take(limit).ToListAsync();
    }

    public Task SaveInboundAsync(InboundMessage message) => UpsertAsync(db => db.InboundMessages, message, message.Id);

    // ---- Webhooks ----
    public async Task<IReadOnlyList<WebhookDelivery>> GetDueWebhooksAsync(DateTimeOffset now, int max)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.WebhookDeliveries.AsNoTracking()
            .Where(w => w.Status == WebhookStatus.Pending && w.NextAttemptAt <= now)
            .OrderBy(w => w.NextAttemptAt).ThenBy(w => w.Id).Take(max).ToListAsync();
    }

    public async Task<IReadOnlyList<WebhookDelivery>> ListWebhooksAsync(string customerId, int limit)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.WebhookDeliveries.AsNoTracking()
            .Where(w => w.CustomerId == customerId && w.PartnerId == null)
            .OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id).Take(limit).ToListAsync();
    }

    public async Task<IReadOnlyList<WebhookDelivery>> ListPartnerWebhooksAsync(string partnerId, int limit)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.WebhookDeliveries.AsNoTracking()
            .Where(w => w.PartnerId == partnerId)
            .OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id).Take(limit).ToListAsync();
    }

    public async Task<WebhookDelivery?> GetWebhookAsync(string id)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.WebhookDeliveries.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id);
    }

    public Task SaveWebhookAsync(WebhookDelivery delivery) => UpsertAsync(db => db.WebhookDeliveries, delivery, delivery.Id);

    // ---- Documents ----
    public Task SaveDocumentAsync(string key, byte[] content) => _documents.SaveAsync(key, content);

    public Task<byte[]?> ReadDocumentAsync(string key) => _documents.ReadAsync(key);

    /// <summary>Inserts the entity, or overwrites every column of the stored one. The caller's object is not tracked afterwards.</summary>
    private async Task UpsertAsync<T>(Func<CompassDbContext, DbSet<T>> set, T entity, string id) where T : class
    {
        await using var db = await factory.CreateDbContextAsync();
        var stored = await set(db).FindAsync(id);
        if (stored is null) set(db).Add(entity);
        else db.Entry(stored).CurrentValues.SetValues(entity);
        await db.SaveChangesAsync();
    }
}
