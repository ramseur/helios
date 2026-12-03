// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Auth;
using Xunit;

namespace Helios.Tests.Unit;

/// <summary>What was read about a signed-in person is remembered for a few seconds, never across an invalidation, and never when the read began before one.</summary>
public sealed class UserSnapshotCacheTests
{
    private sealed class ManualClock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => 1000;
        public void Advance(TimeSpan by) => Ticks += (long)by.TotalMilliseconds;
    }

    private static HostUser Person(int id = 1, bool admin = false) => new() { Id = id, UserName = "person" + id, IsAdmin = admin, SecurityStamp = "stamp" };

    [Fact]
    public void A_person_is_found_until_the_lifetime_is_over()
    {
        var clock = new ManualClock();
        var cache = new UserSnapshotCache(clock);
        cache.Add(1, Person(), true, cache.Version);

        Assert.True(cache.TryGet(1, out var user, out var terms));
        Assert.Equal("person1", user.UserName);
        Assert.True(terms);
        clock.Advance(UserSnapshotCache.Lifetime - TimeSpan.FromMilliseconds(1));
        Assert.True(cache.TryGet(1, out _, out _));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(cache.TryGet(1, out _, out _));
        Assert.False(cache.TryGet(2, out _, out _));              // someone else was never read
    }

    [Fact]
    public void Invalidating_forgets_everyone_at_once()
    {
        var cache = new UserSnapshotCache(new ManualClock());
        cache.Add(1, Person(1), true, cache.Version);
        cache.Add(2, Person(2, admin: true), false, cache.Version);

        cache.Invalidate();

        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(1, out _, out _));
        Assert.False(cache.TryGet(2, out _, out _));
    }

    [Fact]
    public void A_read_that_began_before_an_invalidation_is_not_remembered()
    {
        var cache = new UserSnapshotCache(new ManualClock());
        var before = cache.Version;               // a request starts reading: the person is an admin
        cache.Invalidate();                       // and is demoted while it reads
        cache.Add(1, Person(admin: true), true, before);

        Assert.False(cache.TryGet(1, out _, out _));   // the old answer must not be believed for the next few seconds
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void The_list_is_bounded()
    {
        var clock = new ManualClock();
        var cache = new UserSnapshotCache(clock);
        for (var i = 0; i < UserSnapshotCache.MaxEntries; i++) cache.Add(i, Person(i), true, cache.Version);
        clock.Advance(UserSnapshotCache.Lifetime);
        cache.Add(-1, Person(-1), true, cache.Version);
        Assert.Equal(1, cache.Count);                                   // expired ones go first
        for (var i = 0; i < UserSnapshotCache.MaxEntries + 5; i++) cache.Add(i, Person(i), true, cache.Version);
        Assert.InRange(cache.Count, 1, UserSnapshotCache.MaxEntries);    // and when none has expired, start over
    }
}
