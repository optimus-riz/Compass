using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Xml;
using System.Xml.Linq;
using Compass.Api.Configuration;
using Compass.Api.Dbna;
using Microsoft.Extensions.Options;

namespace Compass.Api.Discovery;

public sealed record SmpServiceReference(string DocumentTypeScheme, string DocumentTypeId, IReadOnlyList<string> Processes);

public sealed record SmpCertificate(string TypeCode, string? Description, DateOnly? ActivationDate, DateOnly? ExpirationDate,
    X509Certificate2 Certificate)
{
    public bool IsCurrentlyValid(DateOnly today) =>
        (ActivationDate is null || ActivationDate <= today) && (ExpirationDate is null || ExpirationDate > today) &&
        Certificate.NotBefore <= DateTime.Now && Certificate.NotAfter > DateTime.Now;
}

public sealed record SmpEndpoint(string TransportProfileId, string AddressUri, string? Description, string? Contact,
    IReadOnlyList<SmpCertificate> Certificates);

public sealed record SmpServiceMetadata(
    string DocumentTypeId,
    IReadOnlyList<string> Processes,
    IReadOnlyList<SmpEndpoint> Endpoints,
    string? RedirectUri,
    bool SignatureValid,
    bool SignerTrusted,
    string? SignerSubject);

public sealed class SmpException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Client for OASIS SMP 2.0 as profiled by the DBNAlliance "Profile for SMP v1.0":
/// GET {smp}/bdxr-smp-2/{participant} and GET {smp}/bdxr-smp-2/{participant}/services/{doctype};
/// ServiceMetadata must carry a valid XML signature before any endpoint is used.
/// </summary>
public sealed class SmpClient
{
    public const string C14N11 = "http://www.w3.org/2006/12/xml-c14n11";

    private readonly HttpClient _http;
    private readonly CompassOptions _options;
    private readonly ILogger<SmpClient> _logger;
    private readonly X509Certificate2Collection _trustAnchors;

    static SmpClient()
    {
        // .NET's SignedXml does not ship Canonical XML 1.1, which OASIS SMP 2.0 uses. For documents
        // without xml:id / xml:base attributes (true for SMP resources) its output is identical to
        // Canonical XML 1.0, so we register the 1.0 implementation under the 1.1 algorithm URI.
        CryptoConfig.AddAlgorithm(typeof(XmlDsigC14N11Transform), C14N11);
    }

    public SmpClient(HttpClient http, IOptions<CompassOptions> options, ILogger<SmpClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
        _trustAnchors = [];
        foreach (var file in _options.Discovery.SmpTrustAnchorFiles)
        {
            try
            {
                _trustAnchors.Add(X509CertificateLoader.LoadCertificateFromFile(file));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not load SMP trust anchor {File}", file);
            }
        }
    }

    public static string EncodeIdentifier(string schemeAndValue) => Uri.EscapeDataString(schemeAndValue);

    public async Task<IReadOnlyList<SmpServiceReference>> GetServiceGroupAsync(string smpBaseUrl, ParticipantIdentifier participant,
        CancellationToken ct)
    {
        var url = $"{smpBaseUrl.TrimEnd('/')}/bdxr-smp-2/{EncodeIdentifier(participant.ToString())}";
        var doc = await GetXmlAsync(url, ct);
        if (doc is null) return [];
        XNamespace sg = Ns.SmpServiceGroup, sma = Ns.Sma, smb = Ns.Smb;
        var root = doc.DocumentElement is { } e ? XElement.Parse(e.OuterXml) : throw new SmpException("Empty ServiceGroup.");
        if (root.Name != sg + "ServiceGroup") throw new SmpException($"Unexpected ServiceGroup root {root.Name}.");

        var returned = root.Element(smb + "ParticipantID");
        if (returned is not null && ParticipantIdentifier.TryCreate(returned.Attribute("schemeID")?.Value, returned.Value, out var rid, out _)
            && !rid.Equals(participant))
            _logger.LogWarning("SMP returned participant {Returned} for query {Queried}", rid, participant);

        return root.Elements(sma + "ServiceReference").Select(r =>
        {
            var id = r.Element(smb + "ID");
            return new SmpServiceReference(
                id?.Attribute("schemeID")?.Value ?? DbnaConstants.DocIdSchemeQns,
                Collapse(id?.Value),
                r.Elements(sma + "Process").Select(p => Collapse(p.Element(smb + "ID")?.Value)).ToList());
        }).ToList();
    }

    public async Task<SmpServiceMetadata?> GetServiceMetadataAsync(string smpBaseUrl, ParticipantIdentifier participant,
        string documentTypeScheme, string documentTypeId, CancellationToken ct, bool redirected = false)
    {
        var url = $"{smpBaseUrl.TrimEnd('/')}/bdxr-smp-2/{EncodeIdentifier(participant.ToString())}" +
                  $"/services/{EncodeIdentifier($"{documentTypeScheme}::{documentTypeId}")}";
        var xml = await GetXmlAsync(url, ct);
        if (xml is null) return null;

        var (valid, trusted, subject) = VerifySignature(xml);
        if (!valid) throw new SmpException("The ServiceMetadata signature is invalid; endpoints must not be used.");
        if (!trusted && !_options.Discovery.AllowUntrustedSmpSigner)
            throw new SmpException($"The ServiceMetadata signer '{subject}' is not issued by a configured DBNAlliance CA.");

        XNamespace sm = Ns.SmpServiceMetadata, sma = Ns.Sma, smb = Ns.Smb;
        var root = XElement.Parse(xml.DocumentElement!.OuterXml);
        if (root.Name != sm + "ServiceMetadata") throw new SmpException($"Unexpected ServiceMetadata root {root.Name}.");
        var pm = root.Element(sma + "ProcessMetadata");

        var redirect = pm?.Element(sma + "Redirect")?.Element(smb + "PublisherURI")?.Value.Trim();
        if (!string.IsNullOrEmpty(redirect))
        {
            // SMP profile section 6: follow at most one redirect.
            if (redirected) throw new SmpException("SMP redirected more than once.");
            _logger.LogInformation("SMP redirect to {Redirect}", redirect);
            return await GetServiceMetadataAsync(redirect, participant, documentTypeScheme, documentTypeId, ct, redirected: true);
        }

        var endpoints = (pm?.Elements(sma + "Endpoint") ?? []).Select(ep => new SmpEndpoint(
            Collapse(ep.Element(smb + "TransportProfileID")?.Value),
            Collapse(ep.Element(smb + "AddressURI")?.Value),
            ep.Element(smb + "Description")?.Value.Trim(),
            ep.Element(smb + "Contact")?.Value.Trim(),
            ep.Elements(sma + "Certificate").Select(ParseCertificate).OfType<SmpCertificate>().ToList())).ToList();

        return new SmpServiceMetadata(
            Collapse(root.Element(smb + "ID")?.Value),
            (pm?.Elements(sma + "Process") ?? []).Select(p => Collapse(p.Element(smb + "ID")?.Value)).ToList(),
            endpoints, null, valid, trusted, subject);
    }

    private SmpCertificate? ParseCertificate(XElement c)
    {
        XNamespace smb = Ns.Smb;
        try
        {
            var raw = Convert.FromBase64String(string.Concat((c.Element(smb + "ContentBinaryObject")?.Value ?? "").Where(ch => !char.IsWhiteSpace(ch))));
            return new SmpCertificate(
                c.Element(smb + "TypeCode")?.Value.Trim() ?? "",
                c.Element(smb + "Description")?.Value.Trim(),
                ParseDate(c.Element(smb + "ActivationDate")?.Value),
                ParseDate(c.Element(smb + "ExpirationDate")?.Value),
                X509CertificateLoader.LoadCertificate(raw));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ignoring unparsable certificate in SMP endpoint");
            return null; // SMP profile: clients MUST ignore endpoints without a valid certificate
        }
    }

    private static DateOnly? ParseDate(string? s) =>
        s is not null && DateOnly.TryParse(s.Trim().TrimEnd('Z').Split('+')[0], out var d) ? d : null;

    private static string Collapse(string? s) => string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private async Task<XmlDocument?> GetXmlAsync(string url, CancellationToken ct)
    {
        _logger.LogDebug("SMP GET {Url}", url);
        using var response = await _http.GetAsync(url, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new SmpException($"SMP answered {(int)response.StatusCode}; HTTP redirects must not be followed (SMP profile 6).");
        if (!response.IsSuccessStatusCode)
            throw new SmpException($"SMP {url} answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        using var reader = XmlReader.Create(new MemoryStream(bytes),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        doc.Load(reader);
        return doc;
    }

    /// <summary>Verifies the enveloped XML signature and whether the signer chains to a trust anchor.</summary>
    internal (bool Valid, bool Trusted, string? Subject) VerifySignature(XmlDocument doc)
    {
        var sigNode = doc.GetElementsByTagName("Signature", Ns.XmlDsig).OfType<XmlElement>().FirstOrDefault();
        if (sigNode is null) return (false, false, null);

        var signed = new SignedXml(doc);
        signed.SafeCanonicalizationMethods.Add(C14N11);
        signed.LoadXml(sigNode);

        var cert = signed.KeyInfo.OfType<KeyInfoX509Data>().SelectMany(d => d.Certificates?.Cast<X509Certificate2>() ?? []).FirstOrDefault();
        if (cert is null) return (false, false, null);

        bool valid;
        try
        {
            valid = signed.CheckSignature(cert, verifySignatureOnly: true);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "SMP signature check failed");
            valid = false;
        }
        if (!valid) return (false, false, cert.Subject);

        var trusted = false;
        if (_trustAnchors.Count > 0)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(_trustAnchors);
            chain.ChainPolicy.ExtraStore.AddRange(_trustAnchors);
            chain.ChainPolicy.RevocationMode = _options.Discovery.CheckRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
            trusted = chain.Build(cert);
            if (!trusted)
                _logger.LogWarning("SMP signer {Subject} not trusted: {Status}", cert.Subject,
                    string.Join(", ", chain.ChainStatus.Select(s => s.StatusInformation.Trim())));
        }
        return (true, trusted, cert.Subject);
    }
}

/// <summary>Canonical XML 1.1 alias of the Canonical XML 1.0 transform (see <see cref="SmpClient"/>).</summary>
public sealed class XmlDsigC14N11Transform : XmlDsigC14NTransform
{
    public XmlDsigC14N11Transform() => Algorithm = SmpClient.C14N11;
}
