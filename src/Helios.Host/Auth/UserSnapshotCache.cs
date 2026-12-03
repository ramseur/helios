// SPDX-License-Identifier: BUSL-1.1
using System.Collections.Concurrent;
using Helios.Domain;

namespace Helios.Host.Auth;

/// <summary>
/// Remembers for a few seconds what the database said about a signed-in person (the person, and whether they have accepted the current Legal Notice), so a page and the
/// files and requests it makes read it once instead of once each (plan W15, step 4). <see cref="SessionValidator"/> still checks the cookie itself on every request (its
/// age, the browser it was made in, and that its security stamp is still the person's), and still builds the person's claims from what is remembered.
/// <para>
/// Changes still apply at once. A role change, a new password or stamp, signing out everywhere, accepting the notice, a person being removed: all of these are saved through
/// the database, and <c>GrantInvalidator</c> forgets every remembered person when such a save succeeds, so the very next request reads the database again. A request
/// that was reading while that happened is not remembered (see <see cref="Add"/>).
/// </para>
/// </summary>
public sealed class UserSnapshotCache(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    public const int MaxEntries = 10_000;

    private readonly record struct Entry(HostUser User, bool Terms, long Stamp);
    private readonly ConcurrentDictionary<int, Entry> _users = new();
    private long _version;

    public int Count => _users.Count;

    /// <summary>Changes whenever everyone is forgotten. Read it before reading the database and give it to <see cref="Add"/>.</summary>
    public long Version => Interlocked.Read(ref _version);

    public bool TryGet(int userId, out HostUser user, out bool terms)
    {
        if (_users.TryGetValue(userId, out var entry) && clock.GetElapsedTime(entry.Stamp) < Lifetime) { user = entry.User; terms = entry.Terms; return true; }
        user = null!; terms = false;
        return false;
    }

    /// <summary>Remembers what was read, unless something was invalidated since <paramref name="versionBeforeReading"/> (what was read may already be out of date).</summary>
    public void Add(int userId, HostUser user, bool terms, long versionBeforeReading)
    {
        if (Version != versionBeforeReading) return;
        if (_users.Count >= MaxEntries) Purge();
        _users[userId] = new Entry(user, terms, clock.GetTimestamp());
        if (Version != versionBeforeReading) _users.TryRemove(userId, out _);   // an invalidation slipped in between the check and the insert
    }

    public void Invalidate()
    {
        Interlocked.Increment(ref _version);
        _users.Clear();
    }

    private void Purge()
    {
        foreach (var (id, entry) in _users)
            if (clock.GetElapsedTime(entry.Stamp) >= Lifetime) _users.TryRemove(id, out _);
        if (_users.Count >= MaxEntries) _users.Clear();
    }
}
