// SPDX-License-Identifier: BUSL-1.1
using Helios.Providers.Runtime.Install;

namespace Helios.Tests.Unit;

public class FrameworkDownloaderTests
{
    [Theory]
    [InlineData("https://github.com/emscripten-core/emsdk/archive/refs/tags/7.0.1.zip", true)]
    [InlineData("https://storage.googleapis.com/webassembly/emscripten-releases-builds/deps/node-v24.19.0-win-x64.zip", true)]
    [InlineData("https://storage.googleapis.com/webassembly/emscripten-releases-builds/win/abc/wasm-binaries.zip", true)]
    [InlineData("http://github.com/emscripten-core/emsdk/archive/refs/tags/7.0.1.zip", false)]       // not HTTPS
    [InlineData("https://github.com/someone-else/emsdk/archive/refs/tags/7.0.1.zip", false)]         // not the official project
    [InlineData("https://github.com/emscripten-core/emsdk/releases/download/7.0.1/x.zip", false)]
    [InlineData("https://storage.googleapis.com/other-bucket/x.zip", false)]
    [InlineData("https://evil.example/webassembly/emscripten-releases-builds/x.zip", false)]
    public void Only_the_official_places_are_allowed_to_start_a_download(string url, bool allowed) =>
        Assert.Equal(allowed, FrameworkDownloader.IsAllowedStart(new Uri(url)));

    [Theory]
    [InlineData("https://codeload.github.com/emscripten-core/emsdk/zip/refs/tags/7.0.1", true)]
    [InlineData("https://objects.githubusercontent.com/x", true)]
    [InlineData("https://storage.googleapis.com/webassembly/x", true)]
    [InlineData("https://evil.example/x", false)]
    [InlineData("http://codeload.github.com/x", false)]
    [InlineData("https://githubusercontent.com.evil.example/x", false)]
    public void A_redirect_may_only_go_to_github_or_googles_storage(string url, bool allowed) =>
        Assert.Equal(allowed, FrameworkDownloader.IsAllowedRedirect(new Uri(url)));
}
