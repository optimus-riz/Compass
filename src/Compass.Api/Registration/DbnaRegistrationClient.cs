using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Microsoft.Extensions.Options;

namespace Compass.Api.Registration;

public sealed record RegistrationResult(bool Success, int StatusCode, string Body);

/// <summary>
/// Client for the DBNAlliance SML/SMP registration API, authenticated with mutual TLS using the
/// Access Point certificate issued by DBNAlliance ("SML and SMP mTLS Registration API" quick start guide):
///   POST /register/sml, /register/sml/cancel, /register/smp, /register/smp/cancel.
/// Registering a customer makes it discoverable, i.e. able to RECEIVE documents over the network.
/// </summary>
public sealed class DbnaRegistrationClient(HttpClient http, IOptions<CompassOptions> options, ILogger<DbnaRegistrationClient> logger)
{
    public const string HttpClientName = "dbna-registration";

    /// <summary>Builds the mTLS handler from Compass:Registration:ClientCertificatePath.</summary>
    public static HttpMessageHandler CreateHandler(IServiceProvider sp)
    {
        var o = sp.GetRequiredService<IOptions<CompassOptions>>().Value.Registration;
        var handler = new HttpClientHandler();
        if (!string.IsNullOrWhiteSpace(o.ClientCertificatePath) && File.Exists(o.ClientCertificatePath))
        {
            handler.ClientCertificateOptions = ClientCertificateOption.Manual;
            handler.ClientCertificates.Add(X509CertificateLoader.LoadPkcs12FromFile(o.ClientCertificatePath, o.ClientCertificatePassword));
        }
        return handler;
    }

    private RegistrationOptions O => options.Value.Registration;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(O.ClientCertificatePath) && File.Exists(O.ClientCertificatePath)
                                && !string.IsNullOrWhiteSpace(O.SmpUrl);

    public Task<RegistrationResult> RegisterSmlAsync(ParticipantIdentifier participant, string companyName, string? companyEmail) =>
        PostAsync("/register/sml", new
        {
            participantId = participant.ToString(),
            smpUrl = O.SmpUrl,
            companyName,
            companyEmail = companyEmail ?? O.RequestorEmail,
            requestorName = O.RequestorName,
            requestorEmail = O.RequestorEmail
        });

    public Task<RegistrationResult> CancelSmlAsync(ParticipantIdentifier participant) =>
        PostAsync("/register/sml/cancel", new
        {
            participantId = participant.ToString(),
            requestorName = O.RequestorName,
            requestorEmail = O.RequestorEmail
        });

    public Task<RegistrationResult> RegisterSmpAsync(ParticipantIdentifier participant, string documentTypeId) =>
        PostAsync("/register/smp", new
        {
            participantId = participant.ToString(),
            documentType = $"{DbnaConstants.DocIdSchemeQns}::{documentTypeId}",
            url = options.Value.AccessPoint.As4EndpointUrl,
            contact = options.Value.AccessPoint.TechnicalContact,
            requestorName = O.RequestorName,
            requestorEmail = O.RequestorEmail,
            description = "DBNA Access Point (Compass)"
        });

    public Task<RegistrationResult> CancelSmpAsync(ParticipantIdentifier participant, string documentTypeId) =>
        PostAsync("/register/smp/cancel", new
        {
            participantId = participant.ToString(),
            documentType = $"{DbnaConstants.DocIdSchemeQns}::{documentTypeId}",
            url = options.Value.AccessPoint.As4EndpointUrl,
            contact = options.Value.AccessPoint.TechnicalContact,
            requestorName = O.RequestorName,
            requestorEmail = O.RequestorEmail
        });

    private async Task<RegistrationResult> PostAsync(string path, object body)
    {
        var url = $"{O.BaseUrl.TrimEnd('/')}{path}";
        try
        {
            using var response = await http.PostAsJsonAsync(url, body);
            var text = await response.Content.ReadAsStringAsync();
            logger.LogInformation("DBNA registration {Path} → {Status}", path, (int)response.StatusCode);
            return new RegistrationResult(response.IsSuccessStatusCode, (int)response.StatusCode, text);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "DBNA registration call {Path} failed", path);
            return new RegistrationResult(false, 0, ex.Message);
        }
    }
}
