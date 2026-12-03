// SPDX-License-Identifier: BUSL-1.1
#:property PublishAot=false
// Load test for a throwaway Helios (plan W15, "Smaller and faster under load"): several real people playing at once, in the same app or in different apps.
//
// It signs in as the throwaway's admin (the generated test password is read from its sign-in file and never printed), makes sure two apps exist (Helios Check and
// a copy of it under another name, each on its own app port), creates N members through the admin page, takes each member through the first sign-in (Legal Notice,
// own password), has each state that they own the app and open it, and then drives every person the way a browser would: its own HttpClient and connection pool
// (at most 6 connections to the app's address, like a browser), a few requests at a time for the app's page, script, module and one 64 KB block of the module,
// now and then a portal page (/Player) with the person's own sign-in cookie. A canary asks /api/health every 100 ms from a separate client, which shows
// stalls in the host that the people's own latency hides. The host's CPU and memory come from its process id (the throwaway writes pid.txt).
//
// Start the host like this (build first; the Release build is the one to measure; the limits are raised because ten people share one address here):
//   dotnet build -c Release src/Helios.Host
//   pwsh scripts/throwaway-host.ps1 -Name perf -Release -ExtraEnv 'Helios__RequestsPerMinute=0;Helios__SignInsPerMinute=1000'
//   dotnet run scripts/load-test.cs -- data/throwaway/perf --label "baseline"
// Then stop the host by the process id the script printed (never by name), and delete data/throwaway/perf.
//
// Options: --users 10  --seconds 20  --warmup 5  --parallel 4 (requests in flight per person)  --think-ms 0 (pause after each request, 0 = as fast as it will go)
//          --portal-every 25 (one portal page per this many app requests, 0 = none)  --apps 2 (1 = everyone in Helios Check)  --label "text"
//          --out artifacts/load-test/results.md (a row is appended)  --pid 1234 (default: pid.txt)
// The first --warmup seconds are reported on their own (that is where compressed copies are first made); the rest is the steady state that the numbers compare.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

var positional = args.Where(a => !a.StartsWith("--")).ToList();
string Opt(string name, string fallback) { var i = Array.IndexOf(args, "--" + name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
if (positional.Count == 0 || args.Contains("--help")) { Console.WriteLine("Usage: dotnet run scripts/load-test.cs -- <throwaway data folder> [--label text] [--users 10] [--seconds 20] [--warmup 5] [--parallel 4] [--think-ms 0] [--portal-every 25] [--apps 2] [--out file] [--pid n]"); return 1; }

var hostDir = Path.GetFullPath(positional[0]);
var signIn = File.ReadAllLines(Path.Combine(hostDir, "sign-in.txt"));
var adminUser = signIn.First(l => l.StartsWith("user name:")).Split(':', 2)[1].Trim();
var adminPassword = signIn.First(l => l.StartsWith("password:")).Split(':', 2)[1].Trim();
var baseUrl = Regex.Match(signIn.First(l => l.StartsWith("host:")), @"https?://[^\s]+").Value.TrimEnd('/');
var users = int.Parse(Opt("users", "10"));
var seconds = double.Parse(Opt("seconds", "20"));
var warmup = double.Parse(Opt("warmup", "5"));
var parallel = int.Parse(Opt("parallel", "4"));
var thinkMs = int.Parse(Opt("think-ms", "0"));
var portalEvery = int.Parse(Opt("portal-every", "25"));
var appCount = Math.Clamp(int.Parse(Opt("apps", "2")), 1, 2);
var label = Opt("label", "unlabelled");
var outFile = Opt("out", Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "load-test", "results.md"));
var pidText = Opt("pid", File.Exists(Path.Combine(hostDir, "pid.txt")) ? File.ReadAllText(Path.Combine(hostDir, "pid.txt")).Trim() : "");
const string StarterPassword = "load-test-starter-1";
const string OwnPassword = "load-test-own-pass-22";

Process? host = null;
if (int.TryParse(pidText, out var pid)) { try { host = Process.GetProcessById(pid); } catch (ArgumentException) { } }
if (host is null) Console.WriteLine("(no host process id: CPU and memory will not be reported)");
else if (!(host.MainModule?.FileName ?? "").Contains(@"\Release\", StringComparison.OrdinalIgnoreCase)) Console.WriteLine("NOTE: the host is not the Release build; measure a Release build for numbers worth comparing.");

// ------------------------------------------------------------------------------------------------ setup through the portal
string TokenOf(string html) => WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
HttpClient Portal() => new(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };

// Opens the page for its anti-forgery token, then posts the form. A sign-in limit answer (429) is waited out. Null when the page was not there to post from.
async Task<(HttpStatusCode Status, string Body, string? Location)?> Post(HttpClient c, string tokenPage, string url, params (string, string)[] fields)
{
    for (var attempt = 0; attempt < 6; attempt++)
    {
        var page = await c.GetAsync(tokenPage);
        if (page.StatusCode != HttpStatusCode.OK) return null;
        var token = TokenOf(await page.Content.ReadAsStringAsync());
        if (token.Length == 0) return null;
        var form = fields.Select(f => KeyValuePair.Create(f.Item1, f.Item2)).Append(KeyValuePair.Create("__RequestVerificationToken", token));
        var r = await c.PostAsync(url, new FormUrlEncodedContent(form));
        if (r.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(7000); continue; }
        return (r.StatusCode, await r.Content.ReadAsStringAsync(), r.Headers.Location?.OriginalString);
    }
    throw new Exception("still rate limited after waiting; start the host with Helios__SignInsPerMinute=1000 (see the top of this file)");
}

var admin = Portal();
Console.WriteLine($"signing in to {baseUrl} as {adminUser}");
var login = await Post(admin, "/Login", "/Login", ("Input.UserName", adminUser), ("Input.Password", adminPassword));
if (login is not { Status: HttpStatusCode.Redirect }) throw new Exception("the admin could not sign in");

Dictionary<string, int> AppIds(string html) =>
    Regex.Matches(html, "data-name=\"([^\"]+)\"[^>]*href=\"/Player\\?appId=(\\d+)\"").ToDictionary(m => WebUtility.HtmlDecode(m.Groups[1].Value), m => int.Parse(m.Groups[2].Value));
var apps = AppIds(await admin.GetStringAsync("/"));
if (!apps.ContainsKey("Helios Check")) throw new Exception("Helios Check is not in the library (scripts/throwaway-host.ps1 adds it)");

if (appCount == 2 && !apps.ContainsKey("Helios Check B"))
{
    // a second app: a copy of the shipped Helios Check build under another name, so people are in two apps on two ports
    var repo = Directory.GetCurrentDirectory();
    var source = Path.Combine(repo, "samples", "helios-check", "dist");
    var copy = Path.Combine(hostDir, "apps", "check-b");
    if (!Directory.Exists(copy))
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(copy, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    (string, string)[] form = [("Name", "Helios Check B"), ("Category", "App"), ("FolderPath", copy), ("UseAppFolder", "true"), ("Operator", "true")];
    var shown = await Post(admin, "/Admin/Library/Add", "/Admin/Library/Add?handler=Save", form);
    for (var i = 0; i < 60 && shown?.Body.Contains("id=\"checking\"") == true; i++) { await Task.Delay(1000); shown = await Post(admin, "/Admin/Library/Add", "/Admin/Library/Add?handler=Save", form); }
    var fingerprint = Regex.Match(shown?.Body ?? "", "name=\"Fingerprint\" value=\"([0-9a-f]{64})\"").Groups[1].Value;
    if (fingerprint.Length != 64) throw new Exception("the second app was not offered for approval");
    var added = await Post(admin, "/Admin/Library/Add", "/Admin/Library/Add?handler=Save", [.. form, ("ApproveBuild", "true"), ("Fingerprint", fingerprint)]);
    if (added is not { Status: HttpStatusCode.Redirect }) throw new Exception("the second app was not added");
    apps = AppIds(await admin.GetStringAsync("/"));
}
var appIds = new[] { apps["Helios Check"] }.Concat(appCount == 2 ? [apps["Helios Check B"]] : []).ToArray();

// ------------------------------------------------------------------------------------------------ the people
var people = new List<Person>();
Console.WriteLine($"setting up {users} people across {appIds.Length} app(s)");
for (var n = 1; n <= users; n++)
{
    var name = $"lt-user-{n}";
    await Post(admin, "/Admin/Users", "/Admin/Users?handler=Add", ("Input.UserName", name), ("Input.Password", StarterPassword));   // already there on a second run: ignored
    var c = Portal();
    var signedIn = await Post(c, "/Login", "/Login", ("Input.UserName", name), ("Input.Password", StarterPassword));
    if (signedIn is not { Status: HttpStatusCode.Redirect }) signedIn = await Post(c, "/Login", "/Login", ("Input.UserName", name), ("Input.Password", OwnPassword));
    if (signedIn is not { Status: HttpStatusCode.Redirect }) throw new Exception($"{name} could not sign in");
    await Post(c, "/Account/Terms", "/Account/Terms", ("Accept", "true"));                                                          // null when there is nothing left to accept
    await Post(c, "/Account/Password", "/Account/Password", ("Input.NewPassword", OwnPassword), ("Input.ConfirmPassword", OwnPassword));
    var appId = appIds[(n - 1) % appIds.Length];
    await Post(c, $"/Entitlement?appId={appId}", $"/Entitlement?appId={appId}", ("Owns", "true"));
    var opened = await Post(c, $"/Player?appId={appId}", $"/Player?handler=Open&appId={appId}");
    if (opened is not { Status: HttpStatusCode.Redirect }) throw new Exception($"{name} could not open the app (answer {opened?.Status})");
    var launch = await c.GetStringAsync("/Launch");
    var frame = WebUtility.HtmlDecode(Regex.Match(launch, "data-src=\"([^\"]+)\"").Groups[1].Value);
    if (frame.Length == 0) throw new Exception($"{name} was not given the app's address");
    var root = frame[..(frame.LastIndexOf("/app/", StringComparison.Ordinal) + 1)];
    var appClient = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 6, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(60) };
    appClient.DefaultRequestHeaders.AcceptEncoding.ParseAdd("br, gzip");
    people.Add(new Person(name, appId, c, appClient, [
        (frame, "iframe"), (root + "app/index.js", "script"), (root + "app/index.wasm", "empty"),
        (root + "app/index.wasm?helios-block=0&helios-size=65536", "empty"), (root + "app/NOTICES-NOTICE.txt", "empty")]));
}
Console.WriteLine($"ready; {people.Count(p => p.AppId == appIds[0])} in the first app" + (appIds.Length > 1 ? $", {people.Count(p => p.AppId == appIds[1])} in the second" : ""));

// ------------------------------------------------------------------------------------------------ the run
var samples = new ConcurrentBag<Sample>();
var clock = Stopwatch.StartNew();
var stop = false;
var hostLog = Path.Combine(hostDir, "out.txt");
var logStart = File.Exists(hostLog) ? new FileInfo(hostLog).Length : 0;
TimeSpan cpuAtWarm = TimeSpan.Zero, cpuAtStart = TimeSpan.Zero;
long peakPrivate = 0, peakWorking = 0; var peakThreads = 0;
if (host is not null) { host.Refresh(); cpuAtStart = host.TotalProcessorTime; }

async Task One(HttpClient client, string url, string dest, Kind kind)
{
    var t0 = clock.Elapsed.TotalSeconds; var sw = Stopwatch.StartNew(); var status = 0;
    try
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (dest.Length > 0) req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", dest);
        using var r = await client.SendAsync(req);
        await r.Content.ReadAsByteArrayAsync();
        status = (int)r.StatusCode;
    }
    catch { status = -1; }
    samples.Add(new Sample(t0, sw.Elapsed.TotalMilliseconds, status is >= 200 and < 300, kind));
}

var workers = people.SelectMany(p => Enumerable.Range(0, parallel).Select(w => Task.Run(async () =>
{
    var i = w;
    while (!stop)
    {
        var (url, dest) = p.Paths[i % p.Paths.Length];
        await One(p.App, url, dest, Kind.App);
        i++;
        if (portalEvery > 0 && w == 0 && i % portalEvery == 0) await One(p.Portal, "/Player", "", Kind.Portal);
        if (thinkMs > 0) await Task.Delay(thinkMs);
    }
}))).ToList();

var canaryClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
var canary = Task.Run(async () => { while (!stop) { await One(canaryClient, baseUrl + "/api/health", "", Kind.Canary); await Task.Delay(100); } });
var sampler = Task.Run(async () =>
{
    var warmed = false;
    while (!stop)
    {
        if (host is not null)
        {
            host.Refresh();
            peakPrivate = Math.Max(peakPrivate, host.PrivateMemorySize64); peakWorking = Math.Max(peakWorking, host.WorkingSet64); peakThreads = Math.Max(peakThreads, host.Threads.Count);
            if (!warmed && clock.Elapsed.TotalSeconds >= warmup) { cpuAtWarm = host.TotalProcessorTime; warmed = true; }
        }
        await Task.Delay(500);
    }
});

Console.WriteLine($"running {users} people x {parallel} in flight for {seconds:0} s ({warmup:0} s warm-up) ...");
await Task.Delay(TimeSpan.FromSeconds(seconds));
stop = true;
await Task.WhenAll(workers.Append(canary).Append(sampler));
var ended = clock.Elapsed.TotalSeconds;
TimeSpan cpuAtEnd = TimeSpan.Zero;
if (host is not null) { host.Refresh(); cpuAtEnd = host.TotalProcessorTime; }

// ------------------------------------------------------------------------------------------------ the report
static double Pct(double[] sorted, double p) => sorted.Length == 0 ? 0 : sorted[(int)Math.Min(sorted.Length - 1, p * sorted.Length)];
var all = samples.ToArray();
(int N, double PerSecond, double P50, double P95, double P99, double Max, int Errors) Stats(IEnumerable<Sample> set, double from, double to)
{
    var s = set.Where(x => x.At >= from && x.At < to).ToArray();
    var ms = s.Select(x => x.Ms).OrderBy(x => x).ToArray();
    return (s.Length, s.Length / Math.Max(0.001, to - from), Pct(ms, .5), Pct(ms, .95), Pct(ms, .99), ms.Length == 0 ? 0 : ms[^1], s.Count(x => !x.Ok));
}
var appWarm = Stats(all.Where(x => x.Kind == Kind.App), 0, warmup);
var app = Stats(all.Where(x => x.Kind == Kind.App), warmup, ended);
var portal = Stats(all.Where(x => x.Kind == Kind.Portal), warmup, ended);
var can = Stats(all.Where(x => x.Kind == Kind.Canary), warmup, ended);
var stalls = all.Count(x => x.Kind == Kind.Canary && x.At >= warmup && x.Ms > 200);
var requests = all.Count(x => x.Kind != Kind.Canary && x.At >= warmup);
var cpuPerRequest = host is null || requests == 0 ? double.NaN : (cpuAtEnd - cpuAtWarm).TotalMilliseconds * 1000 / requests;
var starvation = 0;
if (File.Exists(hostLog))
{
    using var fs = new FileStream(hostLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    fs.Seek(logStart, SeekOrigin.Begin);
    starvation = Regex.Matches(await new StreamReader(fs).ReadToEndAsync(), "thread pool starvation").Count;
}

var sb = new StringBuilder();
sb.AppendLine($"Load test '{label}' on {DateTime.Now:yyyy-MM-dd HH:mm}: {users} people, {appIds.Length} app(s), {parallel} requests in flight each, think {thinkMs} ms, {seconds:0} s (first {warmup:0} s apart)");
sb.AppendLine($"  warm-up   app files : {appWarm.N,6} requests  {appWarm.PerSecond,7:F0}/s  p50 {appWarm.P50,7:F1} ms  p95 {appWarm.P95,7:F1} ms  p99 {appWarm.P99,7:F1} ms  max {appWarm.Max,7:F0} ms  errors {appWarm.Errors}");
sb.AppendLine($"  steady    app files : {app.N,6} requests  {app.PerSecond,7:F0}/s  p50 {app.P50,7:F1} ms  p95 {app.P95,7:F1} ms  p99 {app.P99,7:F1} ms  max {app.Max,7:F0} ms  errors {app.Errors}");
sb.AppendLine($"  steady    portal    : {portal.N,6} requests  {portal.PerSecond,7:F1}/s  p50 {portal.P50,7:F1} ms  p95 {portal.P95,7:F1} ms  p99 {portal.P99,7:F1} ms  max {portal.Max,7:F0} ms  errors {portal.Errors}");
sb.AppendLine($"  steady    canary    : {can.N,6} requests (/api/health every 100 ms)  p50 {can.P50,5:F1} ms  p99 {can.P99,6:F1} ms  max {can.Max,6:F0} ms  stalls over 200 ms: {stalls}  errors {can.Errors}");
if (host is not null)
    sb.AppendLine($"  host      : CPU {cpuPerRequest,6:F0} us per request (steady state, all of the host's processor time)  private memory peak {peakPrivate / 1048576} MB  working set peak {peakWorking / 1048576} MB  threads {peakThreads}  thread-pool starvation warnings {starvation}");
Console.WriteLine();
Console.Write(sb.ToString());

Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
if (!File.Exists(outFile)) File.WriteAllText(outFile, "| label | date | people | app req/s | app p50 ms | app p95 ms | app p99 ms | portal p95 ms | canary p99 ms | canary max ms | stalls > 200 ms | CPU us/req | private MB | working MB | starvation | errors |\n|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|\n");
File.AppendAllText(outFile, $"| {label} | {DateTime.Now:yyyy-MM-dd HH:mm} | {users} | {app.PerSecond:F0} | {app.P50:F1} | {app.P95:F1} | {app.P99:F1} | {portal.P95:F1} | {can.P99:F1} | {can.Max:F0} | {stalls} | {(double.IsNaN(cpuPerRequest) ? "-" : cpuPerRequest.ToString("F0"))} | {peakPrivate / 1048576} | {peakWorking / 1048576} | {starvation} | {app.Errors + portal.Errors + can.Errors} |\n");
Console.WriteLine($"row appended to {outFile}");
return app.Errors + portal.Errors > 0 ? 2 : 0;

enum Kind { App, Portal, Canary }
record Sample(double At, double Ms, bool Ok, Kind Kind);
record Person(string Name, int AppId, HttpClient Portal, HttpClient App, (string Url, string Dest)[] Paths);
