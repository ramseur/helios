// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Providers.Runtime.Install;

namespace Helios.Tests.Unit;

/// <summary>Looking up releases survives a hiccup, and says plainly when GitHub is limiting requests.</summary>
public sealed class ReleaseSourceRetryTests
{
    private sealed class Script(params Func<HttpResponseMessage>[] steps) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var step = steps[Math.Min(Calls++, steps.Length - 1)];
            return Task.FromResult(step());
        }
    }

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code);
    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent("[]") };

    private static GitHubReleaseSource Source(Script script) =>
        new(new HttpClient(script)) { BaseDelay = TimeSpan.Zero };

    [Fact]
    public async Task A_temporary_failure_is_tried_again()
    {
        var script = new Script(() => Status(HttpStatusCode.BadGateway), () => Status(HttpStatusCode.ServiceUnavailable), Ok);
        var releases = await Source(script).ListReleasesAsync("GyanD/codexffmpeg", CancellationToken.None);

        Assert.Empty(releases);
        Assert.Equal(3, script.Calls);
    }

    [Fact]
    public async Task A_dropped_connection_is_tried_again()
    {
        var script = new Script(() => throw new HttpRequestException("connection reset"), Ok);
        await Source(script).ListReleasesAsync("GyanD/codexffmpeg", CancellationToken.None);

        Assert.Equal(2, script.Calls);
    }

    [Fact]
    public async Task Giving_up_after_three_tries_reports_the_failure()
    {
        var script = new Script(() => Status(HttpStatusCode.BadGateway));
        await Assert.ThrowsAsync<HttpRequestException>(() => Source(script).ListReleasesAsync("GyanD/codexffmpeg", CancellationToken.None));

        Assert.Equal(3, script.Calls);
    }

    [Fact]
    public async Task A_rate_limit_is_not_hammered_and_is_explained()
    {
        var script = new Script(() => Status(HttpStatusCode.Forbidden));
        var e = await Assert.ThrowsAnyAsync<HttpRequestException>(() => Source(script).ListReleasesAsync("GyanD/codexffmpeg", CancellationToken.None));

        Assert.Equal(1, script.Calls);
        Assert.Contains("limiting requests", e.Message);
    }

    [Fact]
    public async Task A_missing_repository_fails_at_once()
    {
        var script = new Script(() => Status(HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<HttpRequestException>(() => Source(script).ListReleasesAsync("GyanD/codexffmpeg", CancellationToken.None));

        Assert.Equal(1, script.Calls);
    }
}
