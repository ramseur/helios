// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;

namespace Helios.Tests.Integration;

/// <summary>The folder picker (plan W16 step 3a): an admin-only page that lists the host's folders, names only, and hands the chosen path back to the Add page.</summary>
public sealed partial class PageTests
{
    private const string Choose = "/Admin/Library/ChooseFolder";

    private static string Q(string value) => Uri.EscapeDataString(value);

    [Fact]
    public async Task The_picker_lists_folder_names_and_how_many_files_each_holds_but_never_a_file_name()
    {
        var apps = LibraryHost();
        File.WriteAllText(Path.Combine(apps, "loose-file-name.txt"), "x");
        var admin = await SetUpAdminAsync();

        var page = await GetAsync(admin, $"{Choose}?path={Q(apps)}");
        Assert.Contains("Hollow Meridian", page);
        Assert.Contains("Pixel Bundle", page);
        Assert.DoesNotContain("loose-file-name.txt", page);     // only folders are listed
        Assert.DoesNotContain("data.bin", page);
        Assert.Contains($"Folders in {apps}", page);
        Assert.Contains("this host", page, StringComparison.OrdinalIgnoreCase);

        // the folder itself can be chosen, and the choice goes back to the Add page with the path
        var use = Regex.Match(page, "<a class=\"btn primary\" href=\"([^\"]+)\">Use ").Groups[1].Value;
        Assert.StartsWith("/Admin/Library/Add?", WebUtility.HtmlDecode(use));
        Assert.Contains("folder=" + Q(apps), WebUtility.HtmlDecode(use), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_top_of_the_picker_lists_drives_and_cannot_be_chosen_and_nor_can_the_top_of_a_drive()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();

        var top = await GetAsync(admin, Choose);
        Assert.Contains("Drives on this host", top);
        Assert.Contains(Path.GetPathRoot(apps)!, WebUtility.HtmlDecode(top));
        Assert.DoesNotContain("btn primary", top);                                  // nothing to choose at the very top

        var drive = await GetAsync(admin, $"{Choose}?path={Q(Path.GetPathRoot(apps)!)}");
        Assert.DoesNotContain("btn primary", drive);                                // listed, but "the top of a drive" is not a folder to use
        Assert.Contains("top of a drive", drive);
    }

    [Fact]
    public async Task System_folders_are_not_listed_or_entered_and_hidden_folders_are_not_offered()
    {
        var apps = LibraryHost();
        var hidden = Directory.CreateDirectory(Path.Combine(apps, "Secret Stash"));
        hidden.Attributes |= FileAttributes.Hidden;
        var admin = await SetUpAdminAsync();

        var listing = await GetAsync(admin, $"{Choose}?path={Q(apps)}");
        Assert.DoesNotContain("Secret Stash", listing);

        var system = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : "/etc";
        var page = await GetAsync(admin, $"{Choose}?path={Q(system)}");
        Assert.Contains("does not list system folders", page);
        Assert.DoesNotContain("btn primary", page);

        // a path that is not a folder, or not a full path, says so and shows the drives instead
        Assert.Contains("not a full folder path", await GetAsync(admin, $"{Choose}?path={Q("relative\folder")}"));
        Assert.Contains("doesn&#x27;t exist", await GetAsync(admin, $"{Choose}?path={Q(Path.Combine(apps, "No Such Folder"))}"));
    }

    [Fact]
    public async Task The_picker_is_admin_only()
    {
        LibraryHost();
        var response = await Browser().GetAsync(Choose);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task The_add_page_asks_for_the_folder_with_the_picker_and_comes_back_with_the_choice_and_what_was_typed()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();

        var form = await GetAsync(admin, AddApp);
        var folderInput = Regex.Match(form, "<input id=\"FolderPath\"[^>]*>").Value;
        Assert.Contains("readonly", folderInput);                                   // not typed: chosen with the picker
        Assert.Contains("Choose folder", form);
        Assert.Contains(">Engine<", form);

        // back from the picker: the folder, the name and the category are all there
        var back = await GetAsync(admin, $"{AddApp}?folder={Q(Path.Combine(apps, "Hollow Meridian"))}&name={Q("Hollow Meridian")}&category=Game");
        Assert.Contains(WebUtility.HtmlEncode(Path.Combine(apps, "Hollow Meridian")), back);
        Assert.Contains("value=\"Hollow Meridian\"", back);
        Assert.Matches("<option value=\"Game\" selected", Regex.Match(back, "<select id=\"Category\".*?</select>", RegexOptions.Singleline).Value);

        // and the next time it is opened the picker starts beside the chosen folder, with the same name and category carried along
        Assert.Matches("data-choose-folder[^>]*href=\"[^\"]*path=", back);

        // Cancel in the picker keeps what was typed and no folder
        var cancelled = await GetAsync(admin, $"{AddApp}?name={Q("Half Typed")}&category=Game");
        Assert.Contains("value=\"Half Typed\"", cancelled);
    }

    [Fact]
    public async Task A_folder_with_its_own_build_comes_back_ticked_to_run_with_it_and_a_plain_folder_does_not()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();

        var withBuild = await GetAsync(admin, $"{AddApp}?folder={Q(Path.Combine(apps, "Pixel Bundle"))}&name=Pixel");
        Assert.Matches("name=\"UseAppFolder\"[^>]*checked", withBuild);
        var plain = await GetAsync(admin, $"{AddApp}?folder={Q(Path.Combine(apps, "Hollow Meridian"))}&name=Hollow");
        Assert.DoesNotMatch("name=\"UseAppFolder\"[^>]*checked", plain);
    }
}
