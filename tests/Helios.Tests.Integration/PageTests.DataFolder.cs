// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Helios.Apps;

namespace Helios.Tests.Integration;

/// <summary>An app's optional data folder (plan W16 step 2): a second folder on the host, served read-only under /data/, approved with the build by one fingerprint.</summary>
public sealed partial class PageTests
{
    private static readonly byte[] PakBytes = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7 % 251)).ToArray();

    /// <summary>A data folder the way a game install looks: nested folders, a big-ish file, a hidden file and a dot-file that must not be served.</summary>
    private static string WriteDataFolder(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "base"));
        File.WriteAllBytes(Path.Combine(folder, "base", "pak0.pak"), PakBytes);
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "game data");
        File.WriteAllText(Path.Combine(folder, ".secret"), "dot files are never served");
        var hidden = Path.Combine(folder, "hidden.cfg");
        File.WriteAllText(hidden, "hidden by the system");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        return folder;
    }

    private static string CombinedFingerprint(string appFolder, string dataFolder) =>
        DataFolder.Combine(BundleGate.Check(appFolder, null).Fingerprint!, DataFolder.Scan(dataFolder).Fingerprint!);

    private async Task<int> AddAppWithDataAsync(HttpClient admin, string name, string appFolder, string dataFolder)
    {
        var r = await SaveAppAsync(admin, ("Name", name), ("Category", "App"), ("FolderPath", appFolder), ("DataFolder", dataFolder), ("UseAppFolder", "true"), ("Operator", "true"),
            ("ApproveBuild", "true"), ("Fingerprint", CombinedFingerprint(appFolder, dataFolder)));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var id = (await ItemsAsync()).Single(i => i.Name == name).Id;
        await StateAsync(admin, id);
        return id;
    }

    [Fact]
    public async Task A_data_folder_is_served_read_only_under_data_with_ranges_and_hidden_files_and_escapes_are_not_found()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var app = WritePageBundle(Path.Combine(apps, "Engine"), withBootList: false);
        var data = WriteDataFolder(Path.Combine(apps, "Game Install"));
        File.WriteAllText(Path.Combine(apps, "outside.txt"), "not in either folder");
        var id = await AddAppWithDataAsync(admin, "Engine", app, data);

        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];

        var whole = await admin.GetAsync(baseUrl + "/data/base/pak0.pak");
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(PakBytes, await whole.Content.ReadAsByteArrayAsync());                     // the owner's own bytes, from where they are

        using var ranged = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/data/base/pak0.pak");
        ranged.Headers.Range = new RangeHeaderValue(100, 199);
        var part = await admin.SendAsync(ranged);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(PakBytes[100..200], await part.Content.ReadAsByteArrayAsync());

        Assert.Equal("game data", await admin.GetStringAsync(baseUrl + "/data/readme.txt"));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(baseUrl + "/app/index.html")).StatusCode);   // the app's own files are served as before

        foreach (var refused in new[] { "/data/.secret", "/data/hidden.cfg", "/data/nothing.bin", "/data/../outside.txt", "/data/%2e%2e/outside.txt", "/data/base/../../outside.txt", "/data/base", "/data/", "/data" })
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(baseUrl + refused)).StatusCode);

        // a file that appears in the folder after it was checked is not served until the folder is checked and approved again
        File.WriteAllText(Path.Combine(data, "added-later.txt"), "new");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(baseUrl + "/data/added-later.txt")).StatusCode);
    }

    [Fact]
    public async Task An_app_without_a_data_folder_has_no_data_address()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var app = WritePageBundle(Path.Combine(apps, "Plain"), withBootList: false);
        Directory.CreateDirectory(Path.Combine(app, "data"));
        File.WriteAllText(Path.Combine(app, "data", "inside.txt"), "a folder named data inside the app is not a data folder");
        var id = await AddBundleAppAsync(admin, "Plain", app);

        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(baseUrl + "/data/inside.txt")).StatusCode);
    }

    [Fact]
    public async Task The_build_and_its_data_folder_are_approved_together_by_one_fingerprint_shown_with_what_was_found()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var app = WritePageBundle(Path.Combine(apps, "Engine"), withBootList: false);
        var data = WriteDataFolder(Path.Combine(apps, "Game Install"));

        var review = await SaveAppAsync(admin, ("Name", "Engine"), ("Category", "App"), ("FolderPath", app), ("DataFolder", data), ("UseAppFolder", "true"), ("Operator", "true"));
        var page = await review.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);                                      // shown for approval, nothing saved
        Assert.Contains("Data folder: 2 files", page);                                            // pak0.pak and readme.txt: the dot file and the hidden file are left out
        Assert.Contains("read-only under <code>/data/</code>", page);
        var combined = CombinedFingerprint(app, data);
        Assert.Contains($"name=\"Fingerprint\" value=\"{combined}\"", page);                     // one fingerprint for both
        Assert.Empty(await ItemsAsync());

        // the build's fingerprint alone does not approve an app that has a data folder
        var buildOnly = await SaveAppAsync(admin, ("Name", "Engine"), ("Category", "App"), ("FolderPath", app), ("DataFolder", data), ("UseAppFolder", "true"), ("Operator", "true"),
            ("ApproveBuild", "true"), ("Fingerprint", BundleGate.Check(app, null).Fingerprint!));
        Assert.Equal(HttpStatusCode.OK, buildOnly.StatusCode);
        Assert.Empty(await ItemsAsync());

        await AddAppWithDataAsync(admin, "Engine", app, data);
        var item = Assert.Single(await ItemsAsync());
        Assert.Equal(data, item.DataFolder);
        Assert.Equal(DataFolder.Scan(data).Fingerprint, item.DataFingerprint);
        Assert.Equal(BundleGate.Check(app, null).Fingerprint, item.BuildFingerprint);
    }

    [Fact]
    public async Task A_changed_added_or_removed_data_file_stops_the_app_opening_until_it_is_approved_again()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var app = WritePageBundle(Path.Combine(apps, "Engine"), withBootList: false);
        var data = WriteDataFolder(Path.Combine(apps, "Game Install"));
        var id = await AddAppWithDataAsync(admin, "Engine", app, data);

        var session = await OpenAppAsync(admin, id);
        Assert.Contains("<iframe", await GetAsync(admin, $"/Launch?session={session}"));

        // one byte changed, the size kept the same, and the time put back: only reading the file shows it
        var pak = Path.Combine(data, "base", "pak0.pak");
        var when = File.GetLastWriteTimeUtc(pak);
        var changed = (byte[])PakBytes.Clone();
        changed[2500] ^= 0xFF;
        File.WriteAllBytes(pak, changed);
        File.SetLastWriteTimeUtc(pak, when.AddSeconds(1));
        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={session}"));
        Assert.Contains("data folder isn't the approved one", page);
        Assert.DoesNotContain("<iframe", page);

        // putting the file back lets it open again; so does nothing else
        File.WriteAllBytes(pak, PakBytes);
        Assert.Contains("<iframe", await GetAsync(admin, $"/Launch?session={session}"));

        File.WriteAllText(Path.Combine(data, "extra.txt"), "added after approval");
        Assert.DoesNotContain("<iframe", await GetAsync(admin, $"/Launch?session={session}"));
        File.Delete(Path.Combine(data, "extra.txt"));
        File.Delete(Path.Combine(data, "readme.txt"));
        Assert.DoesNotContain("<iframe", await GetAsync(admin, $"/Launch?session={session}"));
    }

    [Fact]
    public async Task A_data_folder_is_refused_when_it_is_the_app_folder_or_inside_it_or_is_empty_or_the_app_has_no_build()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var app = WritePageBundle(Path.Combine(apps, "Engine"), withBootList: false);
        var empty = Directory.CreateDirectory(Path.Combine(apps, "Empty Data")).FullName;
        var data = WriteDataFolder(Path.Combine(apps, "Game Install"));

        async Task<string> Refused(params (string, string)[] fields)
        {
            var r = await SaveAppAsync(admin, [("Name", "Engine"), ("Category", "App"), ("Operator", "true"), .. fields]);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Empty(await ItemsAsync());
            return WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync());
        }

        Assert.Contains("can't be the same folder or one inside the other", await Refused(("FolderPath", app), ("DataFolder", app), ("UseAppFolder", "true")));
        Assert.Contains("can't be the same folder or one inside the other", await Refused(("FolderPath", app), ("DataFolder", Path.Combine(app, "app")), ("UseAppFolder", "true")));
        Assert.Contains("no files Helios can serve", await Refused(("FolderPath", app), ("DataFolder", empty), ("UseAppFolder", "true")));
        Assert.Contains("data folder is for an app that runs with its own build", await Refused(("FolderPath", Path.Combine(apps, "Hollow Meridian")), ("DataFolder", data), ("Provider", "wasm")));
        Assert.Contains("doesn't exist", await Refused(("FolderPath", app), ("DataFolder", Path.Combine(apps, "Not There")), ("UseAppFolder", "true")));
    }

    [Fact]
    public async Task The_add_page_has_a_data_folder_field_with_its_own_picker_and_a_clear_link_and_the_picker_hands_both_folders_back()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var app = Path.Combine(apps, "Hollow Meridian");
        var data = Path.Combine(apps, "Pixel Bundle");

        var form = WebUtility.HtmlDecode(await GetAsync(admin, AddApp));
        Assert.Matches("<input id=\"DataFolder\"[^>]*readonly", form);
        Assert.Contains("None: the app carries its own data", form);
        Assert.DoesNotContain(">Clear<", form);

        var back = WebUtility.HtmlDecode(await GetAsync(admin, $"{AddApp}?folder={Uri.EscapeDataString(app)}&data={Uri.EscapeDataString(data)}&name=Engine"));
        Assert.Contains($"value=\"{data}\"", back);
        Assert.Contains($"value=\"{app}\"", back);
        Assert.Contains(">Clear<", back);
        Assert.DoesNotContain(">Clear<", WebUtility.HtmlDecode(await GetAsync(admin, $"{AddApp}?folder={Uri.EscapeDataString(app)}&data={Uri.EscapeDataString(data)}&cleardata=1")));

        // the picker, opened for the data folder, hands that folder back as the data and keeps the app folder as it was
        var picker = WebUtility.HtmlDecode(await GetAsync(admin, $"{Choose}?path={Uri.EscapeDataString(apps)}&field=data&folder={Uri.EscapeDataString(app)}&name=Engine"));
        var use = Regex.Match(picker, "<a class=\"btn primary\" href=\"([^\"]+)\">Use ").Groups[1].Value;
        Assert.Contains("data=" + Uri.EscapeDataString(apps), use, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("folder=" + Uri.EscapeDataString(app), use, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_edit_page_of_an_approved_app_shows_the_hosting_statement_ticked_and_a_new_app_shows_it_unticked()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));

        var edit = await GetAsync(admin, $"{AddApp}?id={id}");
        Assert.Matches("name=\"Operator\"[^>]*checked", edit);                       // already stated when it was added, so not shown as if nothing had been approved
        Assert.Contains("Its build (fingerprint", WebUtility.HtmlDecode(edit));                              // and the page says it is approved, with the date
        Assert.Contains("The right to host it was stated on", edit);
        Assert.DoesNotMatch("name=\"Operator\"[^>]*checked", await GetAsync(admin, AddApp));   // a new app still asks for the statement
    }
}
