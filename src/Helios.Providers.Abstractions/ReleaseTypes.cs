// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Providers;

/// <param name="Sha256">The publisher-provided SHA-256 (lower-case hex), or null when the publisher gives none.</param>
public sealed record ReleaseAsset(string Name, Uri DownloadUrl, long Size, string? Sha256);

public sealed record ReleaseInfo(string Tag, DateTimeOffset PublishedAt, bool IsPrerelease, IReadOnlyList<ReleaseAsset> Assets);
