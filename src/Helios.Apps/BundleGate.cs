// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Apps;

public enum GateOutcome
{
    /// <summary>The bundle is valid and its fingerprint is the one an admin approved.</summary>
    Ok,

    /// <summary>The bundle is valid but no fingerprint has been approved yet. The result carries the fingerprint to show.</summary>
    NotApproved,

    /// <summary>The bundle is valid but is not the one that was approved. It is refused until it is approved again.</summary>
    Changed,

    /// <summary>The bundle fails the checks (a file does not match its listing, a path escapes, and so on). It is never opened, approved or not.</summary>
    Invalid,
}

/// <param name="Data">The scan of the app's data folder when it has one (see <see cref="DataFolder"/>); <c>Fingerprint</c> stays the build's own, and the two are joined by <see cref="DataFolder.Combine"/>.</param>
public sealed record GateResult(GateOutcome Outcome, string? Fingerprint, BundleReport Report, DataReport? Data = null)
{
    /// <summary>What an admin approves: the build's fingerprint, or the build's and the data folder's together when there is one.</summary>
    public string? ApprovalFingerprint => Fingerprint is null ? null : Data?.Fingerprint is { } data ? DataFolder.Combine(Fingerprint, data) : Fingerprint;
}

/// <summary>
/// The check made before an app's own build is opened: validate the folder, then compare its fingerprint with the one an admin approved.
/// Approval is stored by the caller (with the app); this only decides.
/// </summary>
public static class BundleGate
{
    public static GateResult Check(string folder, string? approvedFingerprint, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        var report = BundleValidator.Validate(folder, progress, ct);
        if (!report.IsValid || report.Fingerprint is null) return new GateResult(GateOutcome.Invalid, null, report);
        if (string.IsNullOrWhiteSpace(approvedFingerprint)) return new GateResult(GateOutcome.NotApproved, report.Fingerprint, report);

        return string.Equals(report.Fingerprint, approvedFingerprint.Trim(), StringComparison.OrdinalIgnoreCase)
            ? new GateResult(GateOutcome.Ok, report.Fingerprint, report)
            : new GateResult(GateOutcome.Changed, report.Fingerprint, report);
    }
}
