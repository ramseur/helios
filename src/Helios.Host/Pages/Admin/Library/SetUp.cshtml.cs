// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>
/// Admin-only: Set up a folder as an app. Helios reads a folder that holds a ready-made web app, fills in what it can, and asks only what it cannot know (name, version, who made it,
/// the license and its links). One tick lets it write <c>build.json</c> in the folder; nothing is copied. The work runs in the background (<see cref="PackJobs"/>) and goes on to the review.
/// </summary>
public sealed class SetUpModel(LibraryService library, PackJobs packs, TimeProvider clock) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Folder { get; set; }
    [BindProperty(SupportsGet = true)] public bool Again { get; set; }

    /// <summary>Set when the build is being changed from an app's Edit page: the review that follows is that app's.</summary>
    [BindProperty(SupportsGet = true)] public int? Edit { get; set; }

    [BindProperty] public string? Name { get; set; }
    [BindProperty] public string? Version { get; set; }
    [BindProperty] public string? Publisher { get; set; }
    [BindProperty] public string? SourceUrl { get; set; }
    [BindProperty] public string? License { get; set; }
    [BindProperty] public string? TermsUrl { get; set; }
    [BindProperty] public string? Entry { get; set; }
    [BindProperty] public string? Wasm { get; set; }
    [BindProperty] public string? Notices { get; set; }
    [BindProperty] public string? Network { get; set; }
    [BindProperty] public string? Arguments { get; set; }
    [BindProperty] public bool Write { get; set; }

    public FolderFinding? Found { get; private set; }
    public string? Error { get; private set; }

    public IActionResult OnGet()
    {
        if (!Load()) return Page();
        if (Found!.HasBuildJson && !Again) return RedirectToPage("/Admin/Library/Add", new { folder = Found.Root, name = Found.SuggestedName });   // it already says what it is: go to the review

        // Coming back to change the answers of a set-up that did not finish: everything is still filled in.
        if (packs.Current is { IsRunning: false } job && string.Equals(job.Form.Folder, Found.Root, StringComparison.OrdinalIgnoreCase))
        {
            var f = job.Form;
            (Name, Version, Publisher, SourceUrl, License, TermsUrl, Entry, Wasm, Notices, Network, Arguments) = (f.Name, f.Version, f.Publisher, f.SourceUrl, f.License, f.TermsUrl, f.Entry, f.Wasm, f.Notices, f.Network, f.Arguments);
        }
        else
        {
            Name = Found.SuggestedName;
            Version = clock.GetLocalNow().ToString("yyyy-MM-dd");
            Entry = Found.Pages.FirstOrDefault();
            Wasm = Found.Wasm.FirstOrDefault()?.Path;
            Notices = Found.Notices.FirstOrDefault();
        }

        return Page();
    }

    public IActionResult OnPostStart()
    {
        if (!Load()) return Page();
        if (!Write) { Error = "Tick the box to let Helios add build.json to the folder."; return Page(); }

        var form = new PackForm(Found!.Root, Name ?? "", Version ?? "", Publisher, SourceUrl, License ?? "", TermsUrl, Entry ?? "", Wasm, Notices, Network, Arguments, Edit);
        if (PackJobs.Problem(form, Found) is { } problem) { Error = problem; return Page(); }
        if (packs.Start(form, User.Identity!.Name) is { } busy) { Error = busy; return Page(); }
        return RedirectToPage("/Admin/Library/Build");
    }

    private bool Load()
    {
        var check = library.CheckFolder(Folder);
        if (check.Path is null) { Error = check.Error; return false; }
        Folder = check.Path;
        Found = FolderScan.Scan(check.Path);
        if (Found.Problem is { } problem) Error = problem;
        return Found.Problem is null;
    }

    public string Size(long bytes) => KeptEstimate.Text(bytes);
    public static string WasmLabel(FoundWasm w) => $"{w.Path} ({w.Bits}-bit)";
}
