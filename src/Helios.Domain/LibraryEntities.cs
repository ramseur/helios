// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

public enum TestOutcome
{
    Passed = 1,
    Failed = 2,
}

/// <summary>A category apps are filed under, such as "App" or "Game". Admins add, rename and remove them in Manage Library.</summary>
public sealed class LibraryCategory
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>What runs an app: the build in its own folder, or a provider named by its id (such as the built-in "wasm").</summary>
public static class RunsWith
{
    /// <summary>The app folder carries its own build (a build.json, approved by its fingerprint).</summary>
    public const string AppFolder = "app-folder";
}

/// <summary>
/// An app in the library: a folder on the host and what runs it. Helios only remembers where the folder is; it never writes there or copies it.
/// </summary>
public sealed class LibraryItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>What people see this app filed under, such as "App" or "Game". See <see cref="LibraryCategories"/>.</summary>
    public string Category { get; set; } = LibraryCategories.App;

    /// <summary>The app's own folder: a full, normalized path on the host, typed by an admin and checked when saved.</summary>
    public string AppFolder { get; set; } = "";

    /// <summary><see cref="RunsWith.AppFolder"/>, a provider id, or null when nothing is chosen yet (an app carried over from before apps had their own folder).</summary>
    public string? RunsWith { get; set; }

    /// <summary>For an app that carries its own build: the fingerprint an admin approved. The build is checked against it before each open.</summary>
    public string? BuildFingerprint { get; set; }
    public DateTimeOffset? BuildApprovedAt { get; set; }
    public int? BuildApprovedByUserId { get; set; }

    /// <summary>
    /// Optional: a second folder on the host (for example an install of a game the person owns) served read-only to the app under <c>/data/</c>, in place and never copied.
    /// Only for an app that runs with its own build. <see cref="DataFingerprint"/> is what an admin approved, worked out from every file in it.
    /// </summary>
    public string? DataFolder { get; set; }
    public string? DataFingerprint { get; set; }

    /// <summary>What the admin allowed this app to reach outside Helios (see <see cref="OutsideChoices"/>): a JSON list of the options that are On, or null when none is. Part of what is approved.</summary>
    public string? OutsideAccess { get; set; }

    /// <summary>When the admin who added the app stated they have the right to host it and serve it to the people on this host, and who.</summary>
    public DateTimeOffset? OperatorStatedAt { get; set; }
    public int? OperatorUserId { get; set; }

    /// <summary>The admin who added it.</summary>
    public int? OwnerUserId { get; set; }

    /// <summary>
    /// Which of the host's app ports this app is served from (0 is the first port in the range). Assigned the first time the app is opened and kept, because the port is
    /// part of the app's browser origin and so of where its saves live. Unique, so no two apps share an origin. Null until the app has been opened.
    /// </summary>
    public int? AppSlot { get; set; }
    public DateTimeOffset AddedAt { get; set; }

    /// <summary>The last check of its build or folder, so the status stays honest without re-reading every file on each page.</summary>
    public DateTimeOffset? LastCheckAt { get; set; }
    public TestOutcome? LastCheckOutcome { get; set; }
    public string? LastCheckMessage { get; set; }
}

/// <summary>
/// A person's statement that they own or license an app, made before they first open it. It records what they stated, never proof.
/// Revoking it (by an admin, or withdrawn by the person) makes Helios ask again; the row is kept so the history is not lost.
/// </summary>
public sealed class AppStatement
{
    public int Id { get; set; }

    /// <summary>The app, or null once it has been removed. The record stays: see <see cref="AppName"/>.</summary>
    public int? ItemId { get; set; }

    /// <summary>The person, or null once removed.</summary>
    public int? UserId { get; set; }

    /// <summary>The app's name when the statement was made. A statement is a record of who said what about which app, so it outlives the app and the person.</summary>
    public string AppName { get; set; } = "";

    /// <summary>The person's user name when the statement was made.</summary>
    public string UserName { get; set; } = "";

    public DateTimeOffset StatedAt { get; set; }

    /// <summary>The Legal Notice version the person had accepted when they stated it.</summary>
    public string NoticeVersion { get; set; } = "";

    public DateTimeOffset? RevokedAt { get; set; }
    public int? RevokedByUserId { get; set; }

    /// <summary>Why it ended: "Revoked by an admin", "Withdrawn by the person", "The app was removed" or "The person was removed".</summary>
    public string? EndReason { get; set; }
}

/// <summary>
/// One person's session with one app. It runs in their browser; the host only records that it was opened and when it ended, and checks the row
/// before serving any of the app's files, so ending a session stops its files. MVP: a person has one open session at a time.
/// </summary>
public sealed class AppSession
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int ItemId { get; set; }

    /// <summary>The approved build's fingerprint at the time it was opened (null for an app run by a provider with no build of its own).</summary>
    public string? BuildFingerprint { get; set; }

    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>Why it ended, such as "Ended by the person" or "Replaced by another app".</summary>
    public string? EndReason { get; set; }
}
