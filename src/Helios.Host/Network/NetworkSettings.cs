// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Helios.Host.Network;

/// <summary>How Helios treats connections that arrive over plain HTTP or through a reverse proxy. Saved in the data folder; changes apply at once.</summary>
public sealed class NetworkSettings
{
    /// <summary>Send plain-HTTP visits from other devices to the HTTPS address. A visit to localhost on this PC is never redirected.</summary>
    public bool RedirectToHttps { get; set; }

    /// <summary>Tell browsers to use only HTTPS for this address for the next six months. Hard to undo, so it is opt-in.</summary>
    public bool Hsts { get; set; }

    /// <summary>Addresses (or ranges such as 10.0.0.0/8) of reverse proxies Helios believes about who the visitor is and whether they used HTTPS.</summary>
    public List<string> TrustedProxies { get; set; } = [];

    /// <summary>True when the installed certificate was made by Helios's home network authority, so it renews itself.</summary>
    public bool HomeCertificateInUse { get; set; }

    /// <summary>The names and addresses the home network certificate covers.</summary>
    public List<string> HomeNames { get; set; } = [];
}

/// <summary>Reads and writes <see cref="NetworkSettings"/>. A copy is kept in memory so every request can check it without touching the disk.</summary>
public sealed class NetworkSettingsStore(string dataFolder)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private volatile NetworkSettings? _current;
    private volatile IReadOnlyList<ProxyRange> _proxies = [];

    private string Path => System.IO.Path.Combine(dataFolder, "network.json");

    public NetworkSettings Current => _current ?? Load();

    /// <summary>The trusted proxy ranges, already parsed.</summary>
    public IReadOnlyList<ProxyRange> Proxies
    {
        get
        {
            _ = Current;
            return _proxies;
        }
    }

    private NetworkSettings Load()
    {
        lock (_gate)
        {
            if (_current is { } existing) return existing;
            NetworkSettings loaded;
            try
            {
                loaded = File.Exists(Path) ? JsonSerializer.Deserialize<NetworkSettings>(File.ReadAllText(Path), Json) ?? new() : new();
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                loaded = new();
            }

            Apply(loaded);
            return loaded;
        }
    }

    public void Update(Action<NetworkSettings> change)
    {
        lock (_gate)
        {
            var settings = Current;
            var copy = new NetworkSettings { RedirectToHttps = settings.RedirectToHttps, Hsts = settings.Hsts, TrustedProxies = [.. settings.TrustedProxies], HomeCertificateInUse = settings.HomeCertificateInUse, HomeNames = [.. settings.HomeNames] };
            change(copy);
            Directory.CreateDirectory(dataFolder);
            File.WriteAllText(Path, JsonSerializer.Serialize(copy, Json));
            Apply(copy);
        }
    }

    private void Apply(NetworkSettings settings)
    {
        _proxies = [.. settings.TrustedProxies.Select(p => ProxyRange.TryParse(p, out var range) ? range : null).OfType<ProxyRange>()];
        _current = settings;
    }
}

/// <summary>One trusted proxy: an address, or a range written like 10.0.0.0/8.</summary>
public sealed record ProxyRange(IPAddress Address, int PrefixLength)
{
    public static bool TryParse(string? text, out ProxyRange range)
    {
        range = null!;
        var value = (text ?? "").Trim();
        if (value.Length == 0) return false;

        var slash = value.IndexOf('/');
        var addressText = slash < 0 ? value : value[..slash];
        if (!IPAddress.TryParse(addressText, out var address)) return false;
        address = Normalize(address);
        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = bits;
        if (slash >= 0 && (!int.TryParse(value[(slash + 1)..], out prefix) || prefix < 0 || prefix > bits)) return false;
        range = new ProxyRange(address, prefix);
        return true;
    }

    public bool Contains(IPAddress candidate)
    {
        candidate = Normalize(candidate);
        if (candidate.AddressFamily != Address.AddressFamily) return false;
        var a = Address.GetAddressBytes();
        var b = candidate.GetAddressBytes();
        var whole = PrefixLength / 8;
        for (var i = 0; i < whole; i++)
            if (a[i] != b[i]) return false;

        var rest = PrefixLength % 8;
        if (rest == 0) return true;
        var mask = (byte)(0xFF << (8 - rest));
        return (a[whole] & mask) == (b[whole] & mask);
    }

    /// <summary>An IPv4 address that arrives as an IPv6-mapped address is treated as the IPv4 address.</summary>
    public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>Checks a list the admin typed (separated by commas, spaces or lines). Returns an error in plain words, or null and the cleaned list.</summary>
    public static string? CheckList(string? input, out List<string> cleaned)
    {
        cleaned = [];
        foreach (var part in (input ?? "").Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryParse(part, out var range)) return $"\"{part}\" is not an IP address or a range such as 10.0.0.0/8.";
            if (range.PrefixLength == 0) return "A range that covers every address would let anyone pretend to be anyone. Enter your proxy's address.";
            cleaned.Add(part.Trim());
        }

        return cleaned.Count > 64 ? "That is more proxies than makes sense. Enter only the addresses of your reverse proxies." : null;
    }
}
