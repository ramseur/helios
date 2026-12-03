// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Providers.Runtime.Install;

public enum InstallFailure
{
    NotFound,
    UnsupportedSource,
    SourceNotAllowed,
    TooLarge,
    IntegrityMismatch,
    FingerprintMismatch,
    ChecksumDropped,
    ApprovalRequired,
    ArchiveRejected,
    ValidationFailed,
    AlreadyInstalled,
    Pinned,
    InUse,
    NotCurrent,
}

/// <summary>A failure the user can understand and act on. The message is safe to show.</summary>
public sealed class InstallException(InstallFailure failure, string message) : Exception(message)
{
    public InstallFailure Failure { get; } = failure;
}
