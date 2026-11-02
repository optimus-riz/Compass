using System.Net.Http.Headers;
using System.Text.Json;
using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Microsoft.Extensions.Options;

namespace Compass.Api.Transport;

/// <summary>
/// Hands the XHE envelope to a phase4 AS4 gateway running the Compass bridge (see /gateway/phase4).
/// phase4 (https://github.com/phax/phase4) ships a DBNAlliance AS4 profile: it performs the SMP lookup,
/// validates the receiver AP certificate against the DBNAlliance CA, signs, encrypts, sends and checks
/// the signed receipt, then returns a JSON sending report.
/// </summary>
public sealed class Phase4GatewayTransport(HttpClient http, IOptions<CompassOptions> options, ILogger<Phase4GatewayTransport> logger)
    : IAccessPointTransport
{
    public string Name => "phase4";

    public bool RequiresDiscovery => true;

    public async Task<TransportResult> SendAsync(TransportRequest request, CancellationToken ct)
    {
        var o = options.Value.Transport;
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"{o.Phase4BaseUrl.TrimEnd('/')}{o.Phase4SendPath}");
        msg.Headers.Add("X-Token", o.Phase4Token ?? "");
        msg.Headers.Add("X-Compass-Message-Id", request.MessageId);
        msg.Headers.Add("X-Compass-Sender", request.Sender.ToString());
        msg.Headers.Add("X-Compass-Receiver", request.Receiver.ToString());
        msg.Headers.Add("X-Compass-DocType", $"{DbnaConstants.DocIdSchemeQns}::{request.DocumentTypeId}");
        msg.Headers.Add("X-Compass-Process", request.ProcessId);
        msg.Content = new ByteArrayContent(request.XheBytes);
        msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/xml") { CharSet = "utf-8" };

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(msg, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return TransportResult.Transient($"AS4 gateway unreachable: {ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return TransportResult.Fatal("AS4 gateway rejected the token (check Compass:Transport:Phase4Token).", body);
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                return TransportResult.Fatal($"AS4 gateway rejected the request: {Truncate(body)}", body);
            if (!response.IsSuccessStatusCode)
                return TransportResult.Transient($"AS4 gateway answered {(int)response.StatusCode}: {Truncate(body)}", body);

            return ParseReport(body);
        }
    }

    /// <summary>Interprets phase4's Phase4DBNAllianceSendingReport JSON.</summary>
    internal TransportResult ParseReport(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            var success = Bool(r, "overallSuccess") ?? Bool(r, "sendingSuccess") ?? false;
            var as4Id = Str(r, "as4MessageId");
            var endpoint = Str(r, "c3EndpointUrl");
            var c3 = Str(r, "c3CertSubjectCN");
            if (success) return TransportResult.Ok(as4Id, endpoint, c3, body);

            // An ebMS error signal from the receiving AP is a definitive rejection of this message.
            if (r.TryGetProperty("as4ResponseErrors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var text = string.Join("; ", errors.EnumerateArray().Select(e =>
                    $"{Str(e, "errorCode")} {Str(e, "shortDescription")} {Str(e, "errorDetails")}".Trim()));
                return new TransportResult(false, true, $"Receiving Access Point returned ebMS error(s): {text}", as4Id, endpoint, c3, body);
            }

            var exception = r.TryGetProperty("sendingException", out var ex) ? Str(ex, "message") ?? ex.ToString() : null;
            var result = Str(r, "sendingResult");
            var error = exception ?? (result is null ? "AS4 sending failed." : $"AS4 sending result: {result}");
            return new TransportResult(false, false, error, as4Id, endpoint, c3, body);
        }
        catch (JsonException)
        {
            logger.LogWarning("Unexpected AS4 gateway response: {Body}", Truncate(body));
            return TransportResult.Transient($"Unexpected AS4 gateway response: {Truncate(body)}", body);
        }
    }

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Truncate(string s) => s.Length > 500 ? s[..500] + "…" : s;
}
