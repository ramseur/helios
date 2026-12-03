// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Audit;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>Admin-only: the categories apps are filed under. Add, rename, move apps between them, and remove empty ones.</summary>
public sealed class CategoriesModel(CategoryService categories, AuditLog audit) : PageModel
{
    [BindProperty] public string? NewName { get; set; }

    public IReadOnlyList<CategoryRow> Rows { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) => await LoadAsync(ct);

    public async Task<IActionResult> OnPostAddAsync(CancellationToken ct)
    {
        var error = await categories.AddAsync(NewName, ct);
        if (error is null)
        {
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Library, "Added a category", NewName?.Trim());
            TempData["Message"] = "Category added.";
            return RedirectToPage();
        }

        ModelState.AddModelError(nameof(NewName), error);
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRenameAsync(int id, string? name, CancellationToken ct)
    {
        var before = (await categories.ListAsync(ct)).FirstOrDefault(r => r.Category.Id == id)?.Category.Name;
        var error = await categories.RenameAsync(id, name, ct);
        if (error is null)
        {
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Library, "Renamed a category", $"{before} to {name?.Trim()}");
            TempData["Message"] = "Renamed. Apps in it moved with the new name.";
        }
        else TempData["Error"] = error;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostMoveAsync(int id, int to, CancellationToken ct)
    {
        var rows = await categories.ListAsync(ct);
        var error = await categories.MoveAppsAsync(id, to, ct);
        if (error is null)
        {
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Library, "Moved apps to another category",
                $"{rows.FirstOrDefault(r => r.Category.Id == id)?.Category.Name} to {rows.FirstOrDefault(r => r.Category.Id == to)?.Category.Name}");
            TempData["Message"] = "Apps moved.";
        }
        else TempData["Error"] = error;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveAsync(int id, CancellationToken ct)
    {
        var before = (await categories.ListAsync(ct)).FirstOrDefault(r => r.Category.Id == id)?.Category.Name;
        var error = await categories.DeleteAsync(id, ct);
        if (error is null)
        {
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Library, "Removed a category", before);
            TempData["Message"] = "Category removed.";
        }
        else TempData["Error"] = error;
        return RedirectToPage();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Rows = await categories.ListAsync(ct);
    }
}
