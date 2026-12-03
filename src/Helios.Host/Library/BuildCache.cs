// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;

namespace Helios.Host.Library;

/// <summary>A build's manifest as the app address needs it: the manifest itself and each listed file's size, ready to look up.</summary>
public sealed record ParsedBuild(BundleManifest Manifest, IReadOnlyDictionary<string, long> Listed);

/// <summary>
/// Remembers two things about each app's own build so they are not redone for every request. First, that the build passed the full check (every file read and
/// hashed) when its folder looked a certain way (<see cref="BundleSignature"/>); while the folder looks the same, opening the app again skips the re-reading.
/// Second, the parsed manifest, keyed by the manifest file's size and time, so serving a file does not parse a large manifest and rebuild its file table each time.
/// Nothing here is trusted beyond what disk shows: a changed file, a new file or a new manifest changes what is looked up, and the check runs in full again.
/// </summary>
public sealed class BuildCache
{
    private const int MaxEntries = 64;
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Fingerprint, string Signature)> _verified = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Length, long Ticks, ParsedBuild? Build)> _manifests = new(StringComparer.OrdinalIgnoreCase);

    public bool IsVerified(string folder, string? fingerprint, string? signature)
    {
        if (fingerprint is null || signature is null) return false;
        lock (_gate)
            return _verified.TryGetValue(folder, out var v) && v.Fingerprint == fingerprint && v.Signature == signature;
    }

    public void MarkVerified(string folder, string fingerprint, string signature)
    {
        lock (_gate)
        {
            if (_verified.Count >= MaxEntries && !_verified.ContainsKey(folder)) _verified.Clear();
            _verified[folder] = (fingerprint, signature);
        }
    }

    public void Forget(string folder)
    {
        lock (_gate) { _verified.Remove(folder); _manifests.Remove(folder); _fingerprints.Remove(folder); }
    }

    // ---- an app's data folder: checked in full once, then remembered with what the folder looked like (DataFolder.Signature) and the files it listed
    private readonly Dictionary<string, (string Fingerprint, string Signature, IReadOnlyDictionary<string, long> Listing)> _data = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the data folder passed the full check with this fingerprint and nothing has been written in it since.</summary>
    public bool IsDataVerified(string folder, string? fingerprint, string? signature)
    {
        if (fingerprint is null || signature is null) return false;
        lock (_gate) return _data.TryGetValue(folder, out var d) && d.Fingerprint == fingerprint && d.Signature == signature;
    }

    public void MarkDataVerified(string folder, string fingerprint, string signature, IReadOnlyDictionary<string, long> listing)
    {
        lock (_gate)
        {
            if (_data.Count >= MaxEntries && !_data.ContainsKey(folder)) _data.Clear();
            _data[folder] = (fingerprint, signature, listing);
        }
    }

    public void ForgetData(string folder)
    {
        lock (_gate) _data.Remove(folder);
    }

    /// <summary>The files the data folder had when it last passed the check (path to size), or null when it has not passed with this fingerprint. Used for each file request.</summary>
    public IReadOnlyDictionary<string, long>? DataListing(string folder, string? fingerprint)
    {
        lock (_gate) return fingerprint is not null && _data.TryGetValue(folder, out var d) && d.Fingerprint == fingerprint ? d.Listing : null;
    }

    private readonly Dictionary<string, (long Length, long Ticks, string? Fingerprint)> _fingerprints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The fingerprint the manifest gives (see <see cref="BundleValidator.ManifestFingerprint"/>), remembered until the manifest file changes, so the Library can
    /// say which apps are still the approved build without reading any app's files.
    /// </summary>
    public string? ManifestFingerprint(string folder)
    {
        var info = new FileInfo(Path.Combine(folder, BundleValidator.ManifestFile));
        if (!info.Exists) return null;
        var (length, ticks) = (info.Length, info.LastWriteTimeUtc.Ticks);
        lock (_gate)
            if (_fingerprints.TryGetValue(folder, out var seen) && seen.Length == length && seen.Ticks == ticks) return seen.Fingerprint;

        string? fingerprint;
        try { fingerprint = BundleValidator.ManifestFingerprint(folder); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        lock (_gate)
        {
            if (_fingerprints.Count >= MaxEntries && !_fingerprints.ContainsKey(folder)) _fingerprints.Clear();
            _fingerprints[folder] = (length, ticks, fingerprint);
        }
        return fingerprint;
    }

    /// <summary>The folder's parsed manifest, or null if it is missing, too large or invalid.</summary>
    public ParsedBuild? Manifest(string folder)
    {
        var info = new FileInfo(Path.Combine(folder, BundleValidator.ManifestFile));
        if (!info.Exists || info.Length > BundleManifest.MaxBytes) return null;
        var (length, ticks) = (info.Length, info.LastWriteTimeUtc.Ticks);
        lock (_gate)
            if (_manifests.TryGetValue(folder, out var seen) && seen.Length == length && seen.Ticks == ticks) return seen.Build;

        var manifest = BundleManifest.Parse(File.ReadAllText(info.FullName)).Manifest;
        var build = manifest is null ? null : new ParsedBuild(manifest, manifest.Files.ToDictionary(f => f.Path, f => f.Size, StringComparer.Ordinal));
        lock (_gate)
        {
            if (_manifests.Count >= MaxEntries && !_manifests.ContainsKey(folder)) _manifests.Clear();
            _manifests[folder] = (length, ticks, build);
        }
        return build;
    }
}
