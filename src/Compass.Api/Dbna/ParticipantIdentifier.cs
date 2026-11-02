using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Compass.Api.Dbna;

/// <summary>
/// A DBNAlliance Participant (or service provider) identifier: a business identifier plus the
/// scheme it belongs to, e.g. <c>US:EIN::123456789</c> or <c>DUNS::028916588</c>.
/// See "Policy for Using Identifiers v1.2.1" sections 4.2 and 4.3.
/// </summary>
public sealed record ParticipantIdentifier
{
    public string Scheme { get; }
    public string Value { get; }

    private ParticipantIdentifier(string scheme, string value)
    {
        Scheme = scheme;
        Value = value;
    }

    /// <summary>
    /// Creates a normalized identifier. The scheme must be one of the schemes of Appendix A and is
    /// upper-cased; the value has every non-alphanumeric character removed (e.g. "12-3456789" → "123456789").
    /// </summary>
    public static ParticipantIdentifier Create(string scheme, string value)
    {
        if (!TryCreate(scheme, value, out var id, out var error))
            throw new ArgumentException(error);
        return id;
    }

    public static bool TryCreate(string? scheme, string? value,
        [NotNullWhen(true)] out ParticipantIdentifier? id, [NotNullWhen(false)] out string? error)
    {
        id = null;
        if (string.IsNullOrWhiteSpace(scheme)) { error = "Identifier scheme is required."; return false; }
        if (string.IsNullOrWhiteSpace(value)) { error = "Identifier value is required."; return false; }

        var normalizedScheme = scheme.Trim().ToUpperInvariant();
        if (!IdentifierSchemes.IsKnown(normalizedScheme))
        {
            error = $"'{scheme}' is not a DBNAlliance identifier scheme (see Policy for Using Identifiers, Appendix A). " +
                    "Examples: DUNS, GLN, LEI, US:EIN.";
            return false;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var c in value.Trim())
            if (c is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'))
                sb.Append(c);
        if (sb.Length == 0) { error = "Identifier value has no alphanumeric characters."; return false; }

        id = new ParticipantIdentifier(normalizedScheme, sb.ToString());
        error = null;
        return true;
    }

    /// <summary>Parses the <c>{scheme}::{value}</c> form (case-insensitive scheme).</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out ParticipantIdentifier? id,
        [NotNullWhen(false)] out string? error)
    {
        id = null;
        if (string.IsNullOrWhiteSpace(text)) { error = "Participant identifier is required."; return false; }
        var idx = text.IndexOf("::", StringComparison.Ordinal);
        if (idx <= 0 || idx + 2 >= text.Length)
        {
            error = $"'{text}' is not in the '{{scheme}}::{{value}}' format, e.g. 'US:EIN::123456789'.";
            return false;
        }
        return TryCreate(text[..idx], text[(idx + 2)..], out id, out error);
    }

    public static ParticipantIdentifier Parse(string text) =>
        TryParse(text, out var id, out var error) ? id : throw new FormatException(error);

    /// <summary>The <c>{scheme}::{value}</c> representation used in URLs, certificates and APIs.</summary>
    public override string ToString() => $"{Scheme}::{Value}";

    /// <summary>Case-insensitive equality, as identifiers and schemes are case-insensitive in DBNAlliance.</summary>
    public bool Equals(ParticipantIdentifier? other) =>
        other is not null &&
        string.Equals(Scheme, other.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() =>
        HashCode.Combine(Scheme.ToUpperInvariant(), Value.ToUpperInvariant());

    /// <summary>
    /// The SML DNS host label: base32(sha256(lower("{scheme}::{value}"))) without padding, lower-cased
    /// (Profile for SML v1.2, section 4.2).
    /// </summary>
    public string SmlHostLabel()
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(ToString().ToLowerInvariant()));
        return Base32.Encode(hash).TrimEnd('=').ToLowerInvariant();
    }

    /// <summary>The full SML DNS name in the given zone, e.g. <c>qcie7f...47a.sml.dbnalliance.com</c>.</summary>
    public string SmlDnsName(string smlZone) => $"{SmlHostLabel()}.{smlZone.TrimEnd('.')}";
}

/// <summary>RFC 4648 base32 (upper-case alphabet, with padding).</summary>
internal static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length + 4) / 5 * 8);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        while (sb.Length % 8 != 0) sb.Append('=');
        return sb.ToString();
    }
}

/// <summary>
/// The Business Identifier Schemes of Appendix A of the DBNAlliance Policy for Using Identifiers v1.2.1
/// (also published as CCI-schemes-V1.2.1.xlsx).
/// </summary>
public static class IdentifierSchemes
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "DUNS", "GLN", "LEI", "US:EIN", "US:SSN", "CN:USCC", "CN:TIN", "JP:IIN", "JP:SST", "DE:LWID",
        "DE:VAT", "GB:VAT", "IN:GSTIN", "FR:SIRENE", "FR:SIRET", "FR:VAT", "IT:CFI", "IT:VAT", "IT:CUUO",
        "CA:CBN", "KR:BRN", "KR:CRN", "KR:TIN", "BR:CNPJ", "AU:ABN", "ES:VAT", "MX:RFC", "ID:NIB", "ID:NPWP",
        "NL:KVK", "NL:OINO", "NL:VAT", "SA:TIN", "CH:UIDB", "CH:VAT", "TW:VAT", "TR:VAT", "PL:VAT",
        "SE:ORGNR", "SE:VAT", "BE:EN", "BE:VAT", "TH:TIN", "NG:TIN", "IE:VAT", "AT:GOV", "AT:KUR", "AT:VAT",
        "IL:ROC", "IL:TIN", "AR:CUIT", "NO:ORG", "NO:VAT", "EG:TIN", "ZA:CRN", "AE:TRN", "VN:EID", "VN:TIN",
        "MY:EIF", "DK:DIGST", "DK:ERST", "PH:TIN", "SG:UEN", "BD:EBIN", "CL:RUT", "CO:NIT", "RO:VAT",
        "FI:OVT", "FI:VAT", "CZ:VAT", "PT:VAT", "NZ:NZBN", "NZ:GST", "PE:RUC", "GR:VAT", "UA:EDRPOU",
        "UA:VAT", "KZ:BIN", "HU:VAT", "QA:CR", "DZ:TRN", "DZ:NIF", "KW:TIN", "MA:ICE", "SK:VAT", "KE:PIN",
        "EC:RUC", "DO:TIN", "LU:MAT", "LU:VAT", "GT:NIT", "OM:VATIN", "BG:VAT", "LK:TIN", "GH:TIN", "CI:TIN",
        "AO:TIN", "TZ:TIN", "UZ:TIN", "HR:VAT", "LT:LEC", "LT:VAT", "RS:VAT", "SI:VAT", "CR:CIN", "PA:PRP",
        "UY:RUT", "TM:TIN", "AZ:TIN", "CM:TIN", "JO:TIN", "UG:TIN", "TN:TIN", "BH:TIN", "BO:NIT", "LV:VAT",
        "EE:CC", "EE:VAT", "PY:RUC", "NP:TIN", "SN:TIN", "SV:NIT", "PG:TIN", "CY:VAT", "HN:RTN",
        "IS:VAT", "ZM:TIN", "TT:TIN", "BA:VAT", "BF:TIN", "BJ:TIN", "GE:TIN", "GA:TIN", "BW:TIN", "LA:TIN",
        "HT:TIN", "GN:TIN", "MT:VAT", "PS:TIN", "AL:VAT", "NE:TIN", "MZ:TIN", "BN:TIN", "MN:TIN", "JM:TIN",
        "MG:TIN", "AM:TIN", "MK:VAT", "MD:TIN", "NA:TIN", "TD:TIN", "GQ:TIN", "MW:TIN", "MU:TIN", "BS:TIN",
        "RW:TIN", "GY:TIN", "TG:TIN", "MR:TIN", "KG:TIN", "TJ:TIN", "MC:VAT", "LI:VAT", "ME:VAT", "MV:TIN",
        "BB:TIN", "FJ:TIN", "SZ:TIN", "SL:TIN", "DJ:TIN", "LR:TIN", "TL:TIN", "BI:TIN", "AD:VAT", "SR:TIN",
        "BT:TIN", "LS:TIN", "ER:TIN", "BZ:TIN", "GM:TIN", "LC:TIN", "CV:TIN", "SB:TIN", "SC:TIN", "GW:TIN",
        "SM:VAT", "AG:TIN", "KM:TIN", "GD:TIN", "KN:TIN", "VU:TIN", "VC:TIN", "WS:TIN", "DM:TIN", "ST:TIN",
        "TO:TIN", "FM:TIN", "PK:TIN", "MH:TIN", "KI:TIN", "PW:TIN", "NR:TIN", "TV:TIN", "VA:VAT"
    };

    public static IReadOnlyCollection<string> All => Known;

    public static bool IsKnown(string scheme) => Known.Contains(scheme);
}
