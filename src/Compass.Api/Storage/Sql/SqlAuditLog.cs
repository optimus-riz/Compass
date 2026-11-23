using Microsoft.EntityFrameworkCore;

namespace Compass.Api.Storage.Sql;

/// <summary>The audit log in the AuditLogs table. Only inserts and reads: entries are never updated or deleted.</summary>
public sealed class SqlAuditLog(IDbContextFactory<CompassDbContext> factory) : IAuditLog
{
    public bool IsEnabled => true;

    public async Task AddAsync(AuditEntry entry)
    {
        await using var db = await factory.CreateDbContextAsync();
        db.AuditLogs.Add(entry);
        await db.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAsync(AuditQuery q)
    {
        await using var db = await factory.CreateDbContextAsync();
        var query = db.AuditLogs.AsNoTracking();
        if (!string.IsNullOrEmpty(q.TargetType)) query = query.Where(a => a.TargetType == q.TargetType);
        if (!string.IsNullOrEmpty(q.TargetId)) query = query.Where(a => a.TargetId == q.TargetId);
        if (!string.IsNullOrEmpty(q.Action)) query = query.Where(a => a.Action == q.Action);
        if (!string.IsNullOrEmpty(q.ActorId)) query = query.Where(a => a.ActorId == q.ActorId);
        if (q.From is { } from) query = query.Where(a => a.At >= from);
        if (q.To is { } to) query = query.Where(a => a.At < to);
        if (q.BeforeId is { } before) query = query.Where(a => a.Id < before);
        // Ids increase with time, so this is newest first and gives stable pages with BeforeId.
        return await query.OrderByDescending(a => a.Id).Take(q.Limit).ToListAsync();
    }
}
