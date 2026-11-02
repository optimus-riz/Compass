using System.Text.Json.Serialization;
using Compass.Api.Configuration;
using Compass.Api.Discovery;
using Compass.Api.Registration;
using Compass.Api.Security;
using Compass.Api.Services;
using Compass.Api.Storage;
using Compass.Api.Transport;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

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

// ---------- Core services ----------
builder.Services.AddSingleton<ICompassStore, JsonFileStore>();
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
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
    o.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "Compass.Api", Version = "v1" }));
#endif

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

#if COMPASS_OPENAPI
app.UseSwagger(o => o.RouteTemplate = "openapi/{documentName}.json"); // /openapi/v1.json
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
    docs = "/openapi/v1.json"
})).AllowAnonymous();

app.Run();

/// <summary>Exposed for integration tests (WebApplicationFactory).</summary>
public partial class Program;
