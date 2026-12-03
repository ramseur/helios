// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Library;
using Xunit;

namespace Helios.Tests.Unit;

/// <summary>What a launch token was granted is remembered for a few seconds, only when it passed everything, only for the same port and scheme, and never across an invalidation.</summary>
public sealed class LaunchGrantCacheTests
{
    private sealed class ManualClock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => 1000;           // one tick is a millisecond
        public void Advance(TimeSpan by) => Ticks += (long)by.TotalMilliseconds;
    }

    private static LaunchGrant Grant(int session = 1) =>
        new(new LaunchClaims(session, "abc", "http://localhost"),
            new LaunchPlan(new LibraryItem { Id = 7, Name = "Pixel" }, "folder", "app/index.html", [], null, "abc"));

    [Fact]
    public void A_grant_is_found_until_its_lifetime_is_over()
    {
        var clock = new ManualClock();
        var cache = new LaunchGrantCache(clock);
        cache.Add("token", 2, false, Grant(), cache.Version);

        Assert.True(cache.TryGet("token", 2, false, out var found));
        Assert.Equal(1, found.Claims.SessionId);
        clock.Advance(LaunchGrantCache.Lifetime - TimeSpan.FromMilliseconds(1));
        Assert.True(cache.TryGet("token", 2, false, out _));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(cache.TryGet("token", 2, false, out _));             // asked again after the lifetime: the checks run again
    }

    [Fact]
    public void A_grant_is_for_the_port_and_the_scheme_it_was_checked_on_and_nothing_else()
    {
        var cache = new LaunchGrantCache(new ManualClock());
        cache.Add("token", 2, false, Grant(), cache.Version);

        Assert.False(cache.TryGet("token", 3, false, out _));             // another app's port
        Assert.False(cache.TryGet("token", null, false, out _));          // the shared address
        Assert.False(cache.TryGet("token", 2, true, out _));              // the same port over https
        Assert.False(cache.TryGet("other", 2, false, out _));             // another token
        Assert.True(cache.TryGet("token", 2, false, out _));
    }

    [Fact]
    public void Invalidating_forgets_every_grant_at_once()
    {
        var cache = new LaunchGrantCache(new ManualClock());
        cache.Add("a", 1, false, Grant(), cache.Version);
        cache.Add("b", 2, false, Grant(), cache.Version);

        cache.Invalidate();

        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet("a", 1, false, out _));
        Assert.False(cache.TryGet("b", 2, false, out _));
    }

    [Fact]
    public void A_check_that_began_before_an_invalidation_is_not_remembered()
    {
        var cache = new LaunchGrantCache(new ManualClock());
        var before = cache.Version;               // a request starts checking: it reads the session, which is still open
        cache.Invalidate();                       // the session is ended while it checks
        cache.Add("token", 1, false, Grant(), before);

        Assert.False(cache.TryGet("token", 1, false, out _));    // what it read is out of date, so it must not be believed for the next few seconds
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void The_list_is_bounded_expired_grants_go_first_and_then_all()
    {
        var clock = new ManualClock();
        var cache = new LaunchGrantCache(clock);
        for (var i = 0; i < LaunchGrantCache.MaxEntries; i++) cache.Add("t" + i, 1, false, Grant(), cache.Version);
        Assert.Equal(LaunchGrantCache.MaxEntries, cache.Count);

        clock.Advance(LaunchGrantCache.Lifetime);                                   // every one has expired: the next add clears them
        cache.Add("fresh", 1, false, Grant(), cache.Version);
        Assert.Equal(1, cache.Count);

        for (var i = 0; i < LaunchGrantCache.MaxEntries + 5; i++) cache.Add("u" + i, 1, false, Grant(), cache.Version);   // none expired: when full, start over
        Assert.InRange(cache.Count, 1, LaunchGrantCache.MaxEntries);
    }
}
