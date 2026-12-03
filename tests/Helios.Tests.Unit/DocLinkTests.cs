// SPDX-License-Identifier: BUSL-1.1
using System.Text.RegularExpressions;

namespace Helios.Tests.Unit;

/// <summary>The documents link to each other and to files in the repository; a moved or removed file must not leave a dead link behind.</summary>
public sealed partial class DocLinkTests
{
    [GeneratedRegex(@"\]\(([^)\s]+)\)")] private static partial Regex InlineLink();
    [GeneratedRegex(@"^\s*\[[^\]]+\]:\s*(\S+)", RegexOptions.Multiline)] private static partial Regex ReferenceLink();
    [GeneratedRegex(@"```.*?```", RegexOptions.Singleline)] private static partial Regex FencedCode();
    [GeneratedRegex(@"`[^`\n]*`")] private static partial Regex InlineCode();

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Helios.slnx was not found above the test folder.");
    }

    private static IEnumerable<string> Documents(string root)
    {
        foreach (var name in new[] { "README.md", "LEGAL.md", "providers/README.md" })
            if (File.Exists(Path.Combine(root, name))) yield return Path.Combine(root, name);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "doc"), "*.md", SearchOption.AllDirectories)) yield return file;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "samples"), "*.md", SearchOption.AllDirectories)) yield return file;
    }

    [Fact]
    public void Every_relative_link_in_the_documents_points_at_a_file_or_folder_that_exists()
    {
        var root = Root();
        var broken = new List<string>();
        foreach (var document in Documents(root))
        {
            var text = InlineCode().Replace(FencedCode().Replace(File.ReadAllText(document), ""), "");
            var targets = InlineLink().Matches(text).Select(m => m.Groups[1].Value).Concat(ReferenceLink().Matches(text).Select(m => m.Groups[1].Value));
            foreach (var raw in targets)
            {
                var target = raw.Trim('<', '>');
                if (target.Length == 0 || target.StartsWith('#') || Regex.IsMatch(target, @"^[a-zA-Z][a-zA-Z0-9+.-]*:")) continue; // an anchor, or http:, https:, mailto:
                var path = Uri.UnescapeDataString(target.Split('#', 2)[0].Split('?', 2)[0]);
                if (path.Length == 0) continue;
                var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(document)!, path));
                if (!File.Exists(full) && !Directory.Exists(full)) broken.Add($"{Path.GetRelativePath(root, document)} -> {target}");
            }
        }

        Assert.True(broken.Count == 0, "Links to files that do not exist:\n" + string.Join('\n', broken));
    }
}
