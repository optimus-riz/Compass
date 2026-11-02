using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Compass.Api.Configuration;
using Microsoft.Extensions.Options;

namespace Compass.Api.Discovery;

public sealed record NaptrRecord(ushort Order, ushort Preference, string Flags, string Service, string Regexp, string Replacement, uint Ttl);

public sealed class DnsLookupException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Minimal DNS client for NAPTR (type 35) queries, as .NET has no built-in NAPTR resolver.
/// Uses UDP with TCP fallback on truncation. Implements RFC 1035 / RFC 3403 message parsing.
/// </summary>
public sealed class DnsNaptrClient(IOptions<CompassOptions> options, ILogger<DnsNaptrClient> logger)
{
    private const ushort TypeNaptr = 35;
    private const ushort ClassIn = 1;

    /// <summary>Returns the NAPTR records of <paramref name="name"/>, or an empty list for NXDOMAIN.</summary>
    public async Task<IReadOnlyList<NaptrRecord>> QueryAsync(string name, CancellationToken ct)
    {
        var servers = GetServers();
        if (servers.Count == 0) throw new DnsLookupException("No DNS server configured or detected.");

        Exception? last = null;
        foreach (var server in servers)
        {
            try
            {
                return await QueryServerAsync(server, name, ct);
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException or DnsLookupException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "DNS query for {Name} at {Server} failed", name, server);
                last = ex;
            }
        }
        throw new DnsLookupException($"DNS NAPTR lookup of '{name}' failed: {last?.Message}", last);
    }

    private List<IPAddress> GetServers()
    {
        var configured = options.Value.Discovery.DnsServer;
        if (!string.IsNullOrWhiteSpace(configured))
            return [IPAddress.Parse(configured)];

        var list = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var dns in nic.GetIPProperties().DnsAddresses)
                    if (!list.Contains(dns) && (dns.AddressFamily == AddressFamily.InterNetwork || !dns.IsIPv6SiteLocal))
                        list.Add(dns);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not enumerate DNS servers from network interfaces");
        }

        // Linux containers: /etc/resolv.conf is the source of truth.
        if (list.Count == 0 && File.Exists("/etc/resolv.conf"))
        {
            foreach (var line in File.ReadAllLines("/etc/resolv.conf"))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0] == "nameserver" && IPAddress.TryParse(parts[1], out var ip) && !list.Contains(ip))
                    list.Add(ip);
            }
        }
        return list;
    }

    private async Task<IReadOnlyList<NaptrRecord>> QueryServerAsync(IPAddress server, string name, CancellationToken ct)
    {
        var id = (ushort)Random.Shared.Next(ushort.MaxValue);
        var query = BuildQuery(id, name);
        var timeout = TimeSpan.FromSeconds(options.Value.Discovery.DnsTimeoutSeconds);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        byte[] response;
        using (var udp = new UdpClient(server.AddressFamily))
        {
            await udp.SendAsync(query, new IPEndPoint(server, 53), cts.Token);
            while (true)
            {
                var result = await udp.ReceiveAsync(cts.Token);
                if (result.Buffer.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(result.Buffer) == id)
                {
                    response = result.Buffer;
                    break;
                }
            }
        }

        var truncated = (response[2] & 0x02) != 0;
        if (truncated)
        {
            using var tcp = new TcpClient(server.AddressFamily);
            await tcp.ConnectAsync(server, 53, cts.Token);
            await using var stream = tcp.GetStream();
            var prefix = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(prefix, (ushort)query.Length);
            await stream.WriteAsync(prefix, cts.Token);
            await stream.WriteAsync(query, cts.Token);
            await stream.ReadExactlyAsync(prefix, cts.Token);
            response = new byte[BinaryPrimitives.ReadUInt16BigEndian(prefix)];
            await stream.ReadExactlyAsync(response, cts.Token);
        }

        return ParseResponse(response, id);
    }

    internal static byte[] BuildQuery(ushort id, string name)
    {
        var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        header[2] = 0x01; // RD (recursion desired)
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], 1); // QDCOUNT
        ms.Write(header);
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63) throw new DnsLookupException($"Invalid DNS label in '{name}'.");
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(tail, TypeNaptr);
        BinaryPrimitives.WriteUInt16BigEndian(tail[2..], ClassIn);
        ms.Write(tail);
        return ms.ToArray();
    }

    internal static IReadOnlyList<NaptrRecord> ParseResponse(byte[] msg, ushort expectedId)
    {
        if (msg.Length < 12) throw new DnsLookupException("DNS response too short.");
        if (BinaryPrimitives.ReadUInt16BigEndian(msg) != expectedId) throw new DnsLookupException("DNS response id mismatch.");
        var rcode = msg[3] & 0x0F;
        if (rcode == 3) return []; // NXDOMAIN: participant not registered
        if (rcode != 0) throw new DnsLookupException($"DNS server returned RCODE {rcode}.");

        var qd = BinaryPrimitives.ReadUInt16BigEndian(msg.AsSpan(4));
        var an = BinaryPrimitives.ReadUInt16BigEndian(msg.AsSpan(6));
        var pos = 12;
        for (var i = 0; i < qd; i++) { SkipName(msg, ref pos); pos += 4; }

        var records = new List<NaptrRecord>();
        for (var i = 0; i < an; i++)
        {
            SkipName(msg, ref pos);
            var type = BinaryPrimitives.ReadUInt16BigEndian(msg.AsSpan(pos));
            var ttl = BinaryPrimitives.ReadUInt32BigEndian(msg.AsSpan(pos + 4));
            var rdLength = BinaryPrimitives.ReadUInt16BigEndian(msg.AsSpan(pos + 8));
            pos += 10;
            var rdEnd = pos + rdLength;
            if (rdEnd > msg.Length) throw new DnsLookupException("Malformed DNS response.");
            if (type == TypeNaptr)
            {
                var p = pos;
                var order = BinaryPrimitives.ReadUInt16BigEndian(msg.AsSpan(p));
                var pref = BinaryPrimitives.ReadUInt16BigEndian(msg.AsSpan(p + 2));
                p += 4;
                var flags = ReadCharString(msg, ref p);
                var service = ReadCharString(msg, ref p);
                var regexp = ReadCharString(msg, ref p);
                var replacement = ReadName(msg, ref p);
                records.Add(new NaptrRecord(order, pref, flags, service, regexp, replacement, ttl));
            }
            pos = rdEnd;
        }
        return records;
    }

    private static string ReadCharString(byte[] msg, ref int pos)
    {
        var len = msg[pos++];
        var s = Encoding.UTF8.GetString(msg, pos, len);
        pos += len;
        return s;
    }

    private static void SkipName(byte[] msg, ref int pos) => ReadName(msg, ref pos);

    private static string ReadName(byte[] msg, ref int pos)
    {
        var labels = new List<string>();
        var jumped = false;
        var p = pos;
        var guard = 0;
        while (true)
        {
            if (p >= msg.Length || ++guard > 128) throw new DnsLookupException("Malformed DNS name.");
            var len = msg[p];
            if (len == 0) { p++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                var ptr = ((len & 0x3F) << 8) | msg[p + 1];
                if (!jumped) pos = p + 2;
                jumped = true;
                p = ptr;
                continue;
            }
            labels.Add(Encoding.ASCII.GetString(msg, p + 1, len));
            p += len + 1;
        }
        if (!jumped) pos = p;
        return string.Join('.', labels);
    }
}
