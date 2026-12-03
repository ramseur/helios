// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Data;
using Helios.Domain;
using Helios.Providers.Runtime;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Library;

/// <summary>
/// The apps in the library. Each app is a folder on the host, typed by an admin and checked when saved, and something that runs it: the build in its own
/// folder (approved by fingerprint) or a provider. Helios never writes in an app's folder or copies it.
/// </summary>
public sealed class LibraryService(
    HeliosDbContext db,
    IReadOnlyList<LoadedProvider> providers,
    IInstallRecordStore installs,
    LibraryOptions options,
    CategoryService categories,
    ProviderSettingsService providerSettings,
    TimeProvider clock,
    BuildCache builds,
    BuildChecks checks)
{
    /// <summary>The words in a build check's message that mean the build is valid but is not the approved one.</summary>
    public const string ChangedSinceApproval = "changed since it was approved";

    public async Task<LibraryCounts> CountsAsync(CancellationToken ct) => new(
        await db.LibraryItems.CountAsync(ct),
        providers.Count + BuiltInProviders.All.Count,
        await db.LibraryCategories.CountAsync(ct));

    // ---------------------------------------------------------------- the app folder

    /// <summary>Checks a typed folder: a full path, not a drive's top, a system folder or Helios's own folders, and one Helios can read.</summary>
    public FolderCheck CheckFolder(string? path, string kind = "app's folder")
    {
        var normalized = LibraryPaths.NormalizeRoot(path);
        if (normalized is null) return new(null, $"Enter the full path of the {kind} on this host, such as D:\\Apps\\My App or /mnt/apps/my-app.", null);

        var refusal = Refusal(normalized);
        if (refusal is not null) return new(null, refusal, null);

        if (!Directory.Exists(normalized))
            return new(null, $"{normalized} doesn't exist on this host. Is the drive plugged in or the share connected?", null);

        try
        {
            var entries = new DirectoryInfo(normalized).EnumerateFileSystemInfos().Take(10_001).Count();
            var free = FreeSpace(normalized);
            return new(normalized, null, $"Folder found. {(entries > 10_000 ? "More than 10,000" : entries.ToString("N0"))} entries." + (free is null ? "" : $" {free} free on this drive."));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return new(null, "The folder exists but Helios isn't allowed to read it. Check its permissions for the account Helios runs as.", null);
        }
    }

    public const int MaxListedFolders = 300;

    /// <summary>
    /// Lists the folders (names only) under <paramref name="path"/> for the folder picker, or the host's drives when there is no path. Hidden, system and link
    /// folders, Windows and Program Files, and Helios's own data folders are not offered or entered. Whether the folder itself can be chosen is the same check
    /// as <see cref="CheckFolder"/>.
    /// </summary>
    public FolderListing Browse(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new(null, null, [], Drives(), false, null, "Open a drive, then the folder you want.", 0);

        var normalized = LibraryPaths.NormalizeRoot(path);
        if (normalized is null) return new(null, null, [], Drives(), false, "That is not a full folder path on this host.", "Open a drive, then the folder you want.", 0);
        if (OffLimits(normalized)) return new(null, null, [], Drives(), false, "Helios does not list system folders or its own data folders.", "Open a drive, then the folder you want.", 0);
        if (!Directory.Exists(normalized)) return new(null, null, [], Drives(), false, $"{normalized} doesn't exist on this host.", "Open a drive, then the folder you want.", 0);

        var trail = new List<FolderCrumb>();
        for (var at = normalized; at is not null; at = Path.GetDirectoryName(at))
            trail.Insert(0, new(Path.GetFileName(at) is { Length: > 0 } leaf ? leaf : at, at));
        var parent = Path.GetDirectoryName(normalized);

        var folders = new List<FolderEntry>();
        var truncated = false;
        var files = 0;
        string? error = null;
        try
        {
            var info = new DirectoryInfo(normalized);
            files = info.EnumerateFiles().Take(10_001).Count();
            foreach (var sub in info.EnumerateDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.Hidden) && !d.Attributes.HasFlag(FileAttributes.System)
                                                                       && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (OffLimits(sub.FullName)) continue;
                if (folders.Count >= MaxListedFolders) { truncated = true; break; }
                folders.Add(CountFiles(sub));
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            error = "Helios isn't allowed to read that folder. Check its permissions for the account Helios runs as.";
        }

        return new(normalized, parent, trail, folders, truncated, error, error ?? Refusal(normalized), files);
    }

    private static FolderEntry CountFiles(DirectoryInfo folder)
    {
        try
        {
            var count = folder.EnumerateFiles().Take(1_001).Count();
            return new(folder.Name, folder.FullName, Math.Min(count, 1_000), count > 1_000);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return new(folder.Name, folder.FullName, null, false);
        }
    }

    private static List<FolderEntry> Drives()
    {
        var found = new List<FolderEntry>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try { if (drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network) found.Add(new(drive.Name, drive.RootDirectory.FullName, null, false)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a drive that cannot be read is not offered */ }
        }
        return found;
    }

    /// <summary>A system folder or one of Helios's own folders, or anything inside them: these are neither listed nor entered. (A folder that merely contains one stays open.)</summary>
    private bool OffLimits(string normalized)
    {
        var trimmed = normalized.TrimEnd(Path.DirectorySeparatorChar);
        if (options.AllowedFolders?.Any(f => string.Equals(Path.GetFullPath(f).TrimEnd(Path.DirectorySeparatorChar), trimmed, LibraryPaths.Comparison)) == true) return false;
        foreach (var system in SystemFolders())
            if (string.Equals(system, trimmed, LibraryPaths.Comparison) || LibraryPaths.IsInside(system, normalized)) return true;
        foreach (var own in options.ProtectedFolders)
            if (string.Equals(own, trimmed, LibraryPaths.Comparison) || LibraryPaths.IsInside(own, normalized)) return true;
        return false;
    }

    private string? Refusal(string normalized)
    {
        var top = Path.GetPathRoot(normalized);
        if (top is not null && string.Equals(top.TrimEnd(Path.DirectorySeparatorChar), normalized.TrimEnd(Path.DirectorySeparatorChar), LibraryPaths.Comparison))
            return "That is the top of a drive. Choose the app's own folder inside it.";

        if (options.AllowedFolders?.Any(f => string.Equals(Path.GetFullPath(f).TrimEnd(Path.DirectorySeparatorChar), normalized.TrimEnd(Path.DirectorySeparatorChar), LibraryPaths.Comparison)) == true)
            return null; // a folder Helios shipped itself, such as the Helios Check sample

        foreach (var system in SystemFolders())
        {
            if (string.Equals(system, normalized, LibraryPaths.Comparison) || LibraryPaths.IsInside(system, normalized))
                return $"{normalized} is a system folder, so it can't be an app folder.";
        }

        if (IsCatalogFolder(normalized)) return null;   // <apps>/<id>, downloaded by the Catalog: a folder Helios made itself
        if (IsBuiltBundle(normalized)) return null; // <builds>/<id>/bundle, made by Build from source: a leaf folder Helios wrote itself

        foreach (var own in options.ProtectedFolders)
        {
            if (string.Equals(own, normalized, LibraryPaths.Comparison) || LibraryPaths.IsInside(own, normalized) || LibraryPaths.IsInside(normalized, own))
                return "That folder holds or sits inside Helios's own data or providers folder, so it can't be an app folder.";
        }

        return null;
    }

    private bool IsCatalogFolder(string normalized)
    {
        if (options.AppsRoot is not { } apps) return false;
        var path = normalized.TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(Path.GetDirectoryName(path), Path.GetFullPath(apps).TrimEnd(Path.DirectorySeparatorChar), LibraryPaths.Comparison);
    }

    private bool IsBuiltBundle(string normalized)
    {
        if (options.BuildsRoot is not { } builds) return false;
        var path = normalized.TrimEnd(Path.DirectorySeparatorChar);
        var id = Path.GetDirectoryName(path);
        return string.Equals(Path.GetFileName(path), "bundle", StringComparison.Ordinal)
            && id is not null && string.Equals(Path.GetDirectoryName(id), Path.GetFullPath(builds).TrimEnd(Path.DirectorySeparatorChar), LibraryPaths.Comparison);
    }

    internal static IEnumerable<string> SystemFolders()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                var p = Environment.GetFolderPath(special);
                if (!string.IsNullOrEmpty(p)) yield return p.TrimEnd(Path.DirectorySeparatorChar);
            }
        }
        else
        {
            foreach (var p in new[] { "/etc", "/usr", "/bin", "/sbin", "/lib", "/lib64", "/boot", "/dev", "/proc", "/sys", "/var", "/root" })
                yield return p;
        }
    }

    private static string? FreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var gb = new DriveInfo(root).AvailableFreeSpace / 1024d / 1024 / 1024;
            return gb >= 1 ? $"{gb:0} GB" : $"{gb * 1024:0} MB";
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- what runs it

    /// <summary>The providers an admin may choose in the Runs with list: the built-in ones that are offered, and installed providers.</summary>
    public async Task<IReadOnlyList<RunsWithOption>> RunsWithOptionsAsync(CancellationToken ct)
    {
        var options = new List<RunsWithOption>();
        foreach (var builtIn in BuiltInProviders.All)
            if (await providerSettings.IsOfferedAsync(builtIn.Id, ct)) options.Add(new(builtIn.Id, builtIn.Name));

        var current = (await installs.ListAllAsync(ct)).Where(r => r.IsCurrent).Select(r => r.ProviderId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var loaded in providers.Where(p => p.IsCompatible && p.Manifest.Role == Helios.Providers.ProviderRoles.Engine && current.Contains(p.Manifest.Id)))
            options.Add(new(loaded.Manifest.Id, loaded.Manifest.DisplayName));
        return options;
    }

    public string RunsWithName(string? runsWith) => runsWith switch
    {
        null => "Not chosen yet",
        RunsWith.AppFolder => "App folder (its own build)",
        _ => BuiltInProviders.Find(runsWith)?.Name
             ?? providers.FirstOrDefault(p => string.Equals(p.Manifest.Id, runsWith, StringComparison.OrdinalIgnoreCase))?.Manifest.DisplayName
             ?? runsWith,
    };

    // ---------------------------------------------------------------- saving

    /// <summary>Adds an app (no id) or changes one. Nothing is saved until every check passes and, for an app's own build, its fingerprint is approved.</summary>
    public async Task<SaveAppResult> SaveAppAsync(int? id, AppForm form, int? userId, CancellationToken ct)
    {
        static SaveAppResult Refused(string error) => new(null, error, null, null, false);

        LibraryItem? existing = null;
        if (id is int editing)
        {
            existing = await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == editing, ct);
            if (existing is null) return Refused("That app isn't in the library.");
        }

        var name = form.Name?.Trim() ?? "";
        if (name.Length == 0) return Refused("The app needs a name.");
        if (name.Length > 160) return Refused("The name can be at most 160 characters.");
        if (DisplayText.HasHiddenCharacters(name)) return Refused(DisplayText.HiddenCharactersMessage);

        var folder = CheckFolder(form.FolderPath);
        if (folder.Error is not null) return Refused(folder.Error);
        var path = folder.Path!;

        // The optional data folder: only for an app that runs with its own build, a folder of its own (not the app's), and one Helios may read.
        string? dataPath = null;
        if (!string.IsNullOrWhiteSpace(form.DataFolder))
        {
            if (!form.UseAppFolder) return Refused("A data folder is for an app that runs with its own build. Tick Use app folder, or clear the data folder.");
            var data = CheckFolder(form.DataFolder, "data folder");
            if (data.Error is not null) return Refused(data.Error);
            dataPath = data.Path!;
            if (DataFolder.Overlaps(path, dataPath)) return Refused("The data folder and the app folder can't be the same folder or one inside the other.");
        }

        var clash = (await db.LibraryItems.AsNoTracking().Where(i => existing == null || i.Id != existing.Id).Select(i => new { i.Name, i.AppFolder }).ToListAsync(ct))
            .FirstOrDefault(i => string.Equals(i.AppFolder, path, LibraryPaths.Comparison));
        if (clash is not null) return Refused($"That folder is already in the library, as {clash.Name}.");

        var outside = OutsideChoices.FromForm(form.Outside);

        string runsWith;
        string? fingerprint = null;
        string? dataFingerprint = null;
        string? signature = null; // what the folder looked like when its build passed the full check, so opening it soon after need not read every file again
        if (form.UseAppFolder)
        {
            if (!File.Exists(Path.Combine(path, BundleValidator.ManifestFile)))
                return Refused($"The app folder has no build.json, so it can't be its own build. Choose a provider instead, or describe the build with tools/Helios.Pack.");

            signature = BundleSignature.Compute(path);
            var gate = checks.Completed(path, ReviewSignature(path, dataPath), dataPath) ?? BundleGate.Check(path, null); // the background check the Add page ran, if the folders are unchanged since
            if (gate.Outcome == GateOutcome.Invalid)
            {
                return Refused("The app folder is not a valid build. " + gate.Report.Describe(4));
            }
            if (dataPath is not null)
            {
                var scan = gate.Data ?? DataFolder.Scan(dataPath);
                gate = gate with { Data = scan };
                if (!scan.IsValid) return Refused("The data folder can't be used. " + scan.Describe(4));
                dataFingerprint = scan.Fingerprint;
            }

            // A build with no WebAssembly file of its own loads its engine from outside, so it is accepted only when that option is on.
            if (gate.Report.Manifest is { Builds.Count: 0 } && !outside.IsOn(OutsideOptions.NoWasm))
                return Refused("This build has no WebAssembly file of its own, because it loads its engine from outside. Turn on Build with no WebAssembly file under Outside access to accept it.");

            // The build (and the data folder, when there is one) an admin approved is still what is in the folder. Changing the app's outside access, name or category then needs no second approval:
            // the admin is on the Edit page pressing Save, with the statement that they may host the app ticked, and the choice is recorded with the audit entry. A build that is not the approved
            // one, or a new app, still has to be approved on the review, by its fingerprint (which also covers the outside access chosen).
            var buildApproved = existing is { RunsWith: RunsWith.AppFolder } && string.Equals(existing.AppFolder, path, LibraryPaths.Comparison)
                                && string.Equals(existing.BuildFingerprint, gate.Fingerprint, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(existing.DataFolder, dataPath, LibraryPaths.Comparison)
                                && string.Equals(existing.DataFingerprint, dataFingerprint, StringComparison.OrdinalIgnoreCase);
            var approvedNow = form.ApproveRewrittenBuild
                              || (form.ApproveBuild && string.Equals(form.Fingerprint?.Trim(), outside.ApprovalFor(gate.ApprovalFingerprint!), StringComparison.OrdinalIgnoreCase));
            if (!form.OperatorStated) return Refused(OperatorMissing);
            if (!buildApproved && !approvedNow) return new(null, null, gate, null, false);

            runsWith = RunsWith.AppFolder;
            fingerprint = gate.Fingerprint;
            if (dataPath is not null && gate.Data is { IsValid: true } checkedData && DataFolder.Signature(dataPath) is { } dataSignature)
                builds.MarkDataVerified(dataPath, checkedData.Fingerprint!, dataSignature, checkedData.Files);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(form.Provider)) return Refused("Choose what runs this app: its own build in the app folder, or a provider.");
            var choice = (await RunsWithOptionsAsync(ct)).FirstOrDefault(o => string.Equals(o.Id, form.Provider.Trim(), StringComparison.OrdinalIgnoreCase));
            if (choice is null) return Refused($"{RunsWithName(form.Provider.Trim())} is not offered here. Choose another, or turn it on under Providers.");
            if (!form.OperatorStated) return Refused(OperatorMissing);
            runsWith = choice.Id;
        }

        var category = await categories.NormalizeAsync(form.Category, ct);
        var now = clock.GetUtcNow();
        var item = existing ?? new LibraryItem { AddedAt = now, OwnerUserId = userId };
        var fingerprintChanged = !string.Equals(item.BuildFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase)
                                 || !string.Equals(item.DataFingerprint, dataFingerprint, StringComparison.OrdinalIgnoreCase)
                                 || !OutsideChoices.Parse(item.OutsideAccess).SameAs(outside);

        item.Name = name;
        item.Category = category;
        item.AppFolder = path;
        item.RunsWith = runsWith;
        item.BuildFingerprint = fingerprint;
        item.DataFolder = dataPath;
        item.DataFingerprint = dataFingerprint;
        item.OutsideAccess = outside.ToStored();
        if (fingerprint is not null && fingerprintChanged) { item.BuildApprovedAt = now; item.BuildApprovedByUserId = userId; }
        if (fingerprint is null) { item.BuildApprovedAt = null; item.BuildApprovedByUserId = null; }
        item.OperatorStatedAt = now;
        item.OperatorUserId = userId;
        item.LastCheckAt = now;
        item.LastCheckOutcome = TestOutcome.Passed;
        item.LastCheckMessage = fingerprint is null ? "The folder was found." : "The build is valid and matches the approved fingerprint.";
        if (existing is null) db.LibraryItems.Add(item);
        await db.SaveChangesAsync(ct);
        if (fingerprint is not null && signature is not null) builds.MarkVerified(path, fingerprint, signature);

        var build = fingerprint is null ? "" : $" (build {fingerprint[..8]}...{fingerprint[^4..]}{(fingerprintChanged ? ", approved now" : "")})";
        var details = $"{name}: folder {path}{(dataPath is null ? "" : $", data folder {dataPath}")}{(outside.IsEmpty ? "" : $", outside access: {string.Join(", ", outside.Options)}")}, runs with {RunsWithName(runsWith)}{build}; stated the right to host and serve it";
        return new(item.Id, null, null, details, existing is not null);
    }

    /// <summary>
    /// Changes only an app's name and category, which do not touch its approved build. Used when Edit is saved together with a change to the build's own values:
    /// the build is written again and approved on its own, but the name and category are not lost while that happens.
    /// </summary>
    public async Task<string?> UpdateDetailsAsync(int id, string? name, string? category, CancellationToken ct)
    {
        var item = await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return "That app isn't in the library.";
        name = name?.Trim() ?? "";
        if (name.Length == 0) return "The app needs a name.";
        if (name.Length > 160) return "The name can be at most 160 characters.";
        if (DisplayText.HasHiddenCharacters(name)) return DisplayText.HiddenCharactersMessage;
        item.Name = name;
        item.Category = await categories.NormalizeAsync(category, ct);
        await db.SaveChangesAsync(ct);
        return null;
    }

    private const string OperatorMissing = "Tick that you have the right to host this app and to serve it to the people who use this Helios.";

    /// <summary>Removes an app from the library. Never touches files.</summary>
    public async Task<bool> RemoveItemAsync(int id, CancellationToken ct)
    {
        var item = await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return false;

        // The statements people made about this app are kept (with its name on them); they just end here, since there is nothing left to open.
        var now = clock.GetUtcNow();
        await db.AppStatements.Where(s => s.ItemId == id && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now).SetProperty(x => x.EndReason, "The app was removed"), ct);
        db.LibraryItems.Remove(item);
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ---------------------------------------------------------------- checking

    /// <summary>
    /// Checks an app now: for its own build, every file against the manifest and the fingerprint against the approved one; for a provider, that the folder
    /// is still there. The result is saved on the app so its status stays honest. Returns the message, or null if the app is unknown.
    /// </summary>
    public async Task<(bool Passed, string Message)?> CheckAppAsync(int id, CancellationToken ct)
    {
        var item = await db.LibraryItems.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return null;

        bool passed;
        string message;
        if (!Directory.Exists(item.AppFolder))
            (passed, message) = (false, $"{item.AppFolder} isn't reachable on this host.");
        else if (item.RunsWith == RunsWith.AppFolder)
        {
            var signature = BundleSignature.Compute(item.AppFolder);
            var gate = BundleGate.Check(item.AppFolder, item.BuildFingerprint);
            if (gate.Outcome == GateOutcome.Ok && signature is not null && item.BuildFingerprint is not null) builds.MarkVerified(item.AppFolder, item.BuildFingerprint, signature);
            else builds.Forget(item.AppFolder);
            var dataProblem = item.DataFolder is null || gate.Outcome != GateOutcome.Ok ? null : CheckData(item);
            (passed, message) = gate.Outcome switch
            {
                GateOutcome.Ok when dataProblem is not null => (false, dataProblem),
                GateOutcome.Ok => (true, item.DataFolder is null ? "The build is valid and matches the approved fingerprint." : "The build and its data folder match the approved fingerprint."),
                GateOutcome.Changed or GateOutcome.NotApproved => (false, $"The build is valid but it {ChangedSinceApproval}. Edit the app to approve the new fingerprint."),
                _ => (false, "The build is not valid: " + gate.Report.Describe()),
            };
        }
        else (passed, message) = (true, "The folder was found.");

        item.LastCheckAt = clock.GetUtcNow();
        item.LastCheckOutcome = passed ? TestOutcome.Passed : TestOutcome.Failed;
        item.LastCheckMessage = message.Length > 2000 ? message[..2000] : message;
        await db.SaveChangesAsync(ct);
        return (passed, message);
    }

    /// <summary>The picture of both folders that tells whether either has been written to since the last full check: the build's signature, then the data folder's.</summary>
    public static string? ReviewSignature(string appFolder, string? dataFolder)
    {
        var build = BundleSignature.Compute(appFolder);
        if (dataFolder is null || build is null) return build;
        var data = DataFolder.Signature(dataFolder);
        return data is null ? null : build + "+" + data;
    }

    /// <summary>Reads the data folder in full and compares it with what was approved. Null when it matches (and remembers it); otherwise the reason in plain words.</summary>
    public string? CheckData(LibraryItem item)
    {
        var folder = item.DataFolder!;
        if (!Directory.Exists(folder)) return $"The data folder {folder} isn't reachable on this host.";
        var signature = DataFolder.Signature(folder);
        if (builds.IsDataVerified(folder, item.DataFingerprint, signature)) return null;
        var scan = DataFolder.Scan(folder);
        if (!scan.IsValid) { builds.ForgetData(folder); return "The data folder can't be used: " + scan.Describe(); }
        if (!string.Equals(scan.Fingerprint, item.DataFingerprint, StringComparison.OrdinalIgnoreCase)) { builds.ForgetData(folder); return $"The data folder {ChangedSinceApproval}. Edit the app to approve it again."; }
        if (signature is not null) builds.MarkDataVerified(folder, scan.Fingerprint!, signature, scan.Files);
        return null;
    }

    // ---------------------------------------------------------------- listing

    public async Task<IReadOnlyList<ItemRow>> ListItemsAsync(CancellationToken ct)
    {
        var items = await db.LibraryItems.AsNoTracking().ToListAsync(ct);
        var offered = (await RunsWithOptionsAsync(ct)).Select(o => o.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = items.Select(item => new ItemRow(item, RunsWithName(item.RunsWith), Status(item, offered))).ToList();

        // Sorting happens here, not in SQL, because SQLite can't order DateTimeOffset values.
        return rows.OrderBy(r => r.Item.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>One app with its status. Reads only that app (this runs for every file the app address serves), and looks up the providers only when the app needs one.</summary>
    public async Task<ItemRow?> FindItemAsync(int id, CancellationToken ct)
    {
        var item = await db.LibraryItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return null;
        var needsProvider = item.RunsWith is not null && item.RunsWith != RunsWith.AppFolder;
        var offered = needsProvider ? (await RunsWithOptionsAsync(ct)).Select(o => o.Id).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        return new ItemRow(item, RunsWithName(item.RunsWith), Status(item, offered));
    }

    /// <summary>A quick status from what is known, without reading every file: the last check, the folder, and what runs it.</summary>
    private StatusInfo Status(LibraryItem item, HashSet<string> offered)
    {
        // An app is either approved (it can be opened and is on the Library page) or it is not. The reason says what is missing.
        static StatusInfo NotApproved(string tone, string reason) => new("Not approved", tone, reason, false);

        if (!Directory.Exists(item.AppFolder))
            return NotApproved("bad", $"{item.AppFolder} isn't reachable on this host right now.");
        if (item.RunsWith is null)
            return NotApproved("warn", "This app was added before apps had their own folder. Edit it and choose what runs it.");

        if (item.RunsWith == RunsWith.AppFolder)
        {
            if (item.BuildFingerprint is null)
                return NotApproved("warn", "Its build has not been approved yet. Press Approve to review it.");
            // The manifest alone says whether this is still the approved build (cheap, remembered). Opening still reads and hashes every file.
            var current = builds.ManifestFingerprint(item.AppFolder);
            if (current is null)
                return NotApproved("bad", "The build's build.json is missing or isn't valid.");
            if (!string.Equals(current, item.BuildFingerprint.Trim(), StringComparison.OrdinalIgnoreCase))
                return NotApproved("warn", $"The build {ChangedSinceApproval}. Press Approve to review the new one.");
            if (item.DataFolder is not null)
            {
                if (!Directory.Exists(item.DataFolder)) return NotApproved("bad", $"The data folder {item.DataFolder} isn't reachable on this host right now.");
                if (item.DataFingerprint is null) return NotApproved("warn", "Its data folder has not been approved yet. Edit the app to review it.");
            }
            if (item.LastCheckOutcome == TestOutcome.Failed)
                return NotApproved(item.LastCheckMessage?.Contains(ChangedSinceApproval, StringComparison.Ordinal) == true ? "warn" : "bad", item.LastCheckMessage ?? "The last check failed.");
        }
        else if (!offered.Contains(item.RunsWith))
        {
            return NotApproved("warn", $"{RunsWithName(item.RunsWith)} is hidden or not installed. Turn it on under Providers, or edit the app.");
        }

        return new("Approved", "ok", "Its build is the one an admin approved, and its folder and what runs it are in place. It can be opened.", true);
    }
}
