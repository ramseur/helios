// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

/// <summary>How well a downloaded provider file was verified. See doc/plan.md, Design notes: Providers.</summary>
public enum IntegrityLevel
{
    /// <summary>The file matched a checksum the publisher provides (for example GitHub's release digest).</summary>
    PublisherChecksum = 1,

    /// <summary>The publisher offers no checksum. Helios computed one and the user approved this exact file.</summary>
    FirstUse = 2,
}

/// <summary>One installed version of a provider, with the fingerprint of the file it came from.</summary>
public sealed class InstalledProviderVersion
{
    public int Id { get; set; }
    public string ProviderId { get; set; } = "";
    public string Version { get; set; } = "";
    public string AssetName { get; set; } = "";

    /// <summary>SHA-256 (lower-case hex) of the downloaded archive. Enforced on any later reinstall of this version.</summary>
    public string Sha256 { get; set; } = "";

    public IntegrityLevel Integrity { get; set; }

    /// <summary>The user who approved an unverified (first use) install; null for verified installs.</summary>
    public int? ApprovedByUserId { get; set; }

    public DateTimeOffset InstalledAt { get; set; }
    public bool IsCurrent { get; set; }

    /// <summary>Kept as the current version on purpose: Helios won't install a newer one or switch away until it is unpinned. At most one per provider.</summary>
    public bool IsPinned { get; set; }
    public string InstallPath { get; set; } = "";
}
