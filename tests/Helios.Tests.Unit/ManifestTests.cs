// SPDX-License-Identifier: BUSL-1.1
using Helios.Providers;
using Helios.Providers.Runtime;

namespace Helios.Tests.Unit;

public class ManifestTests
{
    private const string Json = """
    {
      "id": "demo", "displayName": "Demo", "contractVersion": 1,
      "platforms": ["win-x64"], "systems": ["ps5"], "license": "MIT",
      "source": { "type": "github-release", "repo": "x/y", "assetPattern": "*" }
    }
    """;

    [Fact]
    public void Parse_reads_manifest_fields()
    {
        var manifest = ProviderManifestLoader.Parse(Json);

        Assert.Equal("demo", manifest.Id);
        Assert.Equal(["ps5"], manifest.Systems);
        Assert.Equal("Demo", manifest.DisplayName);
    }

    [Fact]
    public void Validate_accepts_matching_platform_and_contract()
    {
        var manifest = ProviderManifestLoader.Parse(Json);

        Assert.Empty(ProviderManifestLoader.Validate(manifest, "win-x64"));
    }

    [Fact]
    public void Validate_flags_wrong_platform_and_future_contract()
    {
        var manifest = ProviderManifestLoader.Parse(Json) with { ContractVersion = 99 };

        var problems = ProviderManifestLoader.Validate(manifest, "linux-x64");

        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void LoadDirectory_reports_a_broken_manifest_instead_of_throwing()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "broken"));
            File.WriteAllText(Path.Combine(root, "broken", "manifest.json"), "{ not json");

            var loaded = ProviderManifestLoader.LoadDirectory(root, "win-x64");

            var only = Assert.Single(loaded);
            Assert.False(only.IsCompatible);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_manifest_with_no_role_is_a_engine_and_a_framework_must_name_its_version_and_size()
    {
        Assert.Equal(ProviderRoles.Engine, ProviderManifestLoader.Parse(Json).Role);

        var framework = ProviderManifestLoader.Parse(Json.Replace("\"id\": \"demo\",", "\"id\": \"demo\", \"role\": \"framework\", \"framework\": { \"version\": \"7.0.1\", \"approxSizeBytes\": 100 },"));
        Assert.Equal(ProviderRoles.Framework, framework.Role);
        Assert.Equal("7.0.1", framework.Framework!.Version);
        Assert.Empty(ProviderManifestLoader.Validate(framework, "win-x64"));

        Assert.Contains("framework must name", Assert.Single(ProviderManifestLoader.Validate(framework with { Framework = null }, "win-x64")));
        Assert.Contains("Unknown role", Assert.Single(ProviderManifestLoader.Validate(framework with { Role = "emulator" }, "win-x64")));
    }

    [Fact]
    public void The_shipped_Emscripten_description_is_a_valid_framework()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "providers", "emscripten", "manifest.json");
        var manifest = ProviderManifestLoader.Parse(File.ReadAllText(path));

        Assert.Equal("emscripten", manifest.Id);
        Assert.Equal(ProviderRoles.Framework, manifest.Role);
        Assert.Empty(ProviderManifestLoader.Validate(manifest, "win-x64"));
        Assert.NotEmpty(ProviderManifestLoader.Validate(manifest, "linux-x64")); // only Windows has checked downloads so far

        var install = manifest.Framework!.Install!;
        Assert.Equal("7.0.1", install.SdkName);
        var files = install.Archives["win-x64"].Prepend(install.Emsdk).ToList();
        Assert.Equal(4, files.Count);
        Assert.All(files, f =>
        {
            Assert.Matches("^[0-9a-f]{64}$", f.Sha256);
            Assert.True(f.Size > 0);
            Assert.True(Helios.Providers.Runtime.Install.FrameworkDownloader.IsAllowedStart(new Uri(f.Url)), f.Url);
            Assert.Equal(Path.GetFileName(f.Name), f.Name);
            Assert.True(f.BootstrapInto is null || !Path.IsPathRooted(f.BootstrapInto) && !f.BootstrapInto.Contains(".."), "bootstrap folder must stay inside the install");
        });
        Assert.Equal("python/3.13.3_64bit", Assert.Single(files, f => f.BootstrapInto is not null).BootstrapInto); // emsdk.bat looks for Python there
        Assert.Equal("python-3.13.3-64bit", files.Single(f => f.BootstrapInto is not null).BootstrapTool);
    }
}
