// SPDX-License-Identifier: BUSL-1.1
using System.Text.RegularExpressions;

namespace Helios.Tests.Unit;

/// <summary>
/// The sample helper <c>samples/helios-cache/helios-cache.js</c> is plain JavaScript that apps copy into their bundles; there is no JavaScript runtime in the test run, so these
/// check what must stay true of its text. How it behaves was checked in real Chrome, Edge and Firefox (see doc/large-apps.md).
/// </summary>
public sealed class HeliosCacheScriptTests
{
    private static string Source()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "samples", "helios-cache", "helios-cache.js"));
    }

    [Fact]
    public void The_helper_keeps_blocks_in_opfs_through_a_worker_made_from_its_own_text_and_falls_back_to_the_cache_api()
    {
        var js = Source();
        Assert.Contains("createSyncAccessHandle", js);                 // the fast way
        Assert.Contains("new Blob([`(${workerMain.toString()})()`]", js); // no second file to ship, and a blob worker is allowed by the apps' policy (worker-src 'self' blob:)
        Assert.Contains("getDirectoryHandle('helios-cache'", js);     // the one folder Helios's Clear button empties
        Assert.Contains("helios-cache-release", js);                  // lets the Clear button have the worker let go of its files first
        Assert.Contains("caches.open(this.name)", js);                 // the fallback is still there
        Assert.Contains("storage = 'auto'", js);
        Assert.Contains("globalThis.__heliosKeepOff", js);             // honours the admin's switch
        Assert.Contains("fromWorker", js);                             // only a failure of the OPFS side gives it up, never a network error
    }

    [Fact]
    public void A_block_is_marked_kept_only_after_its_bytes_are_flushed_so_a_crash_can_lose_a_block_but_never_keep_a_missing_one()
    {
        var js = Source();
        var flush = js[js.IndexOf("async function flush(name)", StringComparison.Ordinal)..];
        flush = flush[..flush.IndexOf("async function write(", StringComparison.Ordinal)];
        Assert.True(flush.IndexOf("h.handle.flush()", StringComparison.Ordinal) < flush.IndexOf("mapFile.write(", StringComparison.Ordinal), "data is flushed before the map is written");
        Assert.Contains("A block counts only if its bytes are really in the file", js);   // and the map is checked against the files when they are opened
    }

    [Fact]
    public void Blocks_are_packed_in_the_order_they_arrive_so_what_is_kept_is_only_what_was_fetched()
    {
        var js = Source();
        Assert.Contains("const slot = s.next++;", js);                                // the next free place, not the block's own place in the big file
        Assert.Contains("io(name, slot * s.blockSize, bytes, true)", js);            // written at its slot
        Assert.Contains("(s.slots[i] - 1) * s.blockSize + within", js);               // and read from its slot, block by block
        Assert.Contains("view.setUint32(0, s.slots[i], true)", js);                   // the table (four bytes a block) is written after the data is flushed
        Assert.Contains("|packed`", js);                                              // files of the earlier layout have another name, so they are removed as stale and never misread
        Assert.DoesNotContain("s.map[", js);                                          // no one-byte-per-block map at the block's own offset any more
        var write = js[js.IndexOf("async function write(", StringComparison.Ordinal)..];
        write = write[..write.IndexOf("async function read(", StringComparison.Ordinal)];
        Assert.DoesNotContain("index * s.blockSize, bytes, true", write, StringComparison.Ordinal);   // the old layout wrote at the block's own offset
    }

    [Fact]
    public void The_helper_writes_down_what_starting_reads_and_fetches_it_ahead_next_time_unless_keeping_is_off()
    {
        var js = Source();
        Assert.Contains("localStorage.getItem('helios-boot')", js);           // the list the last run left (the Launch page's Clear removes it)
        Assert.Contains("new URL('boot.json', document.baseURI)", js);        // and the one an app can ship in its build
        Assert.Contains("booted()", js);                                      // the app says it has reached its first screen
        Assert.Contains("bootLimit", js);                                     // never more than a set amount fetched ahead
        Assert.Contains("etag !== info.etag", js);                            // a list for an older build of the file is ignored
        Assert.Contains("this._starting = boot && !globalThis.__heliosKeepOff", js);   // nothing to warm when nothing is kept
        Assert.Contains("count >= old * 0.8", js);                            // a run cut short does not replace a fuller list
    }

    [Fact]
    public void The_helper_loads_no_code_and_talks_to_no_other_address()
    {
        var js = Source();
        Assert.DoesNotContain("importScripts", js);
        Assert.DoesNotContain("eval(", js);
        Assert.DoesNotContain("new Function", js);
        // The only address in it is the made-up host name that keys Cache API entries (".invalid" never resolves).
        foreach (Match m in Regex.Matches(js, @"https?://[A-Za-z0-9.\-]+")) Assert.EndsWith(".invalid", m.Value);
    }

    [Fact]
    public void The_helper_does_not_ask_for_a_boot_list_the_build_does_not_have()
    {
        var js = Source();
        Assert.Contains("globalThis.__heliosNoBoot", js);                              // Helios sets it on the entry page when the build ships no boot.json beside it
        Assert.Contains("here === new URL('boot.json', location.href).href", js);       // and only counts when a <base> tag has not moved where boot.json would be
    }

    [Fact]
    public void The_helper_tells_the_launch_page_how_starting_is_going_with_plain_numbers_only()
    {
        var js = Source();
        Assert.Contains("type: 'starting', done, total, bytes: doneBytes, totalBytes", js);   // how many blocks and bytes of the list are kept so far
        Assert.Contains("type: 'started'", js);                                                // and when fetching ahead is over, whatever happened
        Assert.Contains("window.parent.postMessage({ helios: 1, ...message }, '*')", js);      // numbers and a type, to the frame's parent, nothing the app reads or writes
        Assert.DoesNotContain("postMessage({ helios: 1, type: 'starting', path", js);          // never a file name
    }

    [Fact]
    public void The_helper_stops_keeping_when_the_browser_has_little_room_left_but_reads_still_work()
    {
        var js = Source();
        Assert.Contains("minRoom = 256 * 1024 * 1024", js);                            // the margin kept free, an option
        Assert.Contains("navigator.storage.estimate()", js);                           // the browser's own estimate of what is left for this address, asked at most every 5 seconds
        Assert.Contains("type: 'low-room'", js);                                       // the Launch page is told, once
        Assert.Contains("e.lowRoom = true", js);                                       // a read that cannot keep its blocks is not an error ...
        Assert.Contains("if (!e.lowRoom) {", js);                                       // ... it is answered by fetching them without keeping
        var warm = js[js.IndexOf("async _warm(", StringComparison.Ordinal)..];
        Assert.True(warm.IndexOf("await this._tight(", StringComparison.Ordinal) < warm.IndexOf("const client = this._opfs()", StringComparison.Ordinal), "no fetching ahead when there is no room");
        var block = js[js.IndexOf("async _block(", StringComparison.Ordinal)..];
        Assert.Contains("!(await this._tight(data.byteLength))", block[..block.IndexOf("async _plan(", StringComparison.Ordinal)]);   // the Cache API way does not store a block either
    }
}
