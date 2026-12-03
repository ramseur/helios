// SPDX-License-Identifier: BUSL-1.1
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Helios.Domain;

namespace Helios.Host.Audit;

/// <summary>One thing the host noticed: a warning, an error, or a major event such as starting up. Already cleaned of secrets.</summary>
/// <param name="Summary">Short, one line: what the audit log shows as "What happened".</param>
/// <param name="Where">The part of Helios that said it (the last part of the logger's name), for the Details column.</param>
/// <param name="ExceptionSummary">The exception's type and message, one line, or null.</param>
/// <param name="ExceptionFull">The full exception with its stack, for the log file only (never stored in the database or shown on a page), or null.</param>
public sealed record SystemLogItem(DateTime At, LogLevel Level, string Summary, string Where, string? ExceptionSummary, string? ExceptionFull, bool IsEvent);

/// <summary>
/// The hand-over point between the host's logging and the code that writes the log file and the audit log. Logging code only ever drops an item here
/// (never waits, never throws), so a slow disk or database can't slow a page down, and up to 1,000 items wait if the writer is behind (the oldest are dropped first).
/// </summary>
public sealed class SystemLogQueue(string folder)
{
    public string Folder { get; } = folder;
    private readonly Channel<SystemLogItem> _channel = Channel.CreateBounded<SystemLogItem>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public ChannelReader<SystemLogItem> Reader => _channel.Reader;

    public void Add(SystemLogItem item) => _channel.Writer.TryWrite(item);

    /// <summary>A major event worth a line in the log and the audit log, for example "Helios started".</summary>
    public void Event(string action, string? details = null) =>
        Add(new SystemLogItem(DateTime.UtcNow, LogLevel.Information, SystemText.OneLine(action, 200), "Helios", details is null ? null : SystemText.OneLine(details, 800), null, IsEvent: true));
}

/// <summary>Cleaning for text that came out of a logger or an exception: nothing secret and nothing multi-line goes into the audit log.</summary>
public static partial class SystemText
{
    [GeneratedRegex(@"/t/[^/\s?""'<>]+")] private static partial Regex LaunchToken();
    [GeneratedRegex(@"[A-Za-z0-9_\-+=]{40,}")] private static partial Regex LongSecret();
    [GeneratedRegex(@"(?i)\b(password|passwd|pwd|secret|token|apikey|api_key|authorization|cookie)\b(\s*[=:]\s*)[^\s,;]+")] private static partial Regex Labelled();

    /// <summary>Launch addresses (<c>/t/&lt;token&gt;/</c>), long token-like strings, and values after words like password or token are replaced by "…".</summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = LaunchToken().Replace(text, "/t/…");
        text = Labelled().Replace(text, "$1$2…");
        return LongSecret().Replace(text, "…");
    }

    /// <summary>Scrubbed, on one line, no longer than <paramref name="max"/>.</summary>
    public static string OneLine(string? text, int max) => AuditLog.Clean(Scrub(text ?? ""), max);
}

/// <summary>
/// Sends the host's warnings and errors to <see cref="SystemLogQueue"/>. Information and below are ignored: only what an admin may need to act on is kept.
/// The audit log's own failures are skipped (they would write to the audit log again), and so is one start-up warning that is harmless.
/// </summary>
public sealed class HeliosLogProvider(SystemLogQueue queue) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ProblemLogger(categoryName, queue);
    public void Dispose() { }

    private sealed class ProblemLogger(string category, SystemLogQueue queue) : ILogger
    {
        private static readonly string[] Skipped = [typeof(AuditLog).FullName!, typeof(SystemLogWriter).FullName!];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && logLevel != LogLevel.None && !Skipped.Contains(category);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            try
            {
                var message = formatter(state, null); // the message only: the exception is added separately so its stack stays out of the audit log
                if (category.StartsWith("Microsoft.AspNetCore.Server.Kestrel", StringComparison.Ordinal) && message.StartsWith("Overriding address", StringComparison.Ordinal)) return;
                // SQLite cannot change some tables inside a transaction, so two of our own migrations say so on every first start. Known and intended, not something to act on.
                if (category == "Microsoft.EntityFrameworkCore.Migrations" && message.StartsWith("The migration operation", StringComparison.Ordinal)) return;
                var where = category[(category.LastIndexOf('.') + 1)..];
                queue.Add(new SystemLogItem(DateTime.UtcNow, logLevel, SystemText.OneLine(message, 200), SystemText.OneLine(where, 80),
                    exception is null ? null : SystemText.OneLine($"{exception.GetType().Name}: {exception.Message}", 400),
                    exception is null ? null : SystemText.Scrub(exception.ToString()), IsEvent: false));
            }
            catch { /* logging must never break the code that logs */ }
        }
    }
}

/// <summary>
/// Writes what <see cref="SystemLogQueue"/> hands over: every item to a daily file under the data folder's <c>logs</c> folder (30 days kept, 20 MB a day at most), and
/// each warning, error and major event to the audit log under "System", so it shows on the Audit log page. To keep the audit log readable and to stop one fault or one
/// hostile client from filling it: the same problem is written once, then summed up ("again N times") when ten minutes have passed, and at most 20 entries a minute are written
/// (the rest still go to the file). Entries are only ever added, as everywhere in the audit log.
/// </summary>
public sealed class SystemLogWriter(SystemLogQueue queue, AuditLog audit, TimeProvider clock, ILogger<SystemLogWriter> log) : BackgroundService
{
    public const int KeepDays = 30;
    public const long MaxFileBytes = 20 * 1024 * 1024;
    public const int PerMinute = 20;
    public static readonly TimeSpan SameProblemWindow = TimeSpan.FromMinutes(10);

    private sealed class Seen { public DateTime Since; public int Repeats; public string Summary = ""; public LogLevel Level; }
    private readonly Dictionary<string, Seen> _seen = [];
    private DateTime _minute = DateTime.MinValue;
    private int _writtenThisMinute;
    private bool _saidOverflow;
    private DateTime _lastPurge = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        PurgeOldFiles();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                tick.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    if (!await queue.Reader.WaitToReadAsync(tick.Token)) break;
                    while (queue.Reader.TryRead(out var item)) await HandleAsync(item);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { /* a quiet minute: just do the housekeeping */ }
                await SumUpAsync(force: false);
                PurgeOldFiles();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { log.LogDebug(e, "The system log writer had a problem."); await Task.Delay(1000, CancellationToken.None); }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        while (queue.Reader.TryRead(out var item)) await HandleAsync(item); // what was said while stopping
        await SumUpAsync(force: true);
    }

    /// <summary>Handles one item; public so a test can drive the writer without a running host.</summary>
    public async Task HandleAsync(SystemLogItem item)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        WriteFile(item, now);

        if (!item.IsEvent)
        {
            var key = $"{item.Level}|{item.Where}|{item.Summary}";
            if (_seen.TryGetValue(key, out var seen) && now - seen.Since < SameProblemWindow) { seen.Repeats++; return; }
            await SumUpAsync(force: false, key);
            _seen[key] = new Seen { Since = now, Summary = item.Summary, Level = item.Level };
        }

        if (now - _minute >= TimeSpan.FromMinutes(1)) { _minute = now; _writtenThisMinute = 0; _saidOverflow = false; }
        if (_writtenThisMinute >= PerMinute)
        {
            if (_saidOverflow) return;
            _saidOverflow = true;
            await audit.RecordAsync("Helios", AuditAreas.System, AuditTones.Warn, $"More than {PerMinute} warnings in a minute", "The rest of this minute are only in the log file, under the logs folder in the data folder.");
            return;
        }
        _writtenThisMinute++;
        var tone = item.IsEvent ? AuditTones.Ok : item.Level >= LogLevel.Error ? AuditTones.Bad : AuditTones.Warn;
        var details = item.IsEvent ? item.ExceptionSummary : string.Join(" · ", new[] { item.Where, item.ExceptionSummary }.Where(s => !string.IsNullOrEmpty(s)));
        await audit.RecordAsync("Helios", AuditAreas.System, tone, item.Summary, details);
    }

    /// <summary>Writes "happened N more times" for each problem whose ten minutes are over (or all of them when forcing, or just <paramref name="only"/>).</summary>
    private async Task SumUpAsync(bool force, string? only = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var (key, seen) in _seen.ToList())
        {
            if (only is not null) { if (key != only) continue; }
            else if (!force && now - seen.Since < SameProblemWindow) continue;

            _seen.Remove(key);
            if (seen.Repeats == 0) continue;
            await audit.RecordAsync("Helios", AuditAreas.System, seen.Level >= LogLevel.Error ? AuditTones.Bad : AuditTones.Warn,
                $"Happened {seen.Repeats} more {(seen.Repeats == 1 ? "time" : "times")}: {seen.Summary}",
                $"Since {TimeZoneInfo.ConvertTimeFromUtc(seen.Since, TimeZoneInfo.Local):HH:mm}; the log file has each one.");
        }
    }

    private void WriteFile(SystemLogItem item, DateTime now)
    {
        try
        {
            Directory.CreateDirectory(queue.Folder);
            var local = TimeZoneInfo.ConvertTimeFromUtc(item.At, TimeZoneInfo.Local);
            var path = Path.Combine(queue.Folder, $"helios-{local:yyyy-MM-dd}.log");
            if (File.Exists(path) && new FileInfo(path).Length > MaxFileBytes) return; // a day's file is capped; the audit log still has the first of each problem
            var level = item.IsEvent ? "EVENT" : item.Level >= LogLevel.Error ? "ERROR" : "WARN ";
            var text = new StringBuilder().Append(local.ToString("yyyy-MM-dd HH:mm:ss")).Append(' ').Append(level).Append(" [").Append(item.Where).Append("] ").Append(item.Summary);
            if (item.ExceptionSummary is not null) text.Append(" | ").Append(item.ExceptionSummary);
            if (item.ExceptionFull is not null) text.AppendLine().Append(string.Join(Environment.NewLine, item.ExceptionFull.Split('\n').Select(l => "    " + l.TrimEnd('\r'))));
            File.AppendAllText(path, text.AppendLine().ToString(), Encoding.UTF8);
        }
        catch { /* a full disk or a locked file must not stop the host; the audit entry is still written */ }
    }

    private void PurgeOldFiles()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (now - _lastPurge < TimeSpan.FromHours(1)) return;
        _lastPurge = now;
        try
        {
            if (!Directory.Exists(queue.Folder)) return;
            foreach (var file in Directory.EnumerateFiles(queue.Folder, "helios-*.log"))
                if (File.GetLastWriteTimeUtc(file) < now.AddDays(-KeepDays)) File.Delete(file);
        }
        catch { /* try again in an hour */ }
    }
}
