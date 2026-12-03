// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Helios.Host.Library;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library.Providers;

/// <summary>Admin-only: every provider change (download and check, approve and install, switch version) happens here.</summary>
public sealed class InstallModel(
    ProviderInstaller installer,
    PreparedInstallStore store,
    IReadOnlyList<LoadedProvider> providers,
    Helios.Host.Audit.AuditLog audit) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? PreparedId { get; set; }
    [BindProperty] public bool Approve { get; set; }

    public PreparedInstall? Prepared { get; private set; }
    /// <summary>The exact GitHub project the file came from, shown so an admin can compare it with the provider's official page.</summary>
    public string? Repo => providers.FirstOrDefault(p => p.Manifest.Id == Prepared?.ProviderId)?.Manifest.Source.Repo;
    public string ProviderName => providers.FirstOrDefault(p => p.Manifest.Id == Prepared?.ProviderId)?.Manifest.DisplayName ?? Prepared?.ProviderId ?? "";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        return Load() ? Page() : Back(error: "That download is no longer waiting. Start the install again.");
    }

    public async Task<IActionResult> OnPostPrepareAsync(string id, CancellationToken ct)
    {
        var provider = providers.FirstOrDefault(p => p.Manifest.Id == id);
        if (provider is null) return Back(error: "That provider isn't configured on this host.");
        if (!provider.IsCompatible) return Back(error: $"{provider.Manifest.DisplayName} can't be installed here: {string.Join(" ", provider.Problems)}");

        try
        {
            var info = await installer.PrepareAsync(provider.Manifest, ProviderManifestLoader.CurrentPlatform(), version: null, ct);
            return RedirectToPage(new { preparedId = info.PreparedId });
        }
        catch (InstallException ex)
        {
            return Back(error: ex.Message);
        }
        catch (HttpRequestException)
        {
            return Back(error: "Couldn't reach the download site. Check the connection and try again.");
        }
    }

    public async Task<IActionResult> OnPostCommitAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(PreparedId)) return Back(error: "That download is no longer waiting. Start the install again.");

        try
        {
            var installed = await installer.CommitAsync(PreparedId, Approve, User.UserId(), ct);
            if (installed.Integrity == Helios.Domain.IntegrityLevel.PublisherChecksum)
                await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Providers, "Installed a provider", $"{installed.ProviderId} {installed.Version}, checksum matched the publisher's");
            else
                await audit.WarnAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Providers, "Approved an install with no publisher checksum", $"{installed.ProviderId} {installed.Version}, fingerprint {installed.Sha256[..4]}...{installed.Sha256[^4..]} saved");
            return Back(message: $"Installed {installed.ProviderId} {installed.Version} and made it the current version.");
        }
        catch (InstallException ex) when (ex.Failure == InstallFailure.ApprovalRequired)
        {
            // Nothing was installed and the download is still waiting, so show the page again with the reason.
            ModelState.AddModelError(string.Empty, "Tick the box to approve this exact file, or cancel.");
            return Load() ? Page() : Back(error: "That download is no longer waiting. Start the install again.");
        }
        catch (InstallException ex)
        {
            return Back(error: ex.Message);
        }
    }

    public IActionResult OnPostCancel()
    {
        if (!string.IsNullOrEmpty(PreparedId)) installer.Cancel(PreparedId);
        return Back(message: "The download was discarded.");
    }

    public async Task<IActionResult> OnPostPinAsync(string id, string version, bool pinned, CancellationToken ct)
    {
        try
        {
            await installer.SetPinnedAsync(id, version, pinned, ct);
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Providers, pinned ? "Pinned a provider version" : "Unpinned a provider version", $"{id} {version}");
            return Back(message: pinned
                ? $"{id} {version} is pinned. Helios won't install a newer version or switch away until you unpin it."
                : $"{id} {version} is unpinned.");
        }
        catch (InstallException ex)
        {
            return Back(error: ex.Message);
        }
    }

    public async Task<IActionResult> OnPostRemoveAsync(string id, string version, CancellationToken ct)
    {
        try
        {
            await installer.RemoveAsync(id, version, ct);
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Providers, "Removed a provider version", $"{id} {version}");
            return Back(message: $"Removed {id} {version}. Its files were deleted; apps and game files were not touched.");
        }
        catch (InstallException ex)
        {
            return Back(error: ex.Message);
        }
    }

    public async Task<IActionResult> OnPostCurrentAsync(string id, string version, CancellationToken ct)
    {
        try
        {
            await installer.SetCurrentAsync(id, version, ct);
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Providers, "Switched provider version", $"{id} {version} is now current");
            return Back(message: $"{id} {version} is now the current version.");
        }
        catch (InstallException ex)
        {
            return Back(error: ex.Message);
        }
    }

    private bool Load()
    {
        Prepared = PreparedId is null ? null : store.Find(PreparedId);
        return Prepared is not null;
    }

    private IActionResult Back(string? message = null, string? error = null)
    {
        if (message is not null) TempData["Message"] = message;
        if (error is not null) TempData["Error"] = error;
        return RedirectToPage("/Admin/Library/Providers/Index");
    }
}
