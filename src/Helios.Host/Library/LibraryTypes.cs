// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Domain;

namespace Helios.Host.Library;

/// <summary>Folders Helios must never accept as an app folder, because they hold its own files.</summary>
/// <param name="BuildsRoot">Where Build from source keeps its builds. It sits inside the data folder, but a finished build's <c>bundle</c> folder may be an app folder.</param>
/// <param name="AppsRoot">Where the Catalog puts the apps it downloads (<c>data/apps</c>). Each app is a folder directly inside it, and that folder may be an app folder.</param>
/// <param name="AllowedFolders">Exact folders Helios itself put in place (the shipped sample app) that may be app folders wherever Helios is installed.</param>
public sealed record LibraryOptions(IReadOnlyList<string> ProtectedFolders, string? BuildsRoot = null, IReadOnlyList<string>? AllowedFolders = null, string? AppsRoot = null);

/// <summary>The result of checking a typed folder: the normalized path, or why it was refused, and what Helios found there.</summary>
public sealed record FolderCheck(string? Path, string? Error, string? Detail);

/// <summary>One folder in the picker. <c>Files</c> is how many files sit directly in it (null when unreadable or for a drive); <c>More</c> means there are more than counted.</summary>
public sealed record FolderEntry(string Name, string Path, int? Files, bool More);

/// <summary>A step in the picker's path trail.</summary>
public sealed record FolderCrumb(string Name, string Path);

/// <summary>
/// What the folder picker shows. <c>Path</c> is null at the top (the host's drives). <c>UseError</c> is why this folder can't be chosen (null when it can);
/// <c>Error</c> is why it can't even be listed. Only folder names are ever listed, never file names or contents.
/// </summary>
public sealed record FolderListing(string? Path, string? Parent, IReadOnlyList<FolderCrumb> Trail, IReadOnlyList<FolderEntry> Folders, bool Truncated, string? Error, string? UseError, int Files);

/// <param name="Playable">True when the app's folder and what runs it are in place (opening it is built in a later step).</param>
public sealed record StatusInfo(string Text, string Tone, string Reason, bool Playable);

/// <summary>An app as the pages show it: the row, the name of what runs it, and its status.</summary>
public sealed record ItemRow(LibraryItem Item, string RunsWithName, StatusInfo Status);

/// <summary>Something an app can run with: the built-in WebAssembly provider (when an admin offers it) or an installed provider.</summary>
public sealed record RunsWithOption(string Id, string Name);

/// <summary>What the Add and Edit app form sends (and, for <c>ApproveRewrittenBuild</c>, what the server itself sets: it is never read from a form). Everything is checked again on the server. <c>Outside</c> is a value per option id; only "on" allows anything (see <see cref="Helios.Domain.OutsideChoices"/>).</summary>
public sealed record AppForm(
    string? Name,
    string? Category,
    string? FolderPath,
    bool UseAppFolder,
    string? Provider,
    bool OperatorStated,
    bool ApproveBuild,
    string? Fingerprint,
    string? DataFolder = null,
    IReadOnlyDictionary<string, string>? Outside = null,
    bool ApproveRewrittenBuild = false);

/// <summary>
/// The outcome of saving an app: its id when saved (with what to record in the audit log), an error in plain words, or, for an app that carries its own
/// build, the build Helios found and its fingerprint, waiting for the admin to approve it.
/// </summary>
public sealed record SaveAppResult(int? Id, string? Error, GateResult? BuildToApprove, string? AuditDetails, bool Changed);

public sealed record LibraryCounts(int Apps, int Providers, int Categories = 0, int Catalog = 0);

public sealed record LibraryTabsModel(string Active, LibraryCounts Counts);
