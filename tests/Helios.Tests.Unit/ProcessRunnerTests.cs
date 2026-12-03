// SPDX-License-Identifier: BUSL-1.1
using Helios.Providers.Runtime.Install;

namespace Helios.Tests.Unit;

public sealed class ProcessRunnerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-run-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task A_program_that_prints_without_end_cannot_fill_the_disk_but_still_finishes()
    {
        if (!OperatingSystem.IsWindows()) return; // the installer and the compiler are Windows-only for now
        var log = Path.Combine(_dir, "out.log");
        var runner = new SystemProcessRunner(maxLogBytes: 10_000);

        var exit = await runner.RunAsync(new ProcessSpec("cmd.exe", ["/d", "/c", "for /l %i in (1,1,20000) do @echo a line of output number %i"], _dir,
            new Dictionary<string, string> { ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot")! }, TimeSpan.FromMinutes(2), log), CancellationToken.None);

        Assert.Equal(0, exit);
        var text = File.ReadAllText(log);
        Assert.True(new FileInfo(log).Length < 12_000, $"The log is {new FileInfo(log).Length} bytes.");
        Assert.Contains("a line of output number 1", text);                    // the start is kept
        Assert.DoesNotContain("number 20000", text);                           // the end is dropped
        Assert.Contains("stopped saving this program's output", text);          // and the log says so, once
        Assert.Single(text.Split("stopped saving", StringSplitOptions.None)[1..]);
    }
}
