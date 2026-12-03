// SPDX-License-Identifier: BUSL-1.1
using Helios.Data;
using Helios.Domain;
using Helios.Host.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Helios.Tests.Integration;

/// <summary>Warnings, errors and major events reach the audit log (area System) and a daily file, cleaned of secrets, without flooding either.</summary>
public sealed partial class PageTests
{
    private string LogsFolder => Path.Combine(_dir, "data", "logs");

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private async Task<List<AuditEntry>> SystemEntriesAsync(Func<AuditEntry, bool>? where = null)
    {
        var all = (await AuditEntriesAsync()).Where(e => e.Area == AuditAreas.System);
        return (where is null ? all : all.Where(where)).ToList();
    }

    private async Task<List<AuditEntry>> WaitForSystemEntriesAsync(Func<AuditEntry, bool> where, int count = 1)
    {
        for (var i = 0; i < 100; i++)
        {
            var found = await SystemEntriesAsync(where);
            if (found.Count >= count) return found;
            await Task.Delay(100);
        }
        return await SystemEntriesAsync(where);
    }

    private ILogger Logger(string category) => _factory!.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category);

    [Fact]
    public async Task A_warning_or_error_in_the_host_becomes_a_System_entry_without_secrets_and_with_the_stack_only_in_the_file()
    {
        await SetUpAdminAsync();
        const string token = "CfDJ8SECRETLAUNCHTOKENSECRETLAUNCHTOKENabcdefghijklmnop";
        Exception? thrown = null;
        try { throw new InvalidOperationException($"could not open /t/{token}/app/index.html password=hunter2"); } catch (Exception e) { thrown = e; }

        Logger("Helios.Host.Library.TestPart").LogError(thrown, "Opening failed for /t/{Token}/app", token);
        var entries = await WaitForSystemEntriesAsync(e => e.Details != null && e.Details.Contains("TestPart", StringComparison.Ordinal));

        var entry = Assert.Single(entries);
        Assert.Equal("Helios", entry.Actor);
        Assert.Equal(AuditTones.Bad, entry.Tone);
        Assert.Contains("/t/…", entry.Action);
        Assert.Contains("InvalidOperationException", entry.Details);
        var stored = $"{entry.Action} {entry.Details}";
        Assert.DoesNotContain(token, stored);
        Assert.DoesNotContain("hunter2", stored);
        Assert.DoesNotContain("   at ", stored); // no stack in the database or on the page

        // The file has it all (scrubbed), including the stack.
        string fileText = "";
        for (var i = 0; i < 50 && !fileText.Contains("TestPart", StringComparison.Ordinal); i++)
        {
            await Task.Delay(100);
            fileText = Directory.Exists(LogsFolder) ? string.Concat(Directory.GetFiles(LogsFolder, "helios-*.log").Select(File.ReadAllText)) : "";
        }
        Assert.Contains("ERROR [TestPart]", fileText);
        Assert.Contains("InvalidOperationException", fileText);
        Assert.Contains("   at ", fileText);
        Assert.DoesNotContain(token, fileText);
        Assert.DoesNotContain("hunter2", fileText);

        Logger("Helios.Host.Library.TestPart2").LogWarning("A softer problem");
        var warn = Assert.Single(await WaitForSystemEntriesAsync(e => e.Details == "TestPart2"));
        Assert.Equal(AuditTones.Warn, warn.Tone);
    }

    [Fact]
    public async Task Information_the_audit_logs_own_failures_and_a_harmless_start_up_warning_are_not_recorded()
    {
        await SetUpAdminAsync();
        Logger("Helios.Host.Library.Quiet").LogInformation("Only information");
        Logger(typeof(AuditLog).FullName!).LogWarning("Couldn't write an audit entry (would loop)");
        Logger("Microsoft.AspNetCore.Server.Kestrel").LogWarning("Overriding address(es) 'http://localhost:5171'. Binding to endpoints defined via IConfiguration and/or UseKestrel() instead.");
        Logger("Microsoft.EntityFrameworkCore.Migrations").LogWarning("The migration operation 'PRAGMA foreign_keys = 0;' from migration 'Example' cannot be executed in a transaction.");
        Logger("Helios.Host.Library.Marker").LogWarning("Marker so we know the queue was drained");

        await WaitForSystemEntriesAsync(e => e.Details == "Marker");
        var everything = string.Join('\n', (await SystemEntriesAsync()).Select(e => $"{e.Action} {e.Details}"));
        Assert.DoesNotContain("Only information", everything);
        Assert.DoesNotContain("would loop", everything);
        Assert.DoesNotContain("Overriding address", everything);
        Assert.DoesNotContain("The migration operation", everything);
    }

    [Fact]
    public async Task The_same_problem_is_written_once_then_summed_up_and_a_flood_is_capped_per_minute()
    {
        await SetUpAdminAsync();
        var audit = _factory!.Services.GetRequiredService<AuditLog>();
        var clock = new FixedClock(DateTimeOffset.UtcNow);
        var queue = new SystemLogQueue(Path.Combine(_dir, "writer-logs"));
        var writer = new SystemLogWriter(queue, audit, clock, _factory.Services.GetRequiredService<ILogger<SystemLogWriter>>());
        SystemLogItem Item(string text, string where) => new(clock.GetUtcNow().UtcDateTime, LogLevel.Warning, text, where, null, null, IsEvent: false);

        // Five of the same problem: one entry now.
        for (var i = 0; i < 5; i++) await writer.HandleAsync(Item("Disk is nearly full", "SameThing"));
        Assert.Single(await SystemEntriesAsync(e => e.Details == "SameThing"));

        // Ten minutes later it happens again: the four held back are summed up, then the new one is written.
        clock.Now = clock.Now.AddMinutes(11);
        await writer.HandleAsync(Item("Disk is nearly full", "SameThing"));
        var same = await SystemEntriesAsync(e => e.Details != null && e.Details.StartsWith("Since ", StringComparison.Ordinal) || e.Details == "SameThing");
        Assert.Contains(same, e => e.Action == "Happened 4 more times: Disk is nearly full");
        Assert.Equal(2, same.Count(e => e.Action == "Disk is nearly full"));

        // A flood of different problems in one minute: 20 are written, then one note, the rest go to the file only.
        clock.Now = clock.Now.AddMinutes(1);
        for (var i = 0; i < 40; i++) await writer.HandleAsync(Item($"Flood {i}", "FloodTest"));
        Assert.Equal(20, (await SystemEntriesAsync(e => e.Details == "FloodTest")).Count);
        Assert.Single(await SystemEntriesAsync(e => e.Action.StartsWith("More than 20 warnings", StringComparison.Ordinal)));
        Assert.Equal(40, File.ReadAllLines(Directory.GetFiles(queue.Folder, "helios-*.log").Single()).Count(l => l.Contains("[FloodTest]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Old_log_files_are_removed_after_30_days_and_recent_ones_are_kept()
    {
        await SetUpAdminAsync();
        var folder = Path.Combine(_dir, "purge-logs");
        Directory.CreateDirectory(folder);
        var old = Path.Combine(folder, "helios-2020-01-01.log");
        var recent = Path.Combine(folder, "helios-recent.log");
        File.WriteAllText(old, "old"); File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-31));
        File.WriteAllText(recent, "recent"); File.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddDays(-5));

        var writer = new SystemLogWriter(new SystemLogQueue(folder), _factory!.Services.GetRequiredService<AuditLog>(), TimeProvider.System, _factory.Services.GetRequiredService<ILogger<SystemLogWriter>>());
        await writer.StartAsync(CancellationToken.None);
        for (var i = 0; i < 50 && File.Exists(old); i++) await Task.Delay(100);
        await writer.StopAsync(CancellationToken.None);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public async Task Starting_is_recorded_and_the_Needs_attention_tab_shows_only_notices_and_problems_with_a_count()
    {
        var admin = await SetUpAdminAsync();
        await WaitForSystemEntriesAsync(e => e.Action == "Helios started");
        Logger("Helios.Host.Library.TabTest").LogError("Something broke for the tab");
        await WaitForSystemEntriesAsync(e => e.Details == "TabTest");
        await AddAuditEntryAsync("sam", "Opened a calm app", DateTime.UtcNow, AuditAreas.Apps, "Fine");

        var all = await GetAsync(admin, AuditPage);
        Assert.Contains("Helios started", all);
        Assert.Contains("Opened a calm app", all);
        Assert.Contains("Needs attention", all);

        var attention = await GetAsync(admin, $"{AuditPage}?outcome=attention");
        Assert.Contains("Something broke for the tab", attention);
        Assert.DoesNotContain("Opened a calm app", attention);
        Assert.DoesNotContain("Helios started", attention);
        Assert.Matches(@"\d+ in the last 24 hours", attention);

        var system = await GetAsync(admin, $"{AuditPage}?what=System");
        Assert.Contains("Helios started", system);
        Assert.DoesNotContain("Opened a calm app", system);

        var csv = await GetAsync(admin, $"{AuditPage}?handler=Export&outcome=attention");
        Assert.Contains("Something broke for the tab", csv);
        Assert.DoesNotContain("Opened a calm app", csv);

        var overview = await GetAsync(admin, "/Admin");
        Assert.Contains("attention in the last 24 hours", overview);
        Assert.Contains("outcome=attention", overview);
    }
}
