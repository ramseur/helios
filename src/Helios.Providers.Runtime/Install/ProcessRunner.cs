// SPDX-License-Identifier: BUSL-1.1
using System.Diagnostics;

namespace Helios.Providers.Runtime.Install;

/// <summary>A program to run: fixed arguments (never text from a person), a scrubbed environment, a time limit, and a log file for its output.</summary>
public sealed record ProcessSpec(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment, TimeSpan Timeout, string LogPath);

public interface IProcessRunner
{
    /// <summary>Runs the program to the end, appending its output to the log. Returns its exit code, or throws <see cref="InstallException"/> on timeout.</summary>
    Task<int> RunAsync(ProcessSpec spec, CancellationToken ct);
}

/// <summary>
/// Runs a program with only the environment it is given (nothing inherited, so no secrets), no shell of its own, and its whole process tree
/// stopped on timeout or cancel. This is not a sandbox: the program runs as the Helios account.
/// </summary>
public sealed class SystemProcessRunner(long maxLogBytes = SystemProcessRunner.DefaultMaxLogBytes) : IProcessRunner
{
    /// <summary>A program that prints without end must not fill the disk: past this much, its output is dropped and the log says so.</summary>
    public const long DefaultMaxLogBytes = 20L * 1024 * 1024;

    public async Task<int> RunAsync(ProcessSpec spec, CancellationToken ct)
    {
        var info = new ProcessStartInfo(spec.FileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in spec.Arguments) info.ArgumentList.Add(arg);
        info.Environment.Clear();
        foreach (var (key, value) in spec.Environment) info.Environment[key] = value;

        Directory.CreateDirectory(Path.GetDirectoryName(spec.LogPath)!);
        await using var log = new StreamWriter(new FileStream(spec.LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), System.Text.Encoding.UTF8) { AutoFlush = true };
        var gate = new object();
        long written = 0;
        void Write(string? line)
        {
            if (line is null) return;
            lock (gate)
            {
                if (written > maxLogBytes) return; // already stopped; keep draining the program's output so it never blocks
                written += line.Length + 2;
                if (written > maxLogBytes) log.WriteLine($"[Helios stopped saving this program's output here: the log reached its {maxLogBytes / (1024 * 1024)} MB limit.]");
                else log.WriteLine(line);
            }
        }

        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.ErrorDataReceived += (_, e) => Write(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(spec.Timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            process.WaitForExit(); // let the output readers finish
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new InstallException(InstallFailure.TooLarge, $"The installer ran longer than {spec.Timeout.TotalMinutes:0} minutes and was stopped.");
        }
    }
}
