// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Library;
using Helios.Providers.Runtime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library.Providers;

/// <summary>Admin-only provider management. Every change is made through <see cref="InstallModel"/>.</summary>
public sealed class IndexModel(IReadOnlyList<LoadedProvider> providers, IInstallRecordStore installs, ProviderUpdateService updates, UpdateNotices notices, ProviderSettingsService settings, Helios.Providers.Runtime.Install.InstallerOptions installer) : PageModel
{
    public IReadOnlyList<ProviderRow> Rows { get; private set; } = [];
    public IReadOnlyDictionary<string, bool> Offered { get; private set; } = new Dictionary<string, bool>();

    public IReadOnlyDictionary<string, SpaceCheck> Space { get; private set; } = new Dictionary<string, SpaceCheck>();

    public UpdateNotice? NoticeFor(string providerId) => notices.Get(providerId);

    public async Task OnGetAsync(CancellationToken ct)
    {
        Rows = await ProviderListing.LoadAsync(providers, installs, ct);
        var offered = new Dictionary<string, bool>();
        foreach (var provider in BuiltInProviders.All) offered[provider.Id] = await settings.IsOfferedAsync(provider.Id, ct);
        var space = new Dictionary<string, SpaceCheck>();
        foreach (var row in Rows.Where(r => r.Provider.Manifest is { Role: Helios.Providers.ProviderRoles.Framework, Framework: not null }))
        {
            var id = row.Provider.Manifest.Id;
            offered[id] = await settings.IsOfferedAsync(id, ct);
            space[id] = FrameworkSpace.Check(row.Provider.Manifest.Framework!, id, installer.Frameworks, ProviderManifestLoader.CurrentPlatform());
        }
        Offered = offered;
        Space = space;
    }

    /// <summary>Asks each provider's release page for its newest version. Only when an admin presses the button.</summary>
    public async Task<IActionResult> OnPostCheckAsync(CancellationToken ct)
    {
        await updates.CheckAsync(providers, ProviderManifestLoader.CurrentPlatform(), ct);
        TempData["Message"] = "Checked the release pages. Results are shown on each provider.";
        return RedirectToPage();
    }
}
