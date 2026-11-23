using Compass.Api.Dbna;

namespace Compass.Api.Configuration;

public enum DbnaEnvironment
{
    /// <summary>Pilot network, SML zone sml.dbnalliancepilot.net.</summary>
    Pilot,
    /// <summary>Test network, SML zone sml.dbnalliance.com.</summary>
    Test,
    /// <summary>Production network, SML zone sml.dbnalliance.net. Never use for testing.</summary>
    Production
}

public enum TransportMode
{
    /// <summary>
    /// Development only: messages to receivers hosted in this Compass instance are delivered
    /// straight to the local inbound pipeline; nothing leaves the process.
    /// </summary>
    Loopback,

    /// <summary>
    /// Production: messages are handed to an AS4 gateway (phase4 with the Compass bridge, see /gateway)
    /// which signs, encrypts and transmits them to the receiver's Access Point.
    /// </summary>
    Phase4Gateway
}

/// <summary>Root configuration section "Compass".</summary>
public sealed class CompassOptions
{
    public const string Section = "Compass";

    public DbnaEnvironment Environment { get; set; } = DbnaEnvironment.Pilot;

    /// <summary>Overrides the SML DNS zone derived from <see cref="Environment"/> (rarely needed).</summary>
    public string? SmlZoneOverride { get; set; }

    public string SmlZone => !string.IsNullOrWhiteSpace(SmlZoneOverride)
        ? SmlZoneOverride!
        : Environment switch
        {
            DbnaEnvironment.Production => DbnaConstants.SmlZoneProduction,
            DbnaEnvironment.Test => DbnaConstants.SmlZoneTest,
            _ => DbnaConstants.SmlZonePilot
        };

    /// <summary>
    /// Folder for stored documents (UBL, XHE envelopes and their attachments) and, with the Json
    /// storage provider, the JSON data files.
    /// </summary>
    public string DataDirectory { get; set; } = "data";

    public StorageOptions Storage { get; set; } = new();

    /// <summary>Publicly reachable base URL of this Compass instance (used in links and docs).</summary>
    public string? PublicBaseUrl { get; set; }

    public AccessPointOptions AccessPoint { get; set; } = new();
    public SecurityOptions Security { get; set; } = new();
    public TransportOptions Transport { get; set; } = new();
    public DiscoveryOptions Discovery { get; set; } = new();
    public InboundOptions Inbound { get; set; } = new();
    public WebhookOptions Webhooks { get; set; } = new();
    public RegistrationOptions Registration { get; set; } = new();
}

public enum StorageProvider
{
    /// <summary>JSON files in the data directory. Single instance; for development and tests.</summary>
    Json,

    /// <summary>
    /// SQL Server through Entity Framework Core, using the connection string "ConnectionStrings:Compass".
    /// Documents stay as files in the data directory.
    /// </summary>
    SqlServer
}

/// <summary>Section "Compass:Storage": where Compass keeps its data.</summary>
public sealed class StorageOptions
{
    public const string ConnectionStringName = "Compass";

    public StorageProvider Provider { get; set; } = StorageProvider.Json;

    /// <summary>
    /// SqlServer only: apply pending database migrations when Compass starts. Turn off when a DBA applies
    /// the migration script instead (dotnet ef migrations script --idempotent).
    /// </summary>
    public bool MigrateOnStartup { get; set; } = true;
}

/// <summary>Who we are on the network: the Access Point (Corner 2 / Corner 3) operated with Compass.</summary>
public sealed class AccessPointOptions
{
    /// <summary>
    /// The business identifier of the Access Point service provider ("Service Provider Identifier",
    /// Policy for Using Identifiers section 7), e.g. "US:EIN::123456789". Used as the XHE party in
    /// Message Level Responses sent between Access Points.
    /// </summary>
    public string? ServiceProviderId { get; set; }

    /// <summary>Technical contact published in the SMP endpoint (email or phone).</summary>
    public string? TechnicalContact { get; set; }

    /// <summary>The public AS4 endpoint URL of the AS4 gateway (what goes into the SMP AddressURI).</summary>
    public string? As4EndpointUrl { get; set; }
}

public sealed class SecurityOptions
{
    /// <summary>Key for the /api/v1/admin endpoints (header X-Admin-Key). Required.</summary>
    public string? AdminApiKey { get; set; }

    /// <summary>Shared secret the AS4 gateway sends with inbound documents (header X-Gateway-Token).</summary>
    public string? GatewayToken { get; set; }
}

public sealed class TransportOptions
{
    public TransportMode Mode { get; set; } = TransportMode.Loopback;

    /// <summary>Base URL of the phase4 gateway, e.g. http://as4-gateway:8080.</summary>
    public string Phase4BaseUrl { get; set; } = "http://localhost:8080";

    /// <summary>Path of the Compass bridge send servlet inside the gateway.</summary>
    public string Phase4SendPath { get; set; } = "/compass/send";

    /// <summary>Token expected by the gateway (header X-Token).</summary>
    public string? Phase4Token { get; set; }

    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Delays between delivery attempts. The AS4 profile (4.2.3) requires at least 5 retries over
    /// 6 hours, at least 15 seconds apart, and no retrying beyond 12 hours.
    /// </summary>
    public List<TimeSpan> RetrySchedule { get; set; } = [];

    public static readonly TimeSpan[] DefaultRetrySchedule =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3)
    ];

    public TimeSpan MaxRetryWindow { get; set; } = TimeSpan.FromHours(12);
}

public sealed class DiscoveryOptions
{
    /// <summary>Optional DNS server (IP) for NAPTR lookups; system resolvers are used when empty.</summary>
    public string? DnsServer { get; set; }

    public int DnsTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// PEM/CER files of the DBNAlliance CA certificates that issue SMP certificates. Provided by
    /// DBNAlliance at onboarding. Without them SMP signatures are verified mathematically but the
    /// signer cannot be trusted, which is refused in Production.
    /// </summary>
    public List<string> SmpTrustAnchorFiles { get; set; } = [];

    /// <summary>Check revocation of SMP certificates (recommended in Production).</summary>
    public bool CheckRevocation { get; set; }

    /// <summary>Allow SMP responses whose signer is not chained to a trust anchor (never in Production).</summary>
    public bool AllowUntrustedSmpSigner { get; set; } = true;

    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromHours(1);
}

public sealed class InboundOptions
{
    /// <summary>
    /// Optional folder that is polled for *.xhe files (e.g. the storage folder of a stock phase4
    /// server). Processed files are moved to a "processed" sub-folder.
    /// </summary>
    public string? WatchFolder { get; set; }

    public int WatchIntervalSeconds { get; set; } = 10;

    /// <summary>Send a DBNAlliance Receipt Acknowledgement back to the sender after delivery.</summary>
    public bool AutoReceiptAcknowledgement { get; set; }
}

public sealed class WebhookOptions
{
    public int TimeoutSeconds { get; set; } = 30;

    public List<TimeSpan> RetrySchedule { get; set; } = [];

    public static readonly TimeSpan[] DefaultRetrySchedule =
    [
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(3), TimeSpan.FromHours(6)
    ];

    /// <summary>Include the original UBL XML (base64) in invoice.received events.</summary>
    public bool IncludeUblInPayload { get; set; } = true;
}

/// <summary>DBNAlliance SML/SMP registration API (mTLS), see "SML and SMP mTLS Registration API.pdf".</summary>
public sealed class RegistrationOptions
{
    public string BaseUrl { get; set; } = "https://api-dbna.docstudio.com";

    /// <summary>PKCS#12 file with the Access Point certificate + private key issued by DBNAlliance.</summary>
    public string? ClientCertificatePath { get; set; }

    public string? ClientCertificatePassword { get; set; }

    /// <summary>Base URL of the SMP that will hold your customers' records (the "smpUrl" of SML records).</summary>
    public string? SmpUrl { get; set; }

    public string? RequestorName { get; set; }
    public string? RequestorEmail { get; set; }

    /// <summary>Document types registered for every customer (defaults below when empty).</summary>
    public List<string> DocumentTypes { get; set; } = [];

    /// <summary>The responses are registered in both spellings so senders find them whichever one they use.</summary>
    public static readonly string[] DefaultDocumentTypes =
    [
        DbnaConstants.DocTypeCoreInvoice,
        DbnaConstants.DocTypeCoreCreditNote,
        DbnaConstants.DocTypeReceiptAcknowledgement,
        DbnaConstants.DocTypeReceiptAcknowledgementAlt,
        DbnaConstants.DocTypeMessageLevelResponse,
        DbnaConstants.DocTypeMessageLevelResponseAlt
    ];
}
