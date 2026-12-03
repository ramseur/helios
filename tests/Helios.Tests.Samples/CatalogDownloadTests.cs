// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Samples;

/// <summary>
/// The catalog that ships with Helios, against the real makers' sites: every file of every downloadable entry is fetched and must match the size and SHA-256 pinned in
/// <c>catalog/catalog.json</c>. This is how a maker changing a file (or a typo in the catalog) is found. It downloads about 100 MB and needs the network, so it is run on demand:
///   dotnet test tests/Helios.Tests.Samples --filter CatalogDownload
/// Set HELIOS_CATALOG_ITEM to one id (for example tabstationtoo) to try just that entry.
/// </summary>
public sealed class CatalogDownloadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-catalog-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    [Fact]
    public async Task Every_downloadable_catalog_entry_downloads_from_the_makers_site_and_matches_its_pinned_checksums()
    {
        var only = Environment.GetEnvironmentVariable("HELIOS_CATALOG_ITEM");
        var catalog = CatalogFile.Load(Path.Combine(AppContext.BaseDirectory, "catalog", CatalogFile.FileName));
        Assert.Empty(catalog.Problems);

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Helios:DatabasePath", Path.Combine(_dir, "data", "helios.db"));
            b.UseSetting("Helios:DefaultAppPorts", "");
        });
        var downloads = factory.Services.GetRequiredService<CatalogDownloads>();

        foreach (var item in catalog.Items.Where(i => i.Helios.Files is { Count: > 0 } && (only is null || i.Id == only)))
        {
            // An entry that is not switched on yet (N64Wasm) still has its files checked: they are tried as if it were.
            Assert.Null(downloads.Start(item with { Helios = item.Helios with { Blocked = null } }, "test"));
            for (var i = 0; i < 2400 && downloads.Current is { IsRunning: true }; i++) await Task.Delay(500);   // up to 20 minutes

            var job = downloads.Current!;
            Assert.True(job.Phase == CatalogPhase.Checked, $"{item.Id}: {job.Message}");
            var report = BundleValidator.Validate(job.Folder!);
            Assert.True(report.IsValid, $"{item.Id}: {report.Describe()}");
            Assert.Equal(item.Helios.Files!.Count + 1, report.Manifest!.Files.Count);   // the files, and the notices file Helios wrote
            downloads.Discard(item.Id);
        }
    }
}
