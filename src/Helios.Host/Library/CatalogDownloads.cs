// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using Helios.Apps;
using Helios.Domain;
using Helios.Host.Audit;

namespace Helios.Host.Library;

/// <summary>Where the Catalog keeps the apps it downloads: one folder per app directly inside <paramref name="AppsRoot"/>.</summary>
public sealed record CatalogOptions(string AppsRoot);

public enum CatalogPhase { Downloading, Checked, Failed, Cancelled }

/// <summary>A snapshot of the download running (or the last one that ran). Replaced, never changed, so a page can read it safely.</summary>
public sealed record CatalogJob(
    string ItemId, string Name, CatalogPhase Phase, string Message, long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? Folder,
    IReadOnlyList<CatalogFileEntry> Verified, DateTimeOffset StartedAt, DateTimeOffset? EndedAt = null)
{
    public bool IsRunning => Phase == CatalogPhase.Downloading;
}

/// <summary>
/// Downloads a catalog app, one at a time, in the background. Helios fetches every file itself and checks each one's size and SHA-256 against the catalog that ships with it
/// <b>before</b> anything is added; a file that does not match stops the whole thing and nothing is kept. The files are written into a folder of Helios's own and packed
/// (<c>build.json</c>) like any other app, so what is left is an app waiting for an admin's approval, which is the Add page's review.
/// </summary>
public sealed class CatalogDownloads(CatalogOptions options, IHttpClientFactory http, AuditLog audit, TimeProvider clock, ILogger<CatalogDownloads>? logger = null)
{
    public const string HttpClientName = "catalog";
    private const int MaxRedirects = 5;

    private sealed class Problem(string message) : Exception(message);

    private readonly object _gate = new();
    private CatalogJob? _job;
    private CancellationTokenSource? _cancel;

    public CatalogJob? Current { get { lock (_gate) return _job; } }

    /// <summary>The folder an app of this id lives in once it has been downloaded.</summary>
    public string FolderOf(string id) => Path.Combine(Path.GetFullPath(options.AppsRoot), id);

    private string StagingOf(string id) => FolderOf(id) + ".partial";

    /// <summary>How much room an app needs while it is added: the files are written once and read again to be packed, and a copy is kept beside them while that happens.</summary>
    public static long RoomNeeded(CatalogItem item) => item.DownloadBytes * 2 + (16L << 20);

    public long? FreeBytes()
    {
        try
        {
            var probe = Path.GetFullPath(options.AppsRoot);
            while (!Directory.Exists(probe) && Path.GetDirectoryName(probe) is { } up) probe = up;
            return new DriveInfo(Path.GetPathRoot(probe)!).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Why this app can't be added right now, or null.</summary>
    public string? Blocker(CatalogItem item)
    {
        if (item.IsBlocked) return item.Helios.Blocked;
        if (FreeBytes() is { } free && free < RoomNeeded(item)) return "Not enough room";
        return null;
    }

    public string? Start(CatalogItem item, string? actor)
    {
        if (item.IsLocal || item.IsBlocked || item.Helios.Files is not { Count: > 0 }) return "That app can't be downloaded.";
        if (Blocker(item) is { } blocker) return blocker == "Not enough room" ? $"There is not enough room on the disk: about {KeptEstimate.Text(RoomNeeded(item))} is needed." : blocker;

        CancellationToken ct;
        lock (_gate)
        {
            if (_job?.IsRunning == true) return "A download is already running. Wait for it or cancel it first.";
            _cancel?.Dispose();
            _cancel = new CancellationTokenSource();
            ct = _cancel.Token;
            _job = new CatalogJob(item.Id, item.AppName, CatalogPhase.Downloading, "Starting.", 0, item.DownloadBytes, 0, item.Helios.Files.Count, null, [], clock.GetUtcNow());
        }

        _ = Task.Run(() => RunAsync(item, actor, ct), CancellationToken.None);
        return null;
    }

    public void Cancel()
    {
        lock (_gate) if (_job?.IsRunning == true) _cancel?.Cancel();
    }

    /// <summary>Throws away a downloaded app that was not approved: its folder is deleted and the job is forgotten.</summary>
    public void Discard(string id)
    {
        lock (_gate)
        {
            if (_job is { IsRunning: true }) return;
            if (_job is not null && string.Equals(_job.ItemId, id, StringComparison.OrdinalIgnoreCase)) _job = null;
        }

        Delete(FolderOf(id));
        Delete(StagingOf(id));
    }

    /// <summary>Forgets a finished job once its app has been added (the folder stays: it is the app's folder now).</summary>
    public void Done(string id)
    {
        lock (_gate) if (_job is { IsRunning: false } && string.Equals(_job.ItemId, id, StringComparison.OrdinalIgnoreCase)) _job = null;
    }

    private async Task RunAsync(CatalogItem item, string? actor, CancellationToken ct)
    {
        var staging = StagingOf(item.Id);
        try
        {
            Delete(staging);
            Delete(FolderOf(item.Id));   // left over from a download that was never approved: the app is not in the library, so this folder is Helios's own
            Directory.CreateDirectory(staging);
            var files = item.Helios.Files!;
            using var client = http.CreateClient(HttpClientName);
            long done = 0;
            var verified = new List<CatalogFileEntry>();

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var relative = LibraryPaths.NormalizeRelative(file.Path)!;
                var destination = LibraryPaths.Resolve(staging, relative) ?? throw new Problem($"{file.Path}: that path is not allowed.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Set(j => j with { Message = $"Downloading {file.Path}." });
                var before = done;
                if (file.Text is not null) await File.WriteAllTextAsync(destination, file.Text, new System.Text.UTF8Encoding(false), ct);   // a file Helios provides: written as the catalog has it (its size and SHA-256 were checked when the catalog was read)
                else await DownloadAsync(client, item, file, destination, bytes => Set(j => j with { BytesDone = before + bytes }), ct);
                done += file.Size;
                verified.Add(file);
                Set(j => j with { BytesDone = done, FilesDone = verified.Count, Verified = verified.ToList() });
            }

            Set(j => j with { Message = "Every file matches its checksum. Packing the app." });
            var h = item.Helios;
            string? notices = null;
            if (!string.IsNullOrEmpty(h.Notices))
            {
                File.WriteAllText(Path.Combine(staging, "app", "NOTICES.txt"), h.Notices);
                notices = "app/NOTICES.txt";
            }

            var request = new PackRequest(item.AppName, item.Version ?? "1", item.Publisher, item.License, h.TermsUrl, h.SourceUrl, h.Entry!,
                (h.Builds ?? []).Select(b => new PackBuild(b.Target, b.File)).ToList(), h.Network ?? [], notices);
            var report = await Task.Run(() => BundlePacker.Pack(staging, request, ct: ct), ct);
            if (!report.IsValid) throw new Problem("The files make up an app Helios can't use: " + report.Describe(4));

            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, FolderOf(item.Id));
            Set(j => j with { Phase = CatalogPhase.Checked, Message = "Every file matches the checksum shipped with Helios. Approve to add it.", Folder = FolderOf(item.Id) });
            await audit.OkAsync(actor, AuditAreas.Library, "Downloaded an app from the Catalog", $"{item.AppName}: {files.Count} files, {KeptEstimate.Text(done)}; every checksum matched");
        }
        catch (Exception ex) when (ex is OperationCanceledException || ex is AggregateException { InnerExceptions: [OperationCanceledException] })
        {
            Delete(staging);
            Set(j => j with { Phase = CatalogPhase.Cancelled, Message = "Cancelled. Nothing was kept." });
        }
        catch (Problem ex)
        {
            Delete(staging);
            Set(j => j with { Phase = CatalogPhase.Failed, Message = ex.Message + " Nothing was added." });
            await audit.WarnAsync(actor, AuditAreas.Library, "A Catalog download failed", $"{item.AppName}: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            Delete(staging);
            Set(j => j with { Phase = CatalogPhase.Failed, Message = (ex is HttpRequestException ? "A file could not be downloaded: " : "A file could not be written: ") + ex.Message + " Nothing was added." });
            await audit.WarnAsync(actor, AuditAreas.Library, "A Catalog download failed", $"{item.AppName}: {ex.Message}");
        }
        catch (Exception ex)
        {
            // This runs in the background: an unexpected error must still end the job, or the page would say it is downloading forever.
            logger?.LogError(ex, "A Catalog download stopped unexpectedly.");
            Delete(staging);
            Set(j => j with { Phase = CatalogPhase.Failed, Message = "The download stopped because of an unexpected problem. Helios's log has the details. Nothing was added." });
        }
    }

    private async Task DownloadAsync(HttpClient client, CatalogItem item, CatalogFileEntry file, string destination, Action<long> progress, CancellationToken ct)
    {
        var current = new Uri(file.Url!);
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var target = response.Headers.Location is { } location ? new Uri(current, location) : null;
                if (target is null || hop >= MaxRedirects || target.Scheme != Uri.UriSchemeHttps || !item.Hosts.Contains(target.Host))
                    throw new Problem($"{file.Path}: the server sent Helios to {target?.Host ?? "an unknown address"}, which the catalog does not list.");
                current = target;
                continue;
            }

            if (!response.IsSuccessStatusCode) throw new Problem($"{file.Path}: the server answered {(int)response.StatusCode} instead of sending the file.");
            if (response.Content.Headers.ContentLength is { } declared && declared > file.Size) throw new Problem($"{file.Path} is larger than the catalog says ({declared:N0} bytes, not {file.Size:N0}).");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > file.Size) throw new Problem($"{file.Path} is larger than the catalog says ({file.Size:N0} bytes).");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress(total);
                }
            }

            var sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (total != file.Size) throw new Problem($"{file.Path} is {total:N0} bytes, not the {file.Size:N0} the catalog says.");
            if (!string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new Problem($"{file.Path} does not match its checksum (SHA-256 {sha[..12]}…, expected {file.Sha256[..12]}…).");
            return;
        }
    }

    private static void Delete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Set(Func<CatalogJob, CatalogJob> change)
    {
        lock (_gate)
        {
            if (_job is null) return;
            var next = change(_job);
            _job = !next.IsRunning && next.EndedAt is null ? next with { EndedAt = clock.GetUtcNow() } : next;
        }
    }
}
