#if COMPASS_OPENAPI
using Compass.Api;
#endif
using System.Globalization;
using System.Text.Json.Serialization;
using Compass.Api.Configuration;
using Compass.Api.Discovery;
using Compass.Api.Registration;
using Compass.Api.Security;
using Compass.Api.Services;
using Compass.Api.Storage;
using Compass.Api.Storage.Sql;
using Compass.Api.Transport;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

// Compass formats and parses amounts, dates and identifiers with the invariant culture, whatever the
// server's regional settings (it used to run globalization-invariant; see Compass.Api.csproj).
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

// Command line tool instead of the web site: copy the JSON data files into SQL Server, then exit.
if (args.Length > 0 && args[0] == JsonImportCommand.Name)
    return await JsonImportCommand.RunAsync(args[1..]);

var builder = WebApplication.CreateBuilder(args);

// ---------- Configuration ----------
builder.Services.AddOptions<CompassOptions>()
    .Bind(builder.Configuration.GetSection(CompassOptions.Section))
    .Validate(o => !string.IsNullOrWhiteSpace(o.Security.AdminApiKey), "Compass:Security:AdminApiKey must be set.")
    .Validate(o => o.Environment != DbnaEnvironment.Production || o.Transport.Mode != TransportMode.Loopback,
        "Loopback transport cannot be used with the Production environment.")
    .Validate(o => o.Environment != DbnaEnvironment.Production || !o.Discovery.AllowUntrustedSmpSigner,
        "Compass:Discovery:AllowUntrustedSmpSigner must be false in Production.")
    .PostConfigure(o =>
    {
        // Defaults are applied here because configuration binding appends to pre-filled lists.
        if (o.Transport.RetrySchedule.Count == 0) o.Transport.RetrySchedule = [.. TransportOptions.DefaultRetrySchedule];
        if (o.Webhooks.RetrySchedule.Count == 0) o.Webhooks.RetrySchedule = [.. WebhookOptions.DefaultRetrySchedule];
        if (o.Registration.DocumentTypes.Count == 0) o.Registration.DocumentTypes = [.. RegistrationOptions.DefaultDocumentTypes];
    })
    .ValidateOnStart();

// ---------- Storage ----------
var storage = builder.Configuration.GetSection($"{CompassOptions.Section}:Storage").Get<StorageOptions>() ?? new StorageOptions();
if (storage.Provider == StorageProvider.SqlServer)
{
    var connectionString = builder.Configuration.GetConnectionString(StorageOptions.ConnectionStringName);
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException(
            $"Compass:Storage:Provider is SqlServer but ConnectionStrings:{StorageOptions.ConnectionStringName} is not set.");
    builder.Services.AddDbContextFactory<CompassDbContext>(o => o.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure()));
    builder.Services.AddSingleton<ICompassStore, SqlCompassStore>();
    builder.Services.AddSingleton<IAuditLog, SqlAuditLog>();
    // The background workers query every second; logging each SQL command would flood the log.
    // Failed commands are still logged (as errors).
    builder.Logging.AddFilter(DbLoggerCategory.Database.Command.Name, LogLevel.Warning);
}
else
{
    builder.Services.AddSingleton<ICompassStore, JsonFileStore>();
    builder.Services.AddSingleton<IAuditLog, NullAuditLog>(); // the audit log needs SQL Server
}

// ---------- Core services ----------
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<AuditTrail>();
builder.Services.AddScoped<OutboundService>();
builder.Services.AddScoped<InboundProcessor>();
builder.Services.AddScoped<WebhookService>();
builder.Services.AddScoped<DiscoveryService>();
builder.Services.AddSingleton<DnsNaptrClient>();

builder.Services.AddHttpClient<SmpClient>(c =>
    {
        c.Timeout = TimeSpan.FromSeconds(30);
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Compass-SMP-Client/1.0");
    })
    // SMP profile section 6: an SMP client MUST NOT follow HTTP 3xx redirects.
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

builder.Services.AddHttpClient(WebhookDispatcher.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

builder.Services.AddHttpClient<DbnaRegistrationClient>(DbnaRegistrationClient.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(DbnaRegistrationClient.CreateHandler);

// ---------- AS4 transport ----------
var transportMode = builder.Configuration.GetValue($"{CompassOptions.Section}:Transport:Mode", TransportMode.Loopback);
if (transportMode == TransportMode.Phase4Gateway)
{
    builder.Services.AddHttpClient<Phase4GatewayTransport>((sp, c) =>
        c.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<CompassOptions>>().Value.Transport.TimeoutSeconds));
    builder.Services.AddSingleton<IAccessPointTransport>(sp => sp.GetRequiredService<Phase4GatewayTransport>());
}
else
{
    builder.Services.AddSingleton<IAccessPointTransport, LoopbackTransport>();
}

// ---------- Background workers ----------
builder.Services.AddSingleton<OutboundDispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboundDispatcher>());
builder.Services.AddHostedService<WebhookDispatcher>();
builder.Services.AddHostedService<InboxFolderWatcher>();

// ---------- Web ----------
builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization();
builder.Services.AddControllers()
    .AddJsonOptions(o =>
    {
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();
#if COMPASS_OPENAPI
// API reference at /docs (/scalar redirects there). The full document (admin + gateway endpoints) exists only in Development.
builder.Services.AddCompassApiDocs(includeFull: builder.Environment.IsDevelopment());
#endif

var app = builder.Build();

if (storage.Provider == StorageProvider.SqlServer && storage.MigrateOnStartup)
{
    // Before the background workers start (they read the database as soon as the host runs).
    await using var db = await app.Services.GetRequiredService<IDbContextFactory<CompassDbContext>>().CreateDbContextAsync();
    await db.Database.MigrateAsync();
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

#if COMPASS_OPENAPI
app.MapCompassApiDocs(includeFull: app.Environment.IsDevelopment());
#endif
app.MapControllers();
app.MapHealthChecks("/health");
app.MapGet("/", (IOptions<CompassOptions> o, IAccessPointTransport t) => Results.Ok(new
{
    service = "Compass",
    description = "REST send/receive endpoint for the DBNAlliance e-invoicing network",
    environment = o.Value.Environment.ToString(),
    smlZone = o.Value.SmlZone,
    transport = t.Name,
#if COMPASS_OPENAPI
    docs = ApiDocs.PagePath,
    openApi = "/openapi/v1.json"
#else
    docs = (string?)null
#endif
})).AllowAnonymous().ExcludeFromDescription();

app.Run();
return 0;

/// <summary>Exposed for integration tests (WebApplicationFactory).</summary>
public partial class Program;
