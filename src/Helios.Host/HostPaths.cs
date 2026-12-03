// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Host;

/// <summary>
/// Decides where relative paths such as <c>data</c> and <c>providers</c> start. A server uses the folder it is
/// launched from. In development, if the app is running from inside a source checkout, it uses the repository
/// root instead, because <c>dotnet run</c> starts the app deep inside the project's build folder.
/// </summary>
public static class HostPaths
{
    private const string SolutionFile = "Helios.slnx";

    public static string HomeFolder(bool development, string baseDirectory, string currentDirectory) =>
        development && FindSourceRoot(baseDirectory) is { } root ? root : currentDirectory;

    /// <summary>The nearest folder at or above <paramref name="startDirectory"/> that contains the solution file, or null.</summary>
    public static string? FindSourceRoot(string startDirectory)
    {
        for (var dir = new DirectoryInfo(startDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, SolutionFile))) return dir.FullName;
        }

        return null;
    }

    /// <summary>The configured path, or <paramref name="fallback"/>, made absolute against <paramref name="home"/>.</summary>
    public static string Resolve(string? configured, string fallback, string home) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? fallback : configured, home);
}
