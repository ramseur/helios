// SPDX-License-Identifier: BUSL-1.1
using Helios.Data;
using Helios.Domain;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Library;

/// <summary>An inclusive range of ports, such as 5200-5219.</summary>
public sealed record PortRange(int Start, int End)
{
    public const int LowestPort = 1024;
    public const int HighestPort = 65535;
    public const int MostPorts = 500;

    public int Count => End - Start + 1;
    public bool Contains(int port) => port >= Start && port <= End;
    public int PortFor(int slot) => Start + slot;
    public bool Overlaps(PortRange other) => Start <= other.End && other.Start <= End;
    public override string ToString() => Start == End ? Start.ToString() : $"{Start}-{End}";

    /// <summary>Reads "5200-5219" or "5200". Blank is fine and means no range (<paramref name="range"/> null). Otherwise an error in plain words is returned.</summary>
    public static bool TryParse(string? text, string what, out PortRange? range, out string? error)
    {
        range = null; error = null;
        if (string.IsNullOrWhiteSpace(text)) return true;

        var parts = text.Trim().Split('-', 2, StringSplitOptions.TrimEntries);
        if (!int.TryParse(parts[0], out var start) || (parts.Length == 2 && !int.TryParse(parts[1], out _)))
        { error = $"{what}: type a range like 5200-5219, or leave it empty."; return false; }
        var end = parts.Length == 2 ? int.Parse(parts[1]) : start;

        if (start < LowestPort || end > HighestPort) { error = $"{what}: ports must be between {LowestPort} and {HighestPort}."; return false; }
        if (end < start) { error = $"{what}: the first port must not be after the last."; return false; }
        if (end - start + 1 > MostPorts) { error = $"{what}: at most {MostPorts} ports."; return false; }
        range = new PortRange(start, end);
        return true;
    }
}

/// <summary>
/// The ports for apps: one range for plain HTTP and one for HTTPS (either may be empty). Each app gets its own port from the range, so each app is its own
/// browser origin and keeps its own saves. <b>Helios opens the HTTP range itself when it starts</b> (skipping any port something else already uses), on the same
/// address it listens on; for HTTPS the admin arranges a proxy and Helios takes their word for it. With the range switched off, every app is served from
/// one address and shares browser storage.
/// </summary>
public sealed record AppPortRanges(PortRange? Http, PortRange? Https)
{
    public static readonly AppPortRanges None = new(null, null);
    public bool Enabled => Http is not null || Https is not null;
    public PortRange? For(bool https) => https ? Https : Http;
}

/// <summary>The HTTP range Helios actually opened when it started (it cannot change while running).</summary>
public sealed record ListeningAppPorts(PortRange? Http);

public sealed record AppPortSaveResult(bool Saved, string? Error);

/// <summary>The HTTP range used until an admin saves their own (even an empty one). <c>Helios:DefaultAppPorts</c> sets it; "none" turns it off.</summary>
public sealed record AppPortDefaults(PortRange? Http, PortRange? Https = null)
{
    public const string Standard = "5200-5219";
    /// <summary>The HTTPS app ports, which Helios secures itself with the installed certificate (opened only while one is installed).</summary>
    public const string HttpsStandard = "6200-6219";
    public static readonly AppPortDefaults Off = new((PortRange?)null, null);

    /// <summary>The defaults from <c>Helios:DefaultAppPorts</c> and <c>Helios:DefaultHttpsAppPorts</c>; "none" turns one off, and turning the HTTP range off turns the HTTPS default off too.</summary>
    public static AppPortDefaults From(string? setting, string? httpsSetting = null)
    {
        var http = FromHttp(setting);
        if (http.Http is null && httpsSetting is null) return Off;
        httpsSetting ??= HttpsStandard;
        var https = httpsSetting.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? null
            : PortRange.TryParse(httpsSetting, "Helios:DefaultHttpsAppPorts", out var r, out _) ? r : PortRange.TryParse(HttpsStandard, "", out var standard, out _) ? standard : null;
        return http with { Https = https };
    }

    private static AppPortDefaults FromHttp(string? setting)
    {
        if (setting is null) setting = Standard;
        if (setting.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return Off;
        return PortRange.TryParse(setting, "Helios:DefaultAppPorts", out var range, out _) ? new AppPortDefaults(range) : new AppPortDefaults(PortRange.TryParse(Standard, "", out var standard, out _) ? standard : null);
    }
}

/// <summary>Asks whether anything is listening on a port. Helios doesn't open app ports, so this is how it tells an admin (and a person opening an app) that one isn't set up.</summary>
public interface IPortProbe
{
    Task<bool> IsListeningAsync(string host, int port, CancellationToken ct);
}

/// <summary>
/// Tries a plain TCP connection from this computer. It shows a port is open here; it cannot show that a firewall lets other devices in, or that a proxy
/// in front of Helios is set up, because the connection never leaves this computer.
/// </summary>
public sealed class TcpPortProbe : IPortProbe
{
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(800);

    public async Task<bool> IsListeningAsync(string host, int port, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Wait);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, limit.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return false;
        }
    }

    /// <summary>Checks every port in the range (a few dozen at a time) and returns the ones with something listening.</summary>
    public static async Task<HashSet<int>> OpenPortsAsync(IPortProbe probe, string host, PortRange range, CancellationToken ct)
    {
        var open = new HashSet<int>();
        using var gate = new SemaphoreSlim(64);
        var checks = Enumerable.Range(range.Start, range.Count).Select(async port =>
        {
            await gate.WaitAsync(ct);
            try { if (await probe.IsListeningAsync(host, port, ct)) lock (open) open.Add(port); }
            finally { gate.Release(); }
        });
        await Task.WhenAll(checks);
        return open;
    }

    /// <summary>"5200-5203, 5210" for a set of ports.</summary>
    public static string Describe(IEnumerable<int> ports)
    {
        var sorted = ports.Order().ToList();
        var parts = new List<string>();
        for (var i = 0; i < sorted.Count;)
        {
            var j = i;
            while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1) j++;
            parts.Add(i == j ? sorted[i].ToString() : sorted[i] + "-" + sorted[j]);
            i = j + 1;
        }
        return string.Join(", ", parts);
    }
}

/// <summary>Holds the saved ranges for a few seconds so ordinary page requests don't each read the database; saving clears it.</summary>
public sealed class AppPortCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    // One immutable object per value, swapped in a single step, so a request never sees new ranges with an old time.
    private sealed record Entry(AppPortRanges Ranges, DateTimeOffset At);
    private volatile Entry? _value;

    public AppPortRanges? Get(DateTimeOffset now) => _value is { } v && now - v.At < Lifetime ? v.Ranges : null;
    public void Set(AppPortRanges ranges, DateTimeOffset now) => _value = new Entry(ranges, now);
    public void Clear() => _value = null;
}

/// <summary>Reads and saves the admin's app port ranges, and keeps each app on the same slot (the same port, so the same origin and saves) from the first time it opens.</summary>
public sealed class AppPortSettings(HeliosDbContext db, AppPortCache cache, TimeProvider clock, AppPortDefaults defaults)
{
    private const string HttpKey = "apps.ports.http";
    private const string HttpsKey = "apps.ports.https";

    public async Task<AppPortRanges> GetAsync(CancellationToken ct)
    {
        if (cache.Get(clock.GetUtcNow()) is { } cached) return cached;
        var values = await db.HostSettings.AsNoTracking().Where(h => h.Key == HttpKey || h.Key == HttpsKey).ToDictionaryAsync(h => h.Key, h => h.Value, ct);
        // A saved value (even an empty one, which means none) wins; until something is saved the default HTTP range applies.
        PortRange? Read(string key, PortRange? fallback) => values.TryGetValue(key, out var v) ? (PortRange.TryParse(v, "", out var r, out _) ? r : null) : fallback;
        var ranges = new AppPortRanges(Read(HttpKey, defaults.Http), Read(HttpsKey, defaults.Https));
        cache.Set(ranges, clock.GetUtcNow());
        return ranges;
    }

    /// <summary>Saves both ranges. <paramref name="reserved"/> are ports Helios itself listens on, which an app range must not include.</summary>
    public async Task<AppPortSaveResult> SaveAsync(string? http, string? https, IEnumerable<int> reserved, CancellationToken ct)
    {
        if (!PortRange.TryParse(http, "HTTP ports", out var httpRange, out var error)) return new(false, error);
        if (!PortRange.TryParse(https, "HTTPS ports", out var httpsRange, out error)) return new(false, error);
        if (httpRange is not null && httpsRange is not null && httpRange.Overlaps(httpsRange)) return new(false, "The HTTP and HTTPS ranges can't share a port.");
        foreach (var port in reserved.Distinct())
            if (httpRange?.Contains(port) == true || httpsRange?.Contains(port) == true) return new(false, $"Port {port} is one Helios itself listens on, so it can't be an app port.");

        // An app keeps its port (so its origin and saves) for good, so a range may not shrink below a port in use.
        var held = await db.LibraryItems.AsNoTracking().Where(i => i.AppSlot != null).OrderByDescending(i => i.AppSlot).Select(i => new { i.Name, Slot = i.AppSlot!.Value }).FirstOrDefaultAsync(ct);
        if (held is not null)
        {
            foreach (var (label, range) in new[] { ("HTTP", httpRange), ("HTTPS", httpsRange) })
                if (range is not null && range.Count <= held.Slot)
                    return new(false, $"{held.Name} already has port number {held.Slot + 1} of its range, so the {label} range needs at least {held.Slot + 1} ports. Making it smaller would move that app to another address and its saves would seem to disappear. Remove the app first, or keep the range at least that big.");
        }

        await SetAsync(HttpKey, httpRange?.ToString(), ct);
        await SetAsync(HttpsKey, httpsRange?.ToString(), ct);
        await db.SaveChangesAsync(ct);
        cache.Clear();
        return new(true, null);
    }

    private async Task SetAsync(string key, string? value, CancellationToken ct)
    {
        var setting = await db.HostSettings.SingleOrDefaultAsync(h => h.Key == key, ct);
        value ??= ""; // "none" is saved as empty, so it is not mistaken for "never chosen" (which gets the default)
        if (setting is null) db.HostSettings.Add(new HostSetting { Key = key, Value = value });
        else setting.Value = value;
    }

    /// <summary>
    /// The HTTP range to open when Helios starts, read straight from the database file before the host is built (nothing else is running yet).
    /// A missing database or setting means the default.
    /// </summary>
    public static PortRange? HttpRangeAtStartup(string databasePath, AppPortDefaults defaults) => RangeAtStartup(databasePath, HttpKey, defaults.Http);

    /// <summary>The HTTPS app range saved (or the default), read the same way before the host is built.</summary>
    public static PortRange? HttpsRangeAtStartup(string databasePath, AppPortDefaults defaults) => RangeAtStartup(databasePath, HttpsKey, defaults.Https);

    private static PortRange? RangeAtStartup(string databasePath, string key, PortRange? fallback)
    {
        try
        {
            if (!File.Exists(databasePath)) return fallback;
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM HostSettings WHERE Key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() is string saved ? (PortRange.TryParse(saved, "", out var range, out _) ? range : null) : fallback;
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { return fallback; } // no table yet: a new host
    }

    public async Task<int> UsedSlotsAsync(CancellationToken ct) => await db.LibraryItems.AsNoTracking().CountAsync(i => i.AppSlot != null, ct);

    public async Task<int?> SlotOfAsync(int itemId, CancellationToken ct) =>
        await db.LibraryItems.AsNoTracking().Where(i => i.Id == itemId).Select(i => i.AppSlot).SingleOrDefaultAsync(ct);

    /// <summary>The app's slot, giving it the lowest free one the first time. Null when every port in <paramref name="range"/> already belongs to another app.</summary>
    public async Task<int?> EnsureSlotAsync(int itemId, PortRange range, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var item = await db.LibraryItems.SingleOrDefaultAsync(i => i.Id == itemId, ct);
            if (item is null) return null;
            if (item.AppSlot is int existing && existing < range.Count) return existing;

            var used = (await db.LibraryItems.Where(i => i.AppSlot != null && i.Id != itemId).Select(i => i.AppSlot!.Value).ToListAsync(ct)).ToHashSet();
            var free = Enumerable.Range(0, range.Count).Where(s => !used.Contains(s)).Cast<int?>().FirstOrDefault();
            if (free is null) return null;

            item.AppSlot = free;
            try { await db.SaveChangesAsync(ct); return free; }
            catch (DbUpdateException) { db.Entry(item).State = EntityState.Detached; } // another open took the slot first: look again
        }
        return null;
    }
}
