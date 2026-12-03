// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Helios.Providers;
using Helios.Providers.Runtime.Install;

namespace Helios.Tests.Unit;

public class AssetSelectorTests
{
    private static ReleaseAsset Asset(string name) => new(name, new Uri($"https://github.com/o/r/releases/download/t/{name}"), 10, null);

    private static ReleaseInfo Release(string tag, int day, bool pre, params string[] assets) =>
        new(tag, new DateTimeOffset(2026, 10, day, 0, 0, 0, TimeSpan.Zero), pre, assets.Select(Asset).ToList());

    private const string Pattern = "testemu-*-{platform}.*";

    [Fact]
    public void Picks_the_newest_release_by_date_not_by_tag_text()
    {
        // "v0.0.9-zeta" sorts after "v0.0.10-alpha" as text, but was published earlier.
        var releases = new[]
        {
            Release("v0.0.9-zeta", 5, false, "testemu-0.0.9-zeta-win-x64.zip"),
            Release("v0.0.10-alpha", 20, false, "testemu-0.0.10-alpha-win-x64.zip"),
        };

        var (release, asset) = AssetSelector.Select(releases, Pattern, "win-x64")!.Value;

        Assert.Equal("v0.0.10-alpha", release.Tag);
        Assert.Equal("testemu-0.0.10-alpha-win-x64.zip", asset.Name);
    }

    [Fact]
    public void Skips_prereleases_and_releases_without_a_file_for_this_platform()
    {
        var releases = new[]
        {
            Release("v3", 25, pre: true, "testemu-3-win-x64.zip"),
            Release("v2", 20, pre: false, "testemu-2-linux-x64.tar.gz"),
            Release("v1", 10, pre: false, "testemu-1-win-x64.zip", "testemu-1-linux-x64.tar.gz"),
        };

        var (release, _) = AssetSelector.Select(releases, Pattern, "win-x64")!.Value;

        Assert.Equal("v1", release.Tag);
    }

    [Fact]
    public void A_requested_version_is_matched_exactly_and_may_be_a_prerelease()
    {
        var releases = new[]
        {
            Release("v3", 25, pre: true, "testemu-3-win-x64.zip"),
            Release("v1", 10, pre: false, "testemu-1-win-x64.zip"),
        };

        Assert.Equal("v3", AssetSelector.Select(releases, Pattern, "win-x64", "v3")!.Value.Release.Tag);
        Assert.Null(AssetSelector.Select(releases, Pattern, "win-x64", "v"));
    }

    [Fact]
    public void Pattern_is_anchored_so_look_alike_names_do_not_match()
    {
        var releases = new[] { Release("v1", 10, false, "evil-testemu-1-win-x64.zip.exe", "testemu-win64-ddc452b.zip") };

        Assert.Null(AssetSelector.Select(releases, Pattern, "win-x64"));
    }
}

public class GitHubReleaseSourceTests
{
    private const string Sha = "3ab0ac49f2401dc8aa73ec671e6c83fb7785f7aacbaedc194de15c2bc4d0733c";

    [Fact]
    public void Parse_reads_digests_and_skips_drafts_and_bad_digests()
    {
        using var doc = JsonDocument.Parse($$"""
        [
          { "tag_name": "v2", "published_at": "2026-11-01T00:13:28Z", "prerelease": false, "draft": false,
            "assets": [
              { "name": "a.zip", "size": 5, "browser_download_url": "https://github.com/o/r/releases/download/v2/a.zip", "digest": "sha256:{{Sha.ToUpperInvariant()}}" },
              { "name": "old.zip", "size": 6, "browser_download_url": "https://github.com/o/r/releases/download/v2/old.zip", "digest": null },
              { "name": "odd.zip", "size": 7, "browser_download_url": "https://github.com/o/r/releases/download/v2/odd.zip", "digest": "md5:abc" }
            ] },
          { "tag_name": "v3", "published_at": "2026-11-02T00:00:00Z", "prerelease": false, "draft": true, "assets": [] }
        ]
        """);

        var releases = GitHubReleaseSource.Parse(doc.RootElement);

        var release = Assert.Single(releases);
        Assert.Equal("v2", release.Tag);
        Assert.Equal(Sha, release.Assets.Single(a => a.Name == "a.zip").Sha256);
        Assert.Null(release.Assets.Single(a => a.Name == "old.zip").Sha256);
        Assert.Null(release.Assets.Single(a => a.Name == "odd.zip").Sha256);
    }

    [Theory]
    [InlineData("testemu/testemu", true)]
    [InlineData("a/b.c-d_e", true)]
    [InlineData("../etc/passwd", false)]
    [InlineData("owner/name/extra", false)]
    [InlineData("owner/..", false)]
    [InlineData("owner name/repo", false)]
    public void Repository_names_are_validated(string repo, bool valid) =>
        Assert.Equal(valid, GitHubReleaseSource.IsValidRepo(repo));
}

public class PinnedAssetDownloaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-dl-").FullName;
    private static readonly byte[] Payload = [1, 2, 3, 4, 5, 6, 7, 8];
    private static readonly Uri Start = new("https://github.com/test/repo/releases/download/v1/a.zip");

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    private static HttpResponseMessage Redirect(string to) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) };

    private PinnedAssetDownloader Downloader(Handler handler) => new(new HttpClient(handler));

    [Fact]
    public async Task Follows_the_redirect_to_githubs_download_host_and_returns_the_hash()
    {
        var handler = new Handler(u => u.Host == "github.com" ? Redirect("https://objects.githubusercontent.com/blob/1") : Ok());
        var path = Path.Combine(_dir, "a.zip");

        var result = await Downloader(handler).DownloadAsync(Start, "test/repo", path, 1000, default);

        Assert.Equal(Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant(), result.Sha256);
        Assert.Equal(Payload.Length, result.Size);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(2, handler.Requested.Count);
    }

    [Theory]
    [InlineData("https://evil.example/a.zip")]
    [InlineData("http://objects.githubusercontent.com/blob/1")]
    [InlineData("https://githubusercontent.com.evil.example/blob/1")]
    public async Task Refuses_a_redirect_to_any_other_host_or_to_plain_http(string target)
    {
        var handler = new Handler(_ => Redirect(target));

        var ex = await Assert.ThrowsAsync<InstallException>(() =>
            Downloader(handler).DownloadAsync(Start, "test/repo", Path.Combine(_dir, "a.zip"), 1000, default));

        Assert.Equal(InstallFailure.SourceNotAllowed, ex.Failure);
        Assert.Single(handler.Requested); // never contacted the other host
    }

    [Theory]
    [InlineData("https://github.com/someone-else/repo/releases/download/v1/a.zip")]
    [InlineData("https://evil.example/test/repo/releases/download/v1/a.zip")]
    [InlineData("http://github.com/test/repo/releases/download/v1/a.zip")]
    [InlineData("https://github.com/test/repo/archive/main.zip")]
    public async Task Refuses_a_starting_url_that_is_not_a_release_of_the_manifests_repo(string url)
    {
        var handler = new Handler(_ => Ok());

        var ex = await Assert.ThrowsAsync<InstallException>(() =>
            Downloader(handler).DownloadAsync(new Uri(url), "test/repo", Path.Combine(_dir, "a.zip"), 1000, default));

        Assert.Equal(InstallFailure.SourceNotAllowed, ex.Failure);
        Assert.Empty(handler.Requested);
    }

    [Fact]
    public async Task Stops_when_the_download_exceeds_the_size_limit()
    {
        var handler = new Handler(_ => Ok());

        var ex = await Assert.ThrowsAsync<InstallException>(() =>
            Downloader(handler).DownloadAsync(Start, "test/repo", Path.Combine(_dir, "a.zip"), maxBytes: 4, default));

        Assert.Equal(InstallFailure.TooLarge, ex.Failure);
    }

    [Fact]
    public async Task Gives_up_on_a_redirect_loop()
    {
        var handler = new Handler(_ => Redirect("https://objects.githubusercontent.com/loop"));

        var ex = await Assert.ThrowsAsync<InstallException>(() =>
            Downloader(handler).DownloadAsync(Start, "test/repo", Path.Combine(_dir, "a.zip"), 1000, default));

        Assert.Equal(InstallFailure.SourceNotAllowed, ex.Failure);
    }
}
