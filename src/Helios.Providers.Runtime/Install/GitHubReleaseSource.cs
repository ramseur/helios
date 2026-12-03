// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Helios.Providers.Runtime.Install;

/// <summary>Reads releases from the GitHub API, including the SHA-256 digest GitHub shows for each file.</summary>
public sealed partial class GitHubReleaseSource(HttpClient http) : IReleaseSource
{
    [GeneratedRegex("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoPattern();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();

    public static bool IsValidRepo(string repo) => RepoPattern().IsMatch(repo) && !repo.Contains("..", StringComparison.Ordinal);

    public async Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string repo, CancellationToken ct)
    {
        if (!IsValidRepo(repo)) throw new ArgumentException($"'{repo}' is not an owner/name repository.", nameof(repo));

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases?per_page=30");
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Helios", "0"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                using var response = await http.SendAsync(request, ct);
                if (IsTemporary(response.StatusCode) && attempt < Attempts)
                {
                    await Task.Delay(RetryDelay(attempt, response), ct);
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    throw new LimitedException();
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);
                return Parse(doc.RootElement);
            }
            catch (HttpRequestException e) when (e.StatusCode is null && attempt < Attempts && !ct.IsCancellationRequested)
            {
                // A dropped connection or DNS hiccup: wait a moment and ask again.
                await Task.Delay(RetryDelay(attempt, null), ct);
            }
        }
    }

    private const int Attempts = 3;

    private sealed class LimitedException() : HttpRequestException("GitHub is limiting requests from this network right now. Try again in a few minutes.", null, HttpStatusCode.Forbidden);

    /// <summary>How long to wait between tries. Tests set this to zero.</summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(2);

    private static bool IsTemporary(HttpStatusCode code) =>
        code is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or HttpStatusCode.InternalServerError;

    private TimeSpan RetryDelay(int attempt, HttpResponseMessage? response)
    {
        if (response?.Headers.RetryAfter?.Delta is { } asked && asked <= TimeSpan.FromSeconds(10)) return asked;
        return BaseDelay * attempt;
    }

    public static IReadOnlyList<ReleaseInfo> Parse(JsonElement releases)
    {
        var result = new List<ReleaseInfo>();
        foreach (var r in releases.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            if (!r.TryGetProperty("published_at", out var published) || published.ValueKind != JsonValueKind.String) continue;

            var assets = new List<ReleaseAsset>();
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                if (!Uri.TryCreate(a.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url)) continue;
                assets.Add(new ReleaseAsset(
                    a.GetProperty("name").GetString() ?? "",
                    url,
                    a.GetProperty("size").GetInt64(),
                    ParseDigest(a)));
            }

            result.Add(new ReleaseInfo(
                r.GetProperty("tag_name").GetString() ?? "",
                published.GetDateTimeOffset(),
                r.TryGetProperty("prerelease", out var pre) && pre.GetBoolean(),
                assets));
        }

        return result;
    }

    /// <summary>GitHub reports "sha256:&lt;hex&gt;" for newer files and null for older ones.</summary>
    private static string? ParseDigest(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var d) || d.ValueKind != JsonValueKind.String) return null;
        var text = d.GetString();
        if (text is null || !text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) return null;
        var hex = text["sha256:".Length..].ToLowerInvariant();
        return Sha256Pattern().IsMatch(hex) ? hex : null;
    }
}
