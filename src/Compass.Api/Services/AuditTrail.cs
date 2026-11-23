using System.Security.Claims;
using System.Text.Json;
using Compass.Api.Security;
using Compass.Api.Storage;

namespace Compass.Api.Services;

/// <summary>
/// Records audit entries for the current request: the actor (admin key, partner key or customer API key) and the caller's
/// IP address come from the request. Call it after the change is saved. If the entry cannot be written the
/// error is logged and the request still succeeds: the change has already happened, and failing the request
/// would make the caller repeat it (for example create the customer twice).
/// </summary>
public sealed class AuditTrail(IAuditLog log, IHttpContextAccessor http, ILogger<AuditTrail> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task RecordAsync(string action, string targetType, string targetId, object? details = null)
    {
        if (!log.IsEnabled) return;
        var context = http.HttpContext;
        var (actorType, actorId) = Actor(context?.User);
        var entry = new AuditEntry
        {
            ActorType = actorType,
            ActorId = actorId,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Details = details is null ? null : JsonSerializer.Serialize(details, Json),
            IpAddress = IpText(context?.Connection.RemoteIpAddress)
        };
        try
        {
            await log.AddAsync(entry);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not write audit entry {Action} {TargetType} {TargetId} by {ActorType} {ActorId}: {Details}",
                action, targetType, targetId, actorType, actorId, entry.Details);
        }
    }

    /// <summary>"::ffff:1.2.3.4" shown as "1.2.3.4"; at most 45 characters (the column size).</summary>
    private static string? IpText(System.Net.IPAddress? ip)
    {
        if (ip is null) return null;
        var text = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        return text.Length > 45 ? text[..45] : text;
    }

    private static (string Type, string Id) Actor(ClaimsPrincipal? user)
    {
        if (user?.IsInRole(Roles.Admin) == true) return (AuditActors.Admin, "admin");
        if (user?.IsInRole(Roles.Partner) == true) return (AuditActors.Partner, user.PartnerId());
        if (user?.IsInRole(Roles.Customer) == true) return (AuditActors.Customer, user.CustomerId());
        return (AuditActors.System, "compass");
    }

    /// <summary>
    /// The fields that differ between two snapshots, as { field: { from, to } }; null when nothing changed.
    /// </summary>
    public static Dictionary<string, object?>? Changes(IReadOnlyDictionary<string, object?> before, IReadOnlyDictionary<string, object?> after)
    {
        var changes = new Dictionary<string, object?>();
        foreach (var (field, newValue) in after)
        {
            var oldValue = before.GetValueOrDefault(field);
            if (!Equals(oldValue, newValue)) changes[field] = new { from = oldValue, to = newValue };
        }
        return changes.Count == 0 ? null : changes;
    }

    /// <summary>The partner settings that are audited when they change (no secrets).</summary>
    public static Dictionary<string, object?> Snapshot(Partner p) => new()
    {
        ["name"] = p.Name,
        ["contactEmail"] = p.ContactEmail,
        ["webhookUrl"] = p.WebhookUrl,
        ["active"] = p.Active
    };

    /// <summary>The customer settings that are audited when they change (no secrets).</summary>
    public static Dictionary<string, object?> Snapshot(Customer c) => new()
    {
        ["name"] = c.Name,
        ["contactEmail"] = c.ContactEmail,
        ["webhookUrl"] = c.WebhookUrl,
        ["autoReceiptAcknowledgement"] = c.AutoReceiptAcknowledgement,
        ["active"] = c.Active
    };
}
