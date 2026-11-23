namespace Compass.Api.Storage;

/// <summary>
/// One line of the audit log: who changed what, when, and from where. Entries are only ever added, never
/// changed or removed. <see cref="Details"/> is JSON and never contains secrets (API keys, webhook secrets).
/// </summary>
public sealed class AuditEntry
{
    /// <summary>Assigned by the database (increasing).</summary>
    public long Id { get; set; }

    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;

    /// <summary><see cref="AuditActors"/>: admin, partner, customer, system.</summary>
    public string ActorType { get; set; } = "";

    /// <summary>"admin" (the single admin key), the partner ID, the customer ID, or the name of the system task.</summary>
    public string ActorId { get; set; } = "";

    /// <summary><see cref="AuditActions"/>, e.g. "customer.created".</summary>
    public string Action { get; set; } = "";

    /// <summary>What was changed: "customer", "partner", "data".</summary>
    public string TargetType { get; set; } = "";

    public string TargetId { get; set; } = "";

    /// <summary>JSON with what changed (for updates: { field: { from, to } }). Never secrets.</summary>
    public string? Details { get; set; }

    /// <summary>The caller's IP address; null for system actions.</summary>
    public string? IpAddress { get; set; }
}

public static class AuditActors
{
    public const string Admin = "admin";
    public const string Partner = "partner";
    public const string Customer = "customer";
    public const string System = "system";
}

public static class AuditActions
{
    public const string CustomerCreated = "customer.created";
    public const string CustomerUpdated = "customer.updated";
    public const string CustomerDeleted = "customer.deleted";
    public const string CustomerKeyRotated = "customer.key_rotated";
    public const string CustomerRegistered = "customer.registered";
    public const string CustomerRegistrationFailed = "customer.registration_failed";
    public const string CustomerUnregistered = "customer.unregistered";
    public const string CustomerUnregistrationFailed = "customer.unregistration_failed";
    public const string PartnerCreated = "partner.created";
    public const string PartnerUpdated = "partner.updated";
    public const string PartnerDisabled = "partner.disabled";
    public const string PartnerEnabled = "partner.enabled";
    public const string PartnerKeyRotated = "partner.key_rotated";
    public const string DataImported = "data.imported_from_json";
}

public static class AuditTargets
{
    public const string Customer = "customer";
    public const string Partner = "partner";
    public const string Data = "data";
}

/// <summary>Filters for reading the audit log (all optional). Results are newest first.</summary>
public sealed record AuditQuery(
    string? TargetType = null, string? TargetId = null, string? Action = null, string? ActorId = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, long? BeforeId = null, int Limit = 100);

/// <summary>
/// Where audit entries are kept. On SQL Server: the AuditLogs table. With the JSON store there is no audit
/// log (<see cref="IsEnabled"/> is false and entries are dropped).
/// </summary>
public interface IAuditLog
{
    bool IsEnabled { get; }
    Task AddAsync(AuditEntry entry);
    Task<IReadOnlyList<AuditEntry>> ListAsync(AuditQuery query);
}

/// <summary>Used with the JSON store: no audit log.</summary>
public sealed class NullAuditLog : IAuditLog
{
    public bool IsEnabled => false;
    public Task AddAsync(AuditEntry entry) => Task.CompletedTask;
    public Task<IReadOnlyList<AuditEntry>> ListAsync(AuditQuery query) => Task.FromResult<IReadOnlyList<AuditEntry>>([]);
}
