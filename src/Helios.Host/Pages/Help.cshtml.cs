// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages;

/// <summary>
/// Help: one page for every signed-in person that explains each feature Helios has today (doc/design/help.html). Admins also see a short guide to the
/// admin pages; a member does not. When a feature is added or changed, the matching section changes in the same commit.
/// </summary>
public sealed class HelpModel : PageModel
{
    public bool IsAdmin => User.Is(HeliosClaims.IsAdmin);
}
