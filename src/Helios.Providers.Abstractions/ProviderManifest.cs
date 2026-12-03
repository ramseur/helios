// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Providers;

/// <summary>Data describing a third-party program such as an engine or a framework. Helios never loads its code into itself.</summary>
public sealed record ProviderManifest(
    string Id,
    string DisplayName,
    int ContractVersion,
    IReadOnlyList<string> Platforms,
    IReadOnlyList<string> Systems,
    string License,
    ProviderSource Source,
    string? LegalNotice = null,
    string? DefaultCategory = null,
    string Role = ProviderRoles.Engine,
    FrameworkInfo? Framework = null);

/// <summary>What a provider is for. A engine runs apps (it appears in an app's Runs with list); a framework builds them (it never does).</summary>
public static class ProviderRoles
{
    public const string Engine = "engine";
    public const string Framework = "framework";
}

/// <summary>
/// What a framework provider such as Emscripten needs, shown on its card before anything is downloaded.
/// <paramref name="Version"/> is the pinned SDK version; <paramref name="ApproxSizeBytes"/> is the measured installed size.
/// </summary>
public sealed record FrameworkInfo(string Version, long ApproxSizeBytes, string? Homepage = null, FrameworkInstall? Install = null);

/// <summary>
/// How Helios installs an emsdk-based framework without trusting the installer's own downloads: Helios fetches the installer
/// (<paramref name="Emsdk"/>) and every archive in <paramref name="Archives"/> for the host platform itself, checks each against the
/// SHA-256 shipped here, and only then lets the installer run on those already-checked files.
/// </summary>
/// <param name="SdkName">What is passed to the installer's install and activate commands, for example "7.0.1".</param>
public sealed record FrameworkInstall(string SdkName, FrameworkFile Emsdk, IReadOnlyDictionary<string, IReadOnlyList<FrameworkFile>> Archives);

/// <summary>
/// One file to fetch: <paramref name="Name"/> is where it is placed (a plain file name), <paramref name="Sha256"/> lower-case hex.
/// <paramref name="BootstrapInto"/>, when set, is a folder inside the install (forward slashes) that this archive is unpacked into
/// before the installer first runs, because the installer needs it to start: on Windows emsdk.bat cannot run without a Python,
/// and it looks for one at python/3.13.3_64bit. <paramref name="BootstrapTool"/> is the installer's name for that tool: Helios writes it into
/// the installer's ".emsdk_version" marker so the installer counts the tool as installed and does not unpack over the Python it is running from.
/// </summary>
public sealed record FrameworkFile(string Name, string Url, long Size, string Sha256, string? BootstrapInto = null, string? BootstrapTool = null);

/// <summary>Where official releases come from, for example Type "github-release".</summary>
public sealed record ProviderSource(string Type, string Repo, string AssetPattern, ProviderIntegrity? Integrity = null);

/// <summary>
/// What the publisher offers for verifying downloads. Digest is "github-api" (the default: the checksum GitHub
/// shows for a release file) or "none" (the publisher offers nothing, so installs need the user's approval).
/// </summary>
public sealed record ProviderIntegrity(string Digest = "github-api");
