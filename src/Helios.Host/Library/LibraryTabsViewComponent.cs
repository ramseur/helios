// SPDX-License-Identifier: BUSL-1.1
using Microsoft.AspNetCore.Mvc;

namespace Helios.Host.Library;

/// <summary>
/// The Apps, Catalog, Build, Providers and Categories tabs at the top of every Manage Library page, with their counts. It reads the counts itself, so a page
/// only says which tab is current and can't forget to load them.
/// </summary>
public sealed class LibraryTabsViewComponent(LibraryService library, CatalogService catalog) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync(string active) =>
        View(new LibraryTabsModel(active, (await library.CountsAsync(HttpContext.RequestAborted)) with { Catalog = catalog.Count }));
}
