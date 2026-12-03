// SPDX-License-Identifier: BUSL-1.1
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Library;

/// <summary>A provider that is part of Helios itself: nothing to download, install or update.</summary>
public sealed record BuiltInProvider(string Id, string Name, string Description, IReadOnlyList<string> Features);

public static class BuiltInProviders
{
    public static readonly BuiltInProvider WebAssembly = new(
        "wasm",
        "WebAssembly",
        "Runs apps built as WebAssembly, in the browser, on the person's own computer. Browsers already run WebAssembly, so there is nothing to download: " +
        "the small loader that starts an app is part of Helios, and Helios checks what each browser supports and picks the best build for it.",
        ["wasm64 (up to 16 GB) and wasm32", "Threads, SIMD, WebGPU where the browser has them"]);

    public static IReadOnlyList<BuiltInProvider> All { get; } = [WebAssembly];

    public static BuiltInProvider? Find(string? id) => All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Admin settings for a built-in provider, kept as named settings on the host. For now one setting: whether the provider is offered in the Runs with list.
/// A provider is offered until an admin hides it; hiding it changes nothing for apps already using it.
/// </summary>
public sealed class ProviderSettingsService(HeliosDbContext db)
{
    private static string OfferedKey(string providerId) => $"provider:{providerId.ToLowerInvariant()}:offered";

    public async Task<bool> IsOfferedAsync(string providerId, CancellationToken ct)
    {
        var value = await db.HostSettings.AsNoTracking().Where(h => h.Key == OfferedKey(providerId)).Select(h => h.Value).SingleOrDefaultAsync(ct);
        return value is null || !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Saves the setting. Returns true when it changed.</summary>
    public async Task<bool> SetOfferedAsync(string providerId, bool offered, CancellationToken ct)
    {
        if (await IsOfferedAsync(providerId, ct) == offered) return false;

        var key = OfferedKey(providerId);
        var setting = await db.HostSettings.SingleOrDefaultAsync(h => h.Key == key, ct);
        var text = offered ? "true" : "false";
        if (setting is null) db.HostSettings.Add(new HostSetting { Key = key, Value = text });
        else setting.Value = text;
        await db.SaveChangesAsync(ct);
        return true;
    }
}
