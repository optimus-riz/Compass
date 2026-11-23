using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Compass.Api.Storage.Sql;

/// <summary>
/// The Compass SQL Server database. Messages and webhook deliveries map straight from the domain entities;
/// customers map through <see cref="CustomerRow"/> because their registration state is a nested object
/// with a list of document types.
/// </summary>
public sealed class CompassDbContext(DbContextOptions<CompassDbContext> options) : DbContext(options)
{
    /// <summary>Exact, case-sensitive comparison, as the JSON store compares IDs, key hashes and header IDs.</summary>
    internal const string ExactCollation = "Latin1_General_100_BIN2";

    /// <summary>Case-insensitive comparison: DBNAlliance participant identifiers are case-insensitive.</summary>
    internal const string IgnoreCaseCollation = "Latin1_General_100_CI_AS";

    public DbSet<Partner> Partners => Set<Partner>();
    public DbSet<CustomerRow> Customers => Set<CustomerRow>();
    public DbSet<CustomerDocumentTypeRow> CustomerDocumentTypes => Set<CustomerDocumentTypeRow>();
    public DbSet<OutboundMessage> OutboundMessages => Set<OutboundMessage>();
    public DbSet<InboundMessage> InboundMessages => Set<InboundMessage>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<AuditEntry> AuditLogs => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Partner>(e =>
        {
            e.ToTable("Partners");
            e.HasKey(p => p.Id);
            Id(e.Property(p => p.Id));
            e.Property(p => p.Name).IsRequired();
            e.Property(p => p.ApiKeyHash).HasMaxLength(128).IsUnicode(false).UseCollation(ExactCollation).IsRequired();
            e.Property(p => p.ApiKeyPrefix).HasMaxLength(64).IsRequired();
            e.Property(p => p.WebhookSecret).HasMaxLength(128).IsUnicode(false).IsRequired();
            e.HasIndex(p => p.ApiKeyHash).IsUnique();
            e.HasIndex(p => p.CreatedAt);
        });

        b.Entity<CustomerRow>(e =>
        {
            e.ToTable("Customers");
            e.HasKey(c => c.Id);
            Id(e.Property(c => c.Id));
            Id(e.Property(c => c.PartnerId));
            e.Property(c => c.Name).IsRequired();
            e.Property(c => c.ParticipantId).HasMaxLength(256).UseCollation(IgnoreCaseCollation).IsRequired();
            e.Property(c => c.ApiKeyHash).HasMaxLength(128).IsUnicode(false).UseCollation(ExactCollation).IsRequired();
            e.Property(c => c.ApiKeyPrefix).HasMaxLength(64).IsRequired();
            e.Property(c => c.WebhookSecret).HasMaxLength(128).IsUnicode(false).IsRequired();

            e.HasIndex(c => c.ApiKeyHash).IsUnique();
            // One live customer per participant; a deleted customer's participant can be onboarded again.
            e.HasIndex(c => c.ParticipantId).IsUnique().HasFilter("[DeletedAt] IS NULL");
            e.HasIndex(c => c.CreatedAt);
            e.HasIndex(c => new { c.PartnerId, c.CreatedAt });

            e.HasOne<Partner>().WithMany().HasForeignKey(c => c.PartnerId).OnDelete(DeleteBehavior.NoAction);
            e.HasMany(c => c.DocumentTypes).WithOne().HasForeignKey(d => d.CustomerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CustomerDocumentTypeRow>(e =>
        {
            e.ToTable("CustomerDocumentTypes");
            e.HasKey(d => new { d.CustomerId, d.Position });
            Id(e.Property(d => d.CustomerId));
            e.Property(d => d.DocumentTypeId).IsRequired();
        });

        b.Entity<OutboundMessage>(e =>
        {
            e.ToTable("OutboundMessages");
            e.HasKey(m => m.Id);
            Id(e.Property(m => m.Id));
            // "" for documents the Access Point sends itself (Message Level Responses), so not a foreign key.
            Id(e.Property(m => m.CustomerId)).IsRequired();
            e.Property(m => m.Kind).HasMaxLength(64).IsRequired();
            e.Property(m => m.SenderId).UseCollation(IgnoreCaseCollation).IsRequired();
            e.Property(m => m.ReceiverId).IsRequired();
            e.Property(m => m.DocumentTypeId).IsRequired();
            e.Property(m => m.ProcessId).IsRequired();
            e.Property(m => m.XheHeaderId).HasMaxLength(450).UseCollation(ExactCollation).IsRequired();
            e.Property(m => m.IdempotencyKey).HasMaxLength(OutboundMessage.MaxIdempotencyKeyLength).UseCollation(ExactCollation);
            e.Property(m => m.Status).HasConversion<string>().HasMaxLength(32);

            // InReplyTo is an inbound message ID or, for an MLR about a message that was never stored, its AS4
            // message ID, so it is a plain column (no foreign key, no length limit).

            e.HasIndex(m => new { m.Status, m.NextAttemptAt });
            e.HasIndex(m => new { m.CustomerId, m.CreatedAt });
            e.HasIndex(m => m.CreatedAt);
            e.HasIndex(m => m.XheHeaderId);
            e.HasIndex(m => new { m.CustomerId, m.IdempotencyKey }).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
        });

        b.Entity<InboundMessage>(e =>
        {
            e.ToTable("InboundMessages");
            e.HasKey(m => m.Id);
            Id(e.Property(m => m.Id));
            // Null when the receiver is not a customer; may be inherited from an Access Point message (""),
            // so it is indexed but not a foreign key.
            Id(e.Property(m => m.CustomerId));
            Id(e.Property(m => m.RelatedOutboundId));
            e.Property(m => m.Kind).HasMaxLength(64).IsRequired();
            // Values below come from other Access Points, so they are not length-limited (no truncation errors).
            e.Property(m => m.SenderId).UseCollation(IgnoreCaseCollation).IsRequired();
            e.Property(m => m.ReceiverId).IsRequired();
            e.Property(m => m.XheHeaderId).HasMaxLength(450).UseCollation(ExactCollation).IsRequired();
            e.Property(m => m.Status).HasConversion<string>().HasMaxLength(32);

            e.HasOne<OutboundMessage>().WithMany().HasForeignKey(m => m.RelatedOutboundId).OnDelete(DeleteBehavior.NoAction);

            e.HasIndex(m => new { m.CustomerId, m.ReceivedAt });
            e.HasIndex(m => m.ReceivedAt);
            e.HasIndex(m => m.XheHeaderId);
        });

        b.Entity<WebhookDelivery>(e =>
        {
            e.ToTable("WebhookDeliveries");
            e.HasKey(w => w.Id);
            Id(e.Property(w => w.Id));
            // Null only for a partner's webhook.test event (it is about no customer).
            Id(e.Property(w => w.CustomerId));
            Id(e.Property(w => w.PartnerId));
            e.Property(w => w.EventType).HasMaxLength(100).IsRequired();
            e.Property(w => w.Payload).IsRequired();
            e.Property(w => w.Status).HasConversion<string>().HasMaxLength(32);

            e.HasOne<CustomerRow>().WithMany().HasForeignKey(w => w.CustomerId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<Partner>().WithMany().HasForeignKey(w => w.PartnerId).OnDelete(DeleteBehavior.NoAction);

            e.HasIndex(w => new { w.Status, w.NextAttemptAt });
            e.HasIndex(w => new { w.CustomerId, w.CreatedAt });
            e.HasIndex(w => new { w.PartnerId, w.CreatedAt });
        });

        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("AuditLogs");
            e.HasKey(a => a.Id);
            e.Property(a => a.Id).UseIdentityColumn();
            e.Property(a => a.ActorType).HasMaxLength(16).IsUnicode(false).IsRequired();
            e.Property(a => a.ActorId).HasMaxLength(64).IsUnicode(false).UseCollation(ExactCollation).IsRequired();
            e.Property(a => a.Action).HasMaxLength(64).IsUnicode(false).IsRequired();
            e.Property(a => a.TargetType).HasMaxLength(32).IsUnicode(false).IsRequired();
            Id(e.Property(a => a.TargetId)).IsRequired();
            e.Property(a => a.IpAddress).HasMaxLength(45).IsUnicode(false); // IPv6 text is at most 45 characters

            // Not foreign keys: the log must outlive what it describes and never block a change.
            e.HasIndex(a => new { a.TargetType, a.TargetId });
            e.HasIndex(a => a.At);
        });
    }

    /// <summary>Compass IDs (cus_…, out_…, in_…, evt_…): ASCII, compared exactly.</summary>
    private static PropertyBuilder<T> Id<T>(PropertyBuilder<T> p) =>
        p.HasMaxLength(64).IsUnicode(false).UseCollation(ExactCollation);
}

/// <summary>A customer as stored in SQL Server.</summary>
public sealed class CustomerRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ParticipantId { get; set; } = "";
    public string? ContactEmail { get; set; }
    public string? PartnerId { get; set; }
    public string ApiKeyHash { get; set; } = "";
    public string ApiKeyPrefix { get; set; } = "";
    public string? WebhookUrl { get; set; }
    public string WebhookSecret { get; set; } = "";
    public bool? AutoReceiptAcknowledgement { get; set; }
    public bool Active { get; set; }
    public bool SmlRegistered { get; set; }
    public DateTimeOffset? RegLastAttemptAt { get; set; }
    public string? RegLastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Set when the customer is deleted: the row and its history stay, the customer is gone from the API.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    public List<CustomerDocumentTypeRow> DocumentTypes { get; set; } = [];
}

/// <summary>A document type the customer is registered for in the SMP, in the customer's list order.</summary>
public sealed class CustomerDocumentTypeRow
{
    public string CustomerId { get; set; } = "";
    public int Position { get; set; }
    public string DocumentTypeId { get; set; } = "";
}

/// <summary>
/// Used only by "dotnet ef" (migrations). Set COMPASS_DESIGN_CONNECTION to point the tools at a database;
/// adding a migration does not need one.
/// </summary>
internal sealed class CompassDbContextDesignTimeFactory : IDesignTimeDbContextFactory<CompassDbContext>
{
    public CompassDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CompassDbContext>()
            .UseSqlServer(Environment.GetEnvironmentVariable("COMPASS_DESIGN_CONNECTION")
                          ?? "Server=.;Database=CompassDesign;Trusted_Connection=True;TrustServerCertificate=True")
            .Options);
}
