// SPDX-License-Identifier: BUSL-1.1
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Helios.Providers.Runtime;

public sealed record LoadedProvider(ProviderManifest Manifest, string Directory, IReadOnlyList<string> Problems)
{
    public bool IsCompatible => Problems.Count == 0;
}

public static class ProviderManifestLoader
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ProviderManifest Parse(string json) =>
        JsonSerializer.Deserialize<ProviderManifest>(json, Options)
        ?? throw new JsonException("Manifest was empty.");

    /// <summary>Platform id in the same form as release assets, for example "win-x64".</summary>
    public static string CurrentPlatform()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        return $"{os}-{arch}";
    }

    /// <summary>Returns the reasons a provider can't be used here; empty means compatible.</summary>
    public static IReadOnlyList<string> Validate(ProviderManifest manifest, string hostPlatform)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(manifest.Id)) problems.Add("Manifest has no id.");
        if (manifest.ContractVersion != ProviderContract.CurrentVersion)
            problems.Add($"Targets provider contract {manifest.ContractVersion}; this Helios supports {ProviderContract.CurrentVersion}.");
        if (manifest.Role is not (ProviderRoles.Engine or ProviderRoles.Framework))
            problems.Add($"Unknown role '{manifest.Role}'.");
        if (manifest.Role == ProviderRoles.Framework && manifest.Framework is not { Version.Length: > 0, ApproxSizeBytes: > 0 })
            problems.Add("A framework must name its SDK version and size.");
        if (!manifest.Platforms.Contains(hostPlatform, StringComparer.OrdinalIgnoreCase))
            problems.Add($"Does not support this platform ({hostPlatform}).");
        return problems;
    }

    /// <summary>Loads providers/&lt;id&gt;/manifest.json files. A broken manifest is reported, never thrown.</summary>
    public static IReadOnlyList<LoadedProvider> LoadDirectory(string root, string hostPlatform)
    {
        var loaded = new List<LoadedProvider>();
        if (!Directory.Exists(root)) return loaded;

        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var path = Path.Combine(dir, "manifest.json");
            if (!File.Exists(path)) continue;

            try
            {
                var manifest = Parse(File.ReadAllText(path));
                loaded.Add(new LoadedProvider(manifest, dir, Validate(manifest, hostPlatform)));
            }
            catch (JsonException ex)
            {
                var name = Path.GetFileName(dir);
                var stub = new ProviderManifest(
                    name, name, 0, [], [], "unknown",
                    new ProviderSource("", "", ""));
                loaded.Add(new LoadedProvider(stub, dir, [$"Invalid manifest: {ex.Message}"]));
            }
        }

        return loaded;
    }
}
