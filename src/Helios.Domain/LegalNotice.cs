// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

public static class LegalNotice
{
    /// <summary>
    /// Version of LEGAL.md that setup asks users to accept: the "Last updated" date in that file.
    /// Change both together; a test fails if they drift apart. Users re-accept when this changes.
    /// </summary>
    public const string CurrentVersion = "2026-11-23";
}
