// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Helios.Providers.Runtime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin;

/// <summary>The landing page of the Admin section: a few real numbers and links, nothing editable.</summary>
public sealed class IndexModel(
    AccountService accounts,
    IReadOnlyList<LoadedProvider> providers,
    IInstallRecordStore installs,
    LibraryService library,
    HostInfo host,
    Helios.Data.HeliosDbContext db,
    Helios.Host.Audit.AuditLog audit,
    CertificateStore certificates,
    AppCompression compression,
    DownloadSettingsStore downloads) : PageModel
{
    public LibraryCounts Counts { get; private set; } = new(0, 0);
    public int UserCount { get; private set; }
    public int UsersNotAccepted { get; private set; }
    public IReadOnlyList<string> InstalledProviderNames { get; private set; } = [];
    public bool HttpsOn => certificates.Current is not null;
    public int AuditCount { get; private set; }
    public int AuditKeepDays { get; private set; }
    /// <summary>Notices and problems in the last 24 hours (warnings, errors, failed sign-ins), so they are seen without opening the log.</summary>
    public int AttentionToday { get; private set; }
    public HostInfo Host => host;

    /// <summary>What Helios keeps on this computer to send apps' downloads smaller, and its limit.</summary>
    public long KeptBytes { get; private set; }
    public int KeptFiles { get; private set; }
    public long KeptLimit => compression.Limit;
    /// <summary>Whether people's browsers may keep apps' big downloads on their own devices.</summary>
    public bool KeepInBrowsers { get; private set; }
    public static string Size(long bytes) => FrameworkSpace.Size(bytes);
    public string Platform => ProviderManifestLoader.CurrentPlatform();

    public async Task OnGetAsync(CancellationToken ct)
    {
        (KeptBytes, KeptFiles) = compression.Usage();
        KeepInBrowsers = downloads.Current.KeepInBrowsers;
        Counts = await library.CountsAsync(ct);
        var users = await accounts.ListUsersAsync(ct);
        UserCount = users.Count;
        UsersNotAccepted = users.Count(u => !u.TermsAccepted);
        AuditCount = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(db.AuditEntries, ct);
        AuditKeepDays = await audit.RetentionDaysAsync(db, ct);
        AttentionToday = await audit.AttentionTodayAsync(db, ct);

        var current = (await installs.ListAllAsync(ct)).Where(r => r.IsCurrent).ToList();
        InstalledProviderNames = current
            .Select(r => $"{providers.FirstOrDefault(p => p.Manifest.Id == r.ProviderId)?.Manifest.DisplayName ?? r.ProviderId} {r.Version}")
            .ToList();
    }

    /// <summary>Removes the compressed copies kept on this computer. They are made again as apps ask for files, so nothing is lost but disk space.</summary>
    public async Task<IActionResult> OnPostClearCopiesAsync()
    {
        var (bytes, files) = compression.Usage();
        compression.Clear();
        await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Settings, "Cleared the compressed copies", $"{files} files, {Size(bytes)}");
        TempData["Message"] = $"Cleared {Size(bytes)} of compressed copies ({files} {(files == 1 ? "file" : "files")}). They are made again as apps ask for files.";
        return RedirectToPage(null, null, "downloads");
    }

    /// <summary>Whether people's browsers may keep apps' big downloads on their devices. Applies to the next app that is opened.</summary>
    public async Task<IActionResult> OnPostSaveDownloadsAsync(bool keepInBrowsers)
    {
        downloads.Update(s => s.KeepInBrowsers = keepInBrowsers);
        await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Settings, keepInBrowsers ? "Let browsers keep downloads" : "Stopped browsers keeping downloads", null);
        TempData["Message"] = keepInBrowsers
            ? "Saved. Browsers may keep an app's big downloads on each person's device, starting with the next app that is opened."
            : "Saved. Browsers keep nothing of an app's downloads, starting with the next app that is opened. What they already hold stays until the person clears it on the Launch page or in the browser.";
        return RedirectToPage(null, null, "downloads");
    }
}
