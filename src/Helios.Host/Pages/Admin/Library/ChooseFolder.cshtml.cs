// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>
/// Admin-only: pick a folder on this host. A browser's own folder picker gives a page a handle, not a path, and the admin may be on another computer, so Helios
/// lists the host's folders itself (names only, never file contents) and hands the chosen path back to the Add page. It only reads folder names; nothing is
/// opened or saved here.
/// </summary>
public sealed class ChooseFolderModel(LibraryService library) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Path { get; set; }

    /// <summary>What the Add page was showing, handed back with the chosen folder so nothing typed there is lost.</summary>
    [BindProperty(SupportsGet = true)] public int? Id { get; set; }
    [BindProperty(SupportsGet = true)] public string? Name { get; set; }
    [BindProperty(SupportsGet = true)] public string? Category { get; set; }

    /// <summary>Which field the folder is for, "app" or "data", and what the other one holds now, so both come back to the Add page.</summary>
    [BindProperty(SupportsGet = true)] public string? Field { get; set; }
    [BindProperty(SupportsGet = true)] public string? Folder { get; set; }
    [BindProperty(SupportsGet = true)] public string? Data { get; set; }

    /// <summary>Where the picker was opened from: the Add page (the default), or the Build tab's "setup" or "project" field. It always goes back to that page.</summary>
    [BindProperty(SupportsGet = true)] public string? Return { get; set; }
    [BindProperty(SupportsGet = true)] public string? Setup { get; set; }
    [BindProperty(SupportsGet = true)] public string? Project { get; set; }

    private bool FromBuild => Return is "setup" or "project" or "setuppage";

    public bool ForData => string.Equals(Field, "data", StringComparison.OrdinalIgnoreCase);

    public FolderListing Listing { get; private set; } = null!;
    public IReadOnlyList<FolderEntry> Drives { get; private set; } = [];

    public void OnGet()
    {
        Listing = library.Browse(Path);
        Drives = Listing.Path is null ? [] : library.Browse(null).Folders;
    }

    /// <summary>The link to open a folder (or go up) while keeping what the Add page had.</summary>
    public string Open(string? path) => Url.Page("/Admin/Library/ChooseFolder", new { path, id = Id, name = Name, category = Category, field = ForData ? "data" : null, folder = Folder, data = Data, @return = Return, setup = Setup, project = Project })!;

    /// <summary>The link back to the Add page with the folder chosen.</summary>
    public string Use(string path) => Return == "setuppage" ? Url.Page("/Admin/Library/SetUp", new { folder = path })!
        : FromBuild
        ? Url.Page("/Admin/Library/Build", new { setup = Return == "setup" ? path : Setup, project = Return == "project" ? path : Project })!
        : Url.Page("/Admin/Library/Add", new { id = Id, folder = ForData ? Folder : path, data = ForData ? path : Data, name = Name, category = Category })!;

    public string Cancel() => Return == "setuppage" ? Url.Page("/Admin/Library/SetUp", new { folder = Setup })!
        : FromBuild
        ? Url.Page("/Admin/Library/Build", new { setup = Setup, project = Project })!
        : Url.Page("/Admin/Library/Add", new { id = Id, folder = Folder, data = Data, name = Name, category = Category })!;
}
