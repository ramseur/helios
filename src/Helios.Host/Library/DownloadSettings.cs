// SPDX-License-Identifier: BUSL-1.1
using System.Text.Json;

namespace Helios.Host.Library;

/// <summary>Host-wide choices about downloads. Saved in the data folder; a change applies to the next app that is opened.</summary>
public sealed class DownloadSettings
{
    /// <summary>
    /// Let an app's browser keep its big downloads (its WebAssembly file, and the blocks of a big data file) on the person's device, so opening the app again does not
    /// download them again. On by default. Off means every launch downloads afresh and nothing builds up on people's devices.
    /// </summary>
    public bool KeepInBrowsers { get; set; } = true;
}

/// <summary>Reads and writes <see cref="DownloadSettings"/>. A copy is kept in memory so every app page can check it without touching the disk.</summary>
public sealed class DownloadSettingsStore(string dataFolder)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private volatile DownloadSettings? _current;

    private string FilePath => Path.Combine(dataFolder, "downloads.json");

    public DownloadSettings Current => _current ?? Load();

    private DownloadSettings Load()
    {
        lock (_gate)
        {
            if (_current is { } existing) return existing;
            DownloadSettings loaded;
            try { loaded = File.Exists(FilePath) ? JsonSerializer.Deserialize<DownloadSettings>(File.ReadAllText(FilePath), Json) ?? new() : new(); }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { loaded = new(); }
            return _current = loaded;
        }
    }

    public void Update(Action<DownloadSettings> change)
    {
        lock (_gate)
        {
            var copy = new DownloadSettings { KeepInBrowsers = Current.KeepInBrowsers };
            change(copy);
            Directory.CreateDirectory(dataFolder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(copy, Json));
            _current = copy;
        }
    }
}
