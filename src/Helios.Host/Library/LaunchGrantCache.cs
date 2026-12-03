// SPDX-License-Identifier: BUSL-1.1
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Helios.Domain;

namespace Helios.Host.Library;

/// <summary>
/// What a launch token was found to allow: its claims and the plan for the app it opens, and what was found out about each file it has asked for (see <see cref="ServedFile"/>),
/// so the folder is not walked again for every request. It lives exactly as long as the grant does. The headers and the browser's own request still decide the rest.
/// </summary>
public sealed record LaunchGrant(LaunchClaims Claims, LaunchPlan Plan)
{
    /// <summary>The most files remembered for one grant; a build lists far fewer files than this that are asked for in a few seconds.</summary>
    public const int MaxFiles = 2048;

    /// <summary>Files that resolved inside the app's folder, by the path the request asked for. Never a refusal: only a file that was found is remembered.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, ServedFile> Files { get; } = new();
}

/// <summary>
/// What serving one file needs that costs the disk: the real path (after every check that it is inside the app's folder, not a link, not hidden and listed by the build), its
/// size and time, its content type and whether it is a kind that gets a compressed copy. Taken when a grant first sees the file and believed for the grant's few seconds.
/// </summary>
public sealed record ServedFile(string Path, long Length, long Ticks, DateTimeOffset LastModified, string? ContentType, bool Compressible)
{
    public string Stamp => $"{Length:x}-{Ticks:x}";
}

/// <summary>
/// Remembers, for a few seconds, that a launch token passed every check on the app address (its session is open, the person's statement is active, the request arrived on
/// the app's own port, the build is still the approved one), so a burst of file requests, which is what starting a game is, does not repeat the same database reads
/// for every file (plan W15, step 1). Only a token that passed everything is ever remembered, so a flood of made-up tokens costs nothing here, and the list is bounded.
/// <para>
/// Taking access away is still instant. Anything that can end a grant (a session ending or being replaced, a statement revoked or withdrawn, an app edited, approved,
/// checked or removed, a person removed or signed out, a setting such as the app ports changed) saves through the database, and <see cref="GrantInvalidator"/> forgets
/// every grant when such a save succeeds. A request that was checking while that happened is not remembered either (see <see cref="Add"/>). What can still be served for up
/// to <see cref="Lifetime"/> after it happens is only what no save sees: a file or folder changed on disk behind Helios's back.
/// </para>
/// </summary>
public sealed class LaunchGrantCache(TimeProvider clock)
{
    /// <summary>How long a grant is believed without asking again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3);

    /// <summary>The most grants held; past it the expired ones go, and if that is not enough, all of them (they are made again as people ask).</summary>
    public const int MaxEntries = 10_000;

    /// <summary>The token, the app port the request arrived on (null when apps share one address) and whether it was over HTTPS: a grant is for that and nothing else.</summary>
    private readonly record struct Key(string Token, int? Slot, bool Https);
    private readonly record struct Entry(LaunchGrant Grant, long Stamp);

    private readonly ConcurrentDictionary<Key, Entry> _grants = new();
    private long _version;

    public int Count => _grants.Count;

    /// <summary>Changes whenever grants are forgotten. Read it before checking a token and give it to <see cref="Add"/>.</summary>
    public long Version => Interlocked.Read(ref _version);

    public bool TryGet(string token, int? slot, bool https, out LaunchGrant grant)
    {
        if (_grants.TryGetValue(new Key(token, slot, https), out var entry) && clock.GetElapsedTime(entry.Stamp) < Lifetime) { grant = entry.Grant; return true; }
        grant = null!;
        return false;
    }

    /// <summary>Remembers a grant, unless something was invalidated since <paramref name="versionBeforeChecking"/> (the checks may have read what has just changed).</summary>
    public void Add(string token, int? slot, bool https, LaunchGrant grant, long versionBeforeChecking)
    {
        if (Version != versionBeforeChecking) return;
        if (_grants.Count >= MaxEntries) Purge();
        var key = new Key(token, slot, https);
        _grants[key] = new Entry(grant, clock.GetTimestamp());
        if (Version != versionBeforeChecking) _grants.TryRemove(key, out _);   // an invalidation slipped in between the check and the insert
    }

    /// <summary>Forgets every grant: access may just have been taken away.</summary>
    public void Invalidate()
    {
        Interlocked.Increment(ref _version);
        _grants.Clear();
    }

    private void Purge()
    {
        foreach (var (key, entry) in _grants)
            if (clock.GetElapsedTime(entry.Stamp) >= Lifetime) _grants.TryRemove(key, out _);
        if (_grants.Count >= MaxEntries) _grants.Clear();
    }
}

/// <summary>
/// Forgets every launch grant, and every remembered signed-in person (<see cref="Helios.Host.Auth.UserSnapshotCache"/>), when something that decides who may do what has been
/// saved: a session, a statement, an app, a person, a Legal Notice acceptance or a host setting. Hooked into every database save, so a place that changes any of these in
/// future needs no extra line to keep revoking instant.
/// </summary>
public sealed class GrantInvalidator(LaunchGrantCache grants, Helios.Host.Auth.UserSnapshotCache users) : SaveChangesInterceptor
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbContext, object> _pending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) { Note(eventData.Context); return result; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        Note(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result) { Done(eventData.Context); return result; }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
    {
        Done(eventData.Context);
        return ValueTask.FromResult(result);
    }

    // A failed save may still have changed something in a transaction a caller then loses; forgetting too much is harmless, so forget.
    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Done(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken ct = default)
    {
        Done(eventData.Context);
        return Task.CompletedTask;
    }

    private static bool Matters(Type type) => type == typeof(AppSession) || type == typeof(AppStatement) || type == typeof(LibraryItem) || type == typeof(HostUser) || type == typeof(TermsAcceptance) || type == typeof(HostSetting);

    private void Note(DbContext? context)
    {
        if (context is null) return;
        if (context.ChangeTracker.Entries().Any(e => e.State != EntityState.Unchanged && e.State != EntityState.Detached && Matters(e.Entity.GetType())))
            _pending.AddOrUpdate(context, true);
    }

    private void Done(DbContext? context)
    {
        if (context is not null && _pending.Remove(context)) { grants.Invalidate(); users.Invalidate(); }
    }
}
