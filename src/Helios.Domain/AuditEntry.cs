// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

/// <summary>The areas the audit log groups entries under. Also what the page's "What" filter offers.</summary>
public static class AuditAreas
{
    public const string SignIns = "Sign-ins";
    public const string Users = "Users";
    public const string Library = "Library";
    public const string Providers = "Providers";
    public const string Apps = "Apps";
    public const string Legal = "Legal";
    public const string Settings = "Settings";
    /// <summary>What the host noticed itself: warnings, errors and major events (started, stopped). The person is "Helios".</summary>
    public const string System = "System";

    public static readonly IReadOnlyList<string> All = [SignIns, Users, Library, Providers, Apps, Legal, Settings, System];
}

/// <summary>How an entry is shown: a green, amber or red dot.</summary>
public static class AuditTones
{
    public const string Ok = "ok";
    public const string Warn = "warn";
    public const string Bad = "bad";
}

/// <summary>
/// One line of the audit log: who did what, when. The person is stored as a name, not a link, so the entry still reads
/// correctly after that user is removed. Written by Helios at each recorded action; the page only reads it.
/// </summary>
public sealed class AuditEntry
{
    public long Id { get; set; }

    /// <summary>UTC.</summary>
    public DateTime At { get; set; }

    public string Actor { get; set; } = "";
    public string Area { get; set; } = "";
    public string Tone { get; set; } = AuditTones.Ok;
    public string Action { get; set; } = "";
    public string? Details { get; set; }
}

/// <summary>A small named setting for the host itself, such as how long the audit log keeps entries.</summary>
public sealed class HostSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
