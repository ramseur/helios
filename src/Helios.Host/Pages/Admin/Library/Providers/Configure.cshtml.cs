// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Audit;
using Helios.Host.Library;
using Helios.Providers;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library.Providers;

/// <summary>
/// Admin-only: how a provider behaves on this host. A built-in engine (WebAssembly) is offered or hidden in the Runs with list;
/// a framework (Emscripten) is allowed or not for Build from source.
/// </summary>
public sealed class ConfigureModel(ProviderSettingsService settings, AuditLog audit,
    IReadOnlyList<LoadedProvider> loaded, InstallerOptions installer) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Id { get; set; }
    [BindProperty] public bool Offered { get; set; }

    public BuiltInProvider? Provider { get; private set; }
    public LoadedProvider? Tool { get; private set; }
    public SpaceCheck? Space { get; private set; }
    public string Name => Provider?.Name ?? Tool?.Manifest.DisplayName ?? "";

    private bool Find()
    {
        Provider = BuiltInProviders.Find(Id);
        if (Provider is null)
            Tool = loaded.FirstOrDefault(p => p.Manifest is { Role: ProviderRoles.Framework, Framework: not null } && string.Equals(p.Manifest.Id, Id, StringComparison.OrdinalIgnoreCase));
        return Provider is not null || Tool is not null;
    }

    private string ProviderId => Provider?.Id ?? Tool!.Manifest.Id;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!Find()) return NotFound();
        Offered = await settings.IsOfferedAsync(ProviderId, ct);
        if (Tool is not null) Space = FrameworkSpace.Check(Tool.Manifest.Framework!, ProviderId, installer.Frameworks, ProviderManifestLoader.CurrentPlatform());
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken ct)
    {
        if (!Find()) return NotFound();

        if (await settings.SetOfferedAsync(ProviderId, Offered, ct))
        {
            var what = Tool is null
                ? $"{(Offered ? "offered" : "hidden")} in the Runs with list"
                : $"{(Offered ? "allowed" : "not allowed")} for Build from source";
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Providers, "Changed a provider's settings", $"{Name}: {what}");
            TempData["Message"] = Tool is null
                ? $"Saved. {Name} is now {(Offered ? "offered" : "hidden")} when adding or editing an app."
                : $"Saved. Builds {(Offered ? "may" : "may not")} use {Name}.";
        }
        else TempData["Message"] = "Nothing changed.";

        return RedirectToPage(new { id = ProviderId });
    }
}
