// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Helios.Providers;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library.Providers;

/// <summary>Admin-only: install, watch, approve, cancel and remove a framework (Emscripten). The work itself is in <see cref="FrameworkInstaller"/>.</summary>
public sealed class FrameworkModel(
    FrameworkInstaller installer, IReadOnlyList<LoadedProvider> providers, IInstallRecordStore installs, InstallerOptions options,
    Helios.Host.Audit.AuditLog audit) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Id { get; set; }

    public LoadedProvider? Provider { get; private set; }
    public FrameworkJob? Job { get; private set; }
    public SpaceCheck? Space { get; private set; }
    public string? CannotInstall { get; private set; }
    public IReadOnlyList<InstalledProviderVersion> Installed { get; private set; } = [];

    /// <summary>True while a page should keep refreshing itself to show progress.</summary>
    public bool Watching => Job?.IsRunning == true;

    private LoadedProvider? Find() => providers.FirstOrDefault(p =>
        p.Manifest is { Role: ProviderRoles.Framework, Framework: not null } && string.Equals(p.Manifest.Id, Id, StringComparison.OrdinalIgnoreCase));

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct)) return NotFound();
        return Page();
    }

    public async Task<IActionResult> OnPostStartAsync(CancellationToken ct)
    {
        var provider = Find();
        if (provider is null) return NotFound();
        try
        {
            await installer.StartAsync(provider.Manifest, ProviderManifestLoader.CurrentPlatform(), User.Identity!.Name, ct);
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Providers, "Started a framework download", $"{provider.Manifest.DisplayName} {provider.Manifest.Framework!.Version}");
        }
        catch (InstallException ex) { TempData["Error"] = ex.Message; }
        return RedirectToPage(new { id = provider.Manifest.Id });
    }

    public async Task<IActionResult> OnPostApproveAsync()
    {
        var provider = Find();
        if (provider is null) return NotFound();
        try
        {
            installer.Approve(User.Identity!.Name, User.UserId());
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Providers, "Approved a framework install", $"{provider.Manifest.DisplayName} {provider.Manifest.Framework!.Version}: the downloaded files matched the checksums shipped with Helios");
        }
        catch (InstallException ex) { TempData["Error"] = ex.Message; }
        return RedirectToPage(new { id = provider.Manifest.Id });
    }

    public IActionResult OnPostCancel()
    {
        var provider = Find();
        if (provider is null) return NotFound();
        installer.Cancel();
        return RedirectToPage(new { id = provider.Manifest.Id });
    }

    public async Task<IActionResult> OnPostRemoveAsync(string version, CancellationToken ct)
    {
        var provider = Find();
        if (provider is null) return NotFound();
        try
        {
            await installer.RemoveAsync(provider.Manifest.Id, version, User.Identity!.Name, ct);
            TempData["Message"] = $"Removed {provider.Manifest.DisplayName} {version}. Apps already built keep working because they are plain files.";
        }
        catch (InstallException ex) { TempData["Error"] = ex.Message; }
        return RedirectToPage(new { id = provider.Manifest.Id });
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        Provider = Find();
        if (Provider is null) return false;
        var info = Provider.Manifest.Framework!;
        var platform = ProviderManifestLoader.CurrentPlatform();
        Installed = await installs.ListAsync(Provider.Manifest.Id, ct);
        Space = FrameworkSpace.Check(info, Provider.Manifest.Id, options.Frameworks, platform);
        CannotInstall = Installed.Count > 0 ? null : FrameworkInstaller.WhyNot(Provider.Manifest, platform, Space);
        var job = installer.Current;
        Job = job is not null && job.ProviderId == Provider.Manifest.Id ? job : null;
        return true;
    }
}
