// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Providers.Runtime.Install;

public interface IReleaseSource
{
    /// <summary>Lists releases of an "owner/name" repository, in any order.</summary>
    Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string repo, CancellationToken ct);
}
