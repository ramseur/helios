// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

/// <summary>
/// A record of what a user stated when accepting LEGAL.md. It documents the user's agreement;
/// it is never proof that they own any game or system.
/// </summary>
public sealed class TermsAcceptance
{
    public int Id { get; set; }

    /// <summary>The person, or null once removed. The record stays (see <see cref="UserName"/>): it is the evidence that they accepted.</summary>
    public int? UserId { get; set; }

    /// <summary>The person's user name when they accepted.</summary>
    public string UserName { get; set; } = "";

    public DateTimeOffset AcceptedAt { get; set; }

    /// <summary>The <see cref="LegalNotice.CurrentVersion"/> the user accepted.</summary>
    public string LegalVersion { get; set; } = "";
}
