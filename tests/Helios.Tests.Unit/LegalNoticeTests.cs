// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;

namespace Helios.Tests.Unit;

public class LegalNoticeTests
{
    [Fact]
    public void CurrentVersion_matches_the_last_updated_date_in_LEGAL_md()
    {
        var legal = File.ReadAllText(Path.Combine(FindRepoRoot(), "LEGAL.md"));

        Assert.Contains($"*Last updated: {LegalNotice.CurrentVersion}*", legal);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) return dir.FullName;
        }

        throw new DirectoryNotFoundException("Could not find the repository root from the test output folder.");
    }
}
