using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Compass.Api.Storage.Sql;

/// <summary>
/// One-time move of the JSON data files (partners, customers, outbound, inbound, webhooks) into SQL Server.
/// <list type="bullet">
/// <item>Records are copied as they are: same IDs, API key hashes (existing keys keep working), dates and statuses.</item>
/// <item>The JSON files are only read, never changed, so switching back to the Json provider is always possible.</item>
/// <item>Safe to run again: records already in the database are skipped, never overwritten.</item>
/// <item>All or nothing: everything is written in one transaction; on any error nothing is written.</item>
/// <item>After writing, every imported record is read back from SQL Server and compared with the JSON file.</item>
/// </list>
/// Documents (UBL and XHE files, attachments) are not part of the import: they stay in "{DataDirectory}/documents".
/// </summary>
public sealed class JsonImporter(IDbContextFactory<CompassDbContext> factory, TextWriter output)
{
    /// <summary>Name given to a customer that was deleted in the JSON store but still has history.</summary>
    internal const string DeletedPlaceholderName = "(deleted before the move to SQL Server)";

    internal static readonly string[] DataFiles = ["partners.json", "customers.json", "outbound.json", "inbound.json", "webhooks.json"];

    public sealed record Counts(int InJson, int Imported, int AlreadyThere);

    public enum Outcome { Imported, DryRunOk, Failed, VerificationFailed }

    public sealed record Result(Outcome Outcome, Counts Customers, Counts Outbound, Counts Inbound, Counts Webhooks,
        int DeletedCustomersKept, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors, Counts Partners)
    {
        public bool Success => Outcome is Outcome.Imported or Outcome.DryRunOk;

        /// <summary>Records written (or, in a dry run, that would be written).</summary>
        public int Total => Partners.Imported + Customers.Imported + Outbound.Imported + Inbound.Imported + Webhooks.Imported;
    }

    /// <summary>What the import wrote, kept to verify it afterwards.</summary>
    private sealed record Written(Result Result, List<Partner> Partners, List<Customer> Customers, List<OutboundMessage> Outbound,
        List<InboundMessage> Inbound, List<WebhookDelivery> Webhooks);

    public async Task<Result> RunAsync(string sourceDirectory, bool dryRun)
    {
        var dir = Path.GetFullPath(sourceDirectory);
        output.WriteLine($"Reading JSON data from {dir}");
        if (!Directory.Exists(dir)) return Fail($"Folder not found: {dir}");
        if (!DataFiles.Any(f => File.Exists(Path.Combine(dir, f))))
            return Fail($"No Compass data files ({string.Join(", ", DataFiles)}) in {dir}.");

        List<Partner> partners; List<Customer> customers; List<OutboundMessage> outbound; List<InboundMessage> inbound; List<WebhookDelivery> webhooks;
        try
        {
            partners = Load<Partner>(dir, "partners.json");
            customers = Load<Customer>(dir, "customers.json");
            outbound = Load<OutboundMessage>(dir, "outbound.json");
            inbound = Load<InboundMessage>(dir, "inbound.json");
            webhooks = Load<WebhookDelivery>(dir, "webhooks.json");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return Fail($"Could not read the JSON files: {ex.Message}");
        }
        output.WriteLine($"Found {partners.Count} partners, {customers.Count} customers, {outbound.Count} outbound messages, {inbound.Count} inbound messages, " +
                         $"{webhooks.Count} webhook deliveries.");

        Written? written = null;
        await using (var db = await factory.CreateDbContextAsync())
        {
            // A user transaction must run inside the execution strategy when connection retries are enabled.
            // Each attempt starts again from fresh copies of the JSON data.
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync();
                written = await ImportAsync(db, Copy(partners), Copy(customers), Copy(outbound), Copy(inbound), Copy(webhooks), dryRun);
                if (written.Result.Outcome == Outcome.Imported && written.Result.Total > 0)
                {
                    db.AuditLogs.Add(ImportAuditEntry(written.Result, dir));
                    await db.SaveChangesAsync();
                }
                if (written.Result.Outcome == Outcome.Imported) await tx.CommitAsync();
                else await tx.RollbackAsync();
            });
        }

        var result = written!.Result;
        if (result.Outcome == Outcome.Imported)
        {
            var problems = await VerifyAsync(written);
            if (problems.Count > 0) result = result with { Outcome = Outcome.VerificationFailed, Errors = [.. result.Errors, .. problems] };
        }
        Report(result);
        return result;
    }

    /// <summary>The audit entry for an import, written in the same transaction as the data.</summary>
    private static AuditEntry ImportAuditEntry(Result r, string folder) => new()
    {
        ActorType = AuditActors.System,
        ActorId = JsonImportCommand.Name,
        Action = AuditActions.DataImported,
        TargetType = AuditTargets.Data,
        TargetId = "json",
        Details = JsonSerializer.Serialize(new
        {
            folder,
            runBy = $@"{Environment.UserDomainName}\{Environment.UserName}",
            machine = Environment.MachineName,
            partners = r.Partners.Imported,
            customers = r.Customers.Imported,
            outbound = r.Outbound.Imported,
            inbound = r.Inbound.Imported,
            webhooks = r.Webhooks.Imported,
            r.DeletedCustomersKept,
            warnings = r.Warnings.Count
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
    };

    private static async Task<Written> ImportAsync(CompassDbContext db, List<Partner> partners, List<Customer> customers, List<OutboundMessage> outbound,
        List<InboundMessage> inbound, List<WebhookDelivery> webhooks, bool dryRun)
    {
        var warnings = new List<string>();
        var errors = new List<string>();
        var now = DateTimeOffset.UtcNow;

        var dbPartners = await db.Partners.AsNoTracking().Select(p => new { p.Id, p.ApiKeyHash }).ToListAsync();
        var partnerIds = dbPartners.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var partnerKeyHashes = dbPartners.ToDictionary(p => p.ApiKeyHash, p => p.Id, StringComparer.Ordinal);
        var dbCustomers = await db.Customers.AsNoTracking()
            .Select(c => new { c.Id, c.ParticipantId, c.ApiKeyHash, c.DeletedAt }).ToListAsync();
        var customerIds = dbCustomers.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var liveParticipants = dbCustomers.Where(c => c.DeletedAt == null)
            .ToDictionary(c => c.ParticipantId, c => c.Id, StringComparer.OrdinalIgnoreCase);
        var keyHashes = dbCustomers.ToDictionary(c => c.ApiKeyHash, c => c.Id, StringComparer.Ordinal);
        var outboundIds = (await db.OutboundMessages.Select(m => m.Id).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        var inboundIds = (await db.InboundMessages.Select(m => m.Id).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        var webhookIds = (await db.WebhookDeliveries.Select(w => w.Id).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        var idempotencyKeys = (await db.OutboundMessages.Where(m => m.IdempotencyKey != null)
                .Select(m => new { m.CustomerId, m.IdempotencyKey }).ToListAsync())
            .Select(k => (k.CustomerId, Key: k.IdempotencyKey!)).ToHashSet();

        // ---- Partners (before customers, which refer to them) ----
        var newPartners = new List<Partner>();
        var partnersSkipped = 0;
        foreach (var p in partners)
        {
            if (partnerIds.Contains(p.Id)) { partnersSkipped++; continue; }
            if (partnerKeyHashes.TryGetValue(p.ApiKeyHash, out var sameKey))
            {
                errors.Add($"Partner {p.Id}: its key hash is already used by partner {sameKey}.");
                continue;
            }
            db.Partners.Add(p);
            partnerIds.Add(p.Id);
            partnerKeyHashes[p.ApiKeyHash] = p.Id;
            newPartners.Add(p);
        }

        // ---- Customers ----
        var newCustomers = new List<Customer>();
        var customersSkipped = 0;
        foreach (var c in customers)
        {
            if (customerIds.Contains(c.Id)) { customersSkipped++; continue; }
            if (c.PartnerId is { } partnerId && !partnerIds.Contains(partnerId))
            {
                warnings.Add($"Customer {c.Id}: its partner {partnerId} does not exist; it was imported as a customer the admin manages.");
                c.PartnerId = null;
            }
            if (liveParticipants.TryGetValue(c.ParticipantId, out var other))
            {
                errors.Add($"Customer {c.Id} ({c.ParticipantId}): the database already has another customer ({other}) with this Participant ID.");
                continue;
            }
            if (keyHashes.TryGetValue(c.ApiKeyHash, out var sameKey))
            {
                errors.Add($"Customer {c.Id}: its API key hash is already used by customer {sameKey}.");
                continue;
            }
            var row = new CustomerRow { Id = c.Id };
            SqlCompassStore.CopyFields(c, row);
            row.UpdatedAt = now;
            row.DocumentTypes = c.Registration.SmpDocumentTypes
                .Select((t, i) => new CustomerDocumentTypeRow { CustomerId = c.Id, Position = i, DocumentTypeId = t }).ToList();
            db.Customers.Add(row);
            customerIds.Add(c.Id);
            liveParticipants[c.ParticipantId] = c.Id;
            keyHashes[c.ApiKeyHash] = c.Id;
            newCustomers.Add(c);
        }

        // ---- Customers deleted in the JSON store that still have history ----
        // They become deleted rows, so their messages keep pointing at a customer (webhook deliveries need one).
        var kept = 0;
        var referenced = outbound.Select(m => (Id: m.CustomerId, Participant: m.SenderId, At: m.CreatedAt))
            .Concat(inbound.Select(m => (Id: m.CustomerId ?? "", Participant: m.ReceiverId, At: m.ReceivedAt)))
            .Concat(webhooks.Select(w => (Id: w.CustomerId ?? "", Participant: "", At: w.CreatedAt)))
            .Where(r => r.Id.Length > 0 && !customerIds.Contains(r.Id))
            .GroupBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
        foreach (var g in referenced)
        {
            var participant = g.Select(r => r.Participant).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "unknown";
            db.Customers.Add(new CustomerRow
            {
                Id = g.Key, Name = DeletedPlaceholderName, ParticipantId = participant,
                ApiKeyHash = "deleted:" + g.Key, ApiKeyPrefix = "", WebhookSecret = "", Active = false,
                CreatedAt = g.Min(r => r.At), UpdatedAt = now, DeletedAt = now
            });
            customerIds.Add(g.Key);
            kept++;
            warnings.Add($"Customer {g.Key} ({participant}) is no longer in customers.json but has messages; " +
                         "it was added as a deleted customer so that history stays linked.");
        }

        // ---- Outbound ----
        var newOutbound = new List<OutboundMessage>();
        var outboundSkipped = 0;
        foreach (var m in outbound)
        {
            if (outboundIds.Contains(m.Id)) { outboundSkipped++; continue; }
            if (m.XheHeaderId.Length > 450) { errors.Add($"Outbound {m.Id}: its XHE header ID is longer than 450 characters."); continue; }
            if (m.IdempotencyKey is { } key)
            {
                if (key.Length > OutboundMessage.MaxIdempotencyKeyLength)
                {
                    warnings.Add($"Outbound {m.Id}: its Idempotency-Key is longer than {OutboundMessage.MaxIdempotencyKeyLength} " +
                                 "characters and was left out (it only guards against sending the same request twice).");
                    m.IdempotencyKey = null;
                }
                else if (!idempotencyKeys.Add((m.CustomerId, key)))
                {
                    warnings.Add($"Outbound {m.Id}: its Idempotency-Key is already used by another message of the same customer and was left out.");
                    m.IdempotencyKey = null;
                }
            }
            db.OutboundMessages.Add(m);
            outboundIds.Add(m.Id);
            newOutbound.Add(m);
        }

        // ---- Inbound ----
        var newInbound = new List<InboundMessage>();
        var inboundSkipped = 0;
        foreach (var m in inbound)
        {
            if (inboundIds.Contains(m.Id)) { inboundSkipped++; continue; }
            if (m.XheHeaderId.Length > 450) { errors.Add($"Inbound {m.Id}: its XHE header ID is longer than 450 characters."); continue; }
            if (m.RelatedOutboundId is { } related && !outboundIds.Contains(related))
            {
                warnings.Add($"Inbound {m.Id}: refers to outbound message {related}, which does not exist; that link was left out.");
                m.RelatedOutboundId = null;
            }
            db.InboundMessages.Add(m);
            inboundIds.Add(m.Id);
            newInbound.Add(m);
        }

        // ---- Webhook deliveries ----
        var newWebhooks = new List<WebhookDelivery>();
        var webhooksSkipped = 0;
        foreach (var w in webhooks)
        {
            if (webhookIds.Contains(w.Id)) { webhooksSkipped++; continue; }
            if (w.PartnerId is { } wp && !partnerIds.Contains(wp))
            {
                errors.Add($"Webhook delivery {w.Id}: its partner {wp} is not in partners.json.");
                continue;
            }
            db.WebhookDeliveries.Add(w);
            webhookIds.Add(w.Id);
            newWebhooks.Add(w);
        }

        if (errors.Count == 0)
        {
            // Written even in a dry run (then rolled back), so the database itself checks every constraint.
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException ex) { errors.Add($"The database refused the data: {ex.InnerException?.Message ?? ex.Message}"); }
        }

        var outcome = errors.Count > 0 ? Outcome.Failed : dryRun ? Outcome.DryRunOk : Outcome.Imported;
        var result = new Result(outcome,
            new Counts(customers.Count, newCustomers.Count, customersSkipped),
            new Counts(outbound.Count, newOutbound.Count, outboundSkipped),
            new Counts(inbound.Count, newInbound.Count, inboundSkipped),
            new Counts(webhooks.Count, newWebhooks.Count, webhooksSkipped),
            kept, warnings, errors,
            new Counts(partners.Count, newPartners.Count, partnersSkipped));
        return new Written(result, newPartners, newCustomers, newOutbound, newInbound, newWebhooks);
    }

    /// <summary>Reads every imported record back from SQL Server and compares it, field by field, with what was imported.</summary>
    private async Task<List<string>> VerifyAsync(Written w)
    {
        var problems = new List<string>();
        await using var db = await factory.CreateDbContextAsync();

        var partners = await db.Partners.AsNoTracking().ToDictionaryAsync(p => p.Id);
        foreach (var p in w.Partners)
            if (!partners.TryGetValue(p.Id, out var stored) || !Same(p, stored))
                problems.Add($"Partner {p.Id} does not match the JSON file after the import.");

        var customers = await db.Customers.AsNoTracking().Include(c => c.DocumentTypes).ToDictionaryAsync(c => c.Id);
        foreach (var c in w.Customers)
            if (!customers.TryGetValue(c.Id, out var row) || row.DeletedAt is not null || !Same(c, SqlCompassStore.ToCustomer(row)))
                problems.Add($"Customer {c.Id} does not match the JSON file after the import.");

        var outbound = await db.OutboundMessages.AsNoTracking().ToDictionaryAsync(m => m.Id);
        foreach (var m in w.Outbound)
            if (!outbound.TryGetValue(m.Id, out var stored) || !Same(m, stored))
                problems.Add($"Outbound {m.Id} does not match the JSON file after the import.");

        var inbound = await db.InboundMessages.AsNoTracking().ToDictionaryAsync(m => m.Id);
        foreach (var m in w.Inbound)
            if (!inbound.TryGetValue(m.Id, out var stored) || !Same(m, stored))
                problems.Add($"Inbound {m.Id} does not match the JSON file after the import.");

        var webhooks = await db.WebhookDeliveries.AsNoTracking().ToDictionaryAsync(d => d.Id);
        foreach (var d in w.Webhooks)
            if (!webhooks.TryGetValue(d.Id, out var stored) || !Same(d, stored))
                problems.Add($"Webhook delivery {d.Id} does not match the JSON file after the import.");
        return problems;
    }

    private static bool Same<T>(T a, T b) =>
        JsonSerializer.Serialize(a, JsonFileStore.Json) == JsonSerializer.Serialize(b, JsonFileStore.Json);

    private static List<T> Load<T>(string dir, string file)
    {
        var path = Path.Combine(dir, file);
        return File.Exists(path) ? JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), JsonFileStore.Json) ?? [] : [];
    }

    private static List<T> Copy<T>(List<T> items) =>
        JsonSerializer.Deserialize<List<T>>(JsonSerializer.Serialize(items, JsonFileStore.Json), JsonFileStore.Json)!;

    private Result Fail(string error)
    {
        var none = new Counts(0, 0, 0);
        var result = new Result(Outcome.Failed, none, none, none, none, 0, [], [error], none);
        Report(result);
        return result;
    }

    private void Report(Result r)
    {
        output.WriteLine();
        if (r.Partners.InJson + r.Customers.InJson + r.Outbound.InJson + r.Inbound.InJson + r.Webhooks.InJson > 0)
        {
            output.WriteLine($"{"",-20}{"in JSON",10}{"imported",10}{"already there",15}");
            Line("Partners", r.Partners);
            Line("Customers", r.Customers);
            Line("Outbound messages", r.Outbound);
            Line("Inbound messages", r.Inbound);
            Line("Webhook deliveries", r.Webhooks);
            if (r.DeletedCustomersKept > 0) output.WriteLine($"Deleted customers kept for their history: {r.DeletedCustomersKept}");
            output.WriteLine();
        }
        foreach (var w in r.Warnings) output.WriteLine($"WARNING: {w}");
        foreach (var e in r.Errors) output.WriteLine($"ERROR: {e}");
        output.WriteLine(r.Outcome switch
        {
            Outcome.Imported => "Import completed and verified: every imported record was read back from SQL Server and matches the JSON files.",
            Outcome.DryRunOk => "Dry run OK: the data fits the database. Nothing was written; run again without --dry-run to import.",
            Outcome.VerificationFailed => "Import written, but the check afterwards found differences (listed above). Keep using the Json provider and report this.",
            _ => "Import FAILED. Nothing was written to the database."
        });

        void Line(string name, Counts c) => output.WriteLine($"{name,-20}{c.InJson,10}{c.Imported,10}{c.AlreadyThere,15}");
    }
}
