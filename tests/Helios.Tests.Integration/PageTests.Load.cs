// SPDX-License-Identifier: BUSL-1.1
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;

namespace Helios.Tests.Integration;

/// <summary>
/// Load on the real host in the test process, no sockets (plan W15, "Smaller and faster under load"): several people signed in at once, in the same app or in different
/// apps, each asking for the app's files the way a browser does and now and then for a portal page. It does nothing in a normal test run; it runs only when asked:
/// <code>
///   set HELIOS_LOAD_TEST=1  (PowerShell: $env:HELIOS_LOAD_TEST='1')
///   set HELIOS_LOAD_LABEL=baseline           (what the row is called)
///   set HELIOS_LOAD_USERS=10  HELIOS_LOAD_SECONDS=10  HELIOS_LOAD_PARALLEL=4  (all optional)
///   dotnet test tests/Helios.Tests.Integration -c Release --filter "FullyQualifiedName~Load_by_hand"
/// </code>
/// It exists because a socket test on some PCs measures the PC, not Helios: on the maintainer's PC a hello-world Kestrel server also stalls for 30 to 60 seconds once ten
/// connections are open at once (a network filter in the way), so <c>scripts/load-test.cs</c> (real sockets, for a cloud machine or any clean PC) cannot be trusted there.
/// This test has no sockets, so the numbers are the host's own work. The client runs in the same process, so processor time and memory are the host's and the client's
/// together; compare a run with another run of the same test, not with a figure from another tool. A row is appended to <c>artifacts/load-test/in-process.md</c>.
/// </summary>
public sealed partial class PageTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }

    [Fact]
    public async Task Load_by_hand_ten_people_in_two_apps()
    {
        if (Environment.GetEnvironmentVariable("HELIOS_LOAD_TEST") != "1") return;   // only when asked

        static int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;
        var people = Env("HELIOS_LOAD_USERS", 10);
        var seconds = Env("HELIOS_LOAD_SECONDS", 10);
        var warmup = Math.Min(Env("HELIOS_LOAD_WARMUP", 3), seconds - 1);
        var parallel = Env("HELIOS_LOAD_PARALLEL", 4);
        var portalEvery = Env("HELIOS_LOAD_PORTAL_EVERY", 25);
        var label = Environment.GetEnvironmentVariable("HELIOS_LOAD_LABEL") ?? "unlabelled";

        Environment.SetEnvironmentVariable("Helios__RequestsPerMinute", "0");       // ten people share one address here
        Environment.SetEnvironmentVariable("Helios__SignInsPerMinute", "1000");
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var ids = new[]
        {
            await AddBundleAppAsync(admin, "Load A", WriteBigBundle(Path.Combine(apps, "Load A"))),
            await AddBundleAppAsync(admin, "Load B", WriteBigBundle(Path.Combine(apps, "Load B"))),
        };

        var team = new List<(HttpClient Person, string[] Urls)>();
        for (var n = 1; n <= people; n++)
        {
            var person = await AddFriendAsync(admin, $"load-{n}");
            Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(person, "/Account/Terms", "/Account/Terms", ("Accept", "true"))).StatusCode);
            Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(person, "/Account/Password", "/Account/Password",
                ("Input.NewPassword", OwnPassword), ("Input.ConfirmPassword", OwnPassword))).StatusCode);
            var id = ids[(n - 1) % ids.Length];
            await StateAsync(person, id);
            var frame = await FrameUrlAsync(person, await OpenAppAsync(person, id));
            var root = frame[..(frame.LastIndexOf("/app/", StringComparison.Ordinal) + 1)];
            team.Add((person, [frame, root + "app/module.wasm", root + "app/module.wasm?helios-block=0&helios-size=65536", root + "app/NOTICES.txt"]));
        }

        var app = new ConcurrentBag<(double At, double Ms, bool Ok)>();
        var portal = new ConcurrentBag<(double At, double Ms, bool Ok)>();
        var clock = Stopwatch.StartNew();
        var stop = false;

        async Task One(HttpClient client, string url, ConcurrentBag<(double, double, bool)> into, string dest)
        {
            var at = clock.Elapsed.TotalSeconds; var sw = Stopwatch.StartNew(); var ok = false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (dest.Length > 0) request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", dest);
                request.Headers.AcceptEncoding.ParseAdd("br, gzip");
                using var r = await client.SendAsync(request);
                await r.Content.ReadAsByteArrayAsync();
                ok = r.IsSuccessStatusCode;
            }
            catch { /* counted as an error */ }
            into.Add((at, sw.Elapsed.TotalMilliseconds, ok));
        }

        var workers = team.SelectMany(t => Enumerable.Range(0, parallel).Select(w => Task.Run(async () =>
        {
            var i = w;
            while (!stop)
            {
                await One(t.Person, t.Urls[i % t.Urls.Length], app, i % t.Urls.Length == 0 ? "iframe" : "empty");
                i++;
                if (portalEvery > 0 && w == 0 && i % portalEvery == 0) await One(t.Person, "/", portal, "");
            }
        }))).ToList();

        // How late the thread pool runs a timer that asked for 20 ms: a host that blocks threads shows it here, not in its own averages.
        var late = new ConcurrentBag<double>();
        var watcher = Task.Run(async () => { while (!stop) { var sw = Stopwatch.StartNew(); await Task.Delay(20); late.Add(Math.Max(0, sw.Elapsed.TotalMilliseconds - 20)); } });

        var process = Process.GetCurrentProcess();
        GC.Collect(); GC.WaitForPendingFinalizers();
        long cpuWarm = 0, allocWarm = 0;
        await Task.Delay(TimeSpan.FromSeconds(warmup));
        process.Refresh(); cpuWarm = (long)process.TotalProcessorTime.TotalMicroseconds; allocWarm = GC.GetTotalAllocatedBytes(false);
        var gen0 = GC.CollectionCount(0); var gen2 = GC.CollectionCount(2);
        await Task.Delay(TimeSpan.FromSeconds(seconds - warmup));
        process.Refresh(); var cpuEnd = (long)process.TotalProcessorTime.TotalMicroseconds; var allocEnd = GC.GetTotalAllocatedBytes(false);
        var gen0End = GC.CollectionCount(0); var gen2End = GC.CollectionCount(2);
        stop = true;
        await Task.WhenAll(workers.Append(watcher));
        var privateMb = process.PrivateMemorySize64 / 1048576; var workingMb = process.WorkingSet64 / 1048576;

        static double Pct(double[] s, double p) => s.Length == 0 ? 0 : s[(int)Math.Min(s.Length - 1, p * s.Length)];
        (int N, double Rate, double P50, double P95, double P99, double Max, int Errors) Stat(ConcurrentBag<(double At, double Ms, bool Ok)> bag)
        {
            var s = bag.Where(x => x.At >= warmup).ToArray(); var ms = s.Select(x => x.Ms).OrderBy(x => x).ToArray();
            return (s.Length, s.Length / (double)(seconds - warmup), Pct(ms, .5), Pct(ms, .95), Pct(ms, .99), ms.Length == 0 ? 0 : ms[^1], s.Count(x => !x.Ok));
        }
        var a = Stat(app); var p = Stat(portal);
        var requests = a.N + p.N;
        var cpuPerRequest = (cpuEnd - cpuWarm) / (double)Math.Max(1, requests);
        var allocPerRequest = (allocEnd - allocWarm) / (double)Math.Max(1, requests) / 1024;
        var lateMs = late.OrderBy(x => x).ToArray();

        var report = new StringBuilder();
        report.AppendLine($"In-process load '{label}': {people} people in 2 apps, {parallel} requests in flight each, {seconds} s (first {warmup} s apart), {DateTime.Now:yyyy-MM-dd HH:mm}");
        report.AppendLine($"  app files : {a.N,6} requests  {a.Rate,7:F0}/s  p50 {a.P50,6:F2} ms  p95 {a.P95,6:F2} ms  p99 {a.P99,6:F2} ms  max {a.Max,6:F0} ms  errors {a.Errors}");
        report.AppendLine($"  portal    : {p.N,6} requests  {p.Rate,7:F1}/s  p50 {p.P50,6:F2} ms  p95 {p.P95,6:F2} ms  p99 {p.P99,6:F2} ms  max {p.Max,6:F0} ms  errors {p.Errors}");
        report.AppendLine($"  process   : CPU {cpuPerRequest,6:F0} us/request (host and client together)  allocated {allocPerRequest,6:F1} KB/request  gen0 {gen0End - gen0} gen2 {gen2End - gen2}  private {privateMb} MB  working set {workingMb} MB");
        report.AppendLine($"  thread pool: a 20 ms timer ran late by p99 {Pct(lateMs, .99):F1} ms, max {(lateMs.Length == 0 ? 0 : lateMs[^1]):F0} ms");
        var outFile = Environment.GetEnvironmentVariable("HELIOS_LOAD_OUT") ?? Path.Combine(RepoRoot(), "artifacts", "load-test", "in-process.md");
        Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
        if (!File.Exists(outFile)) File.WriteAllText(outFile, "| label | date | people | app req/s | app p50 ms | app p95 ms | app p99 ms | portal req/s | portal p95 ms | CPU us/req | alloc KB/req | gen0 | gen2 | private MB | timer late p99 ms | errors |\n|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|\n");
        File.AppendAllText(outFile, $"| {label} | {DateTime.Now:yyyy-MM-dd HH:mm} | {people} | {a.Rate:F0} | {a.P50:F2} | {a.P95:F2} | {a.P99:F2} | {p.Rate:F1} | {p.P95:F2} | {cpuPerRequest:F0} | {allocPerRequest:F1} | {gen0End - gen0} | {gen2End - gen2} | {privateMb} | {Pct(lateMs, .99):F1} | {a.Errors + p.Errors} |\n");
        File.WriteAllText(Path.ChangeExtension(outFile, ".last.txt"), report.ToString());

        Assert.True(a.N > 0, "no app file was fetched");
        Assert.Equal(0, a.Errors + p.Errors);
    }
}
