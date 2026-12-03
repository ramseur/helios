// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

/// <summary>
/// The categories every host starts with. Admins can rename, add and remove categories in Manage Library; the live list is in the
/// database (see <c>CategoryService</c>). A category is what people see; the system an app was made for (such as PS5) stays internal.
/// </summary>
public static class LibraryCategories
{
    public const string App = "App";
    public const string Game = "Game";
}
