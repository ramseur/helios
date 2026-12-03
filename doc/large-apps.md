# Large apps and games: how to ship one, and what Helios does with it

A game of several gigabytes (some are tens of gigabytes) works differently from a small app: nobody wants to download all of it before the first frame, or again on the next visit.
This page says what Helios gives you, what it does not, and how to arrange a big game so it starts fast. Status words used here: **built** works today, **not built** is planned.

## 1. Packing it (built)

`Helios.Pack` lists every file in `wasm/` and `app/` in `build.json` with its size and hash. A file larger than 64 MB is listed **in chunks** instead (16 MB each, one hash per
chunk), so one hash never has to cover several gigabytes and a damaged chunk is named. `--chunk-over-mb` and `--chunk-size-mb` change those sizes.

| Limit | Value |
|---|---|
| `build.json` | up to 8 MB (it is written compact; thousands of files and thousands of chunk hashes fit) |
| Files listed | up to 20,000 |
| Files not in chunks (all of them together) | up to 2 GB |
| Chunk size | 4 KB to 256 MB |

A 2.5 GB file packs and validates in about 16 seconds on a typical PC. The folder is never changed: the files are served as they are.

## 2. Adding it (built)

Adding or approving an app reads every file once to check it. The Add page does that in the background and shows how far it has got (for example "12 GB of 21 GB"), with a
Stop button. When it finishes, approving the build reuses that check as long as nothing in the folder changed, so it does not wait a second time. Opening the app later reads nothing
again while the folder is unchanged; if a file changed, the check runs in full again and the app is refused until an admin approves the new build.

## 3. Serving it (built)

Helios serves every file with HTTP **range requests**, a strong `ETag`, and `Cache-Control: private, no-cache`. A request for part of a file costs the same as for a small file:
on a test PC one large range ran at about 205 MB/s, the same as a bare web server with no Helios code.

Two things to know:

- **The browser's own HTTP cache will not help.** Every launch has a new address (`/t/<token>/...`) so that the address cannot be shared or reused, and the browser keys its cache on
  the address. An app that wants its big files kept between visits has to keep them itself (section 5).
- **Plain HTTP gives a browser about six connections per address.** Many small requests in parallel are slower than a few large ones. Ask for blocks of a few megabytes, not
  thousands of tiny reads.

## 4. Seeing storage use (built)

The Launch page's **Status** tab shows, for the app you are running:

- **Browser storage used by this app** and how much the browser allows. The app runs on its own address (one port per app), so this is that app's storage alone. Helios measures it
  with the same small script it already adds to the entry page to count frames; the app does not need to do anything.
- **Browser will keep it.** A browser may clear a site's storage when the disk is short, unless the site has been made persistent. If it says No, the **Ask the browser to keep
  it** button asks. Browsers decide for themselves: Chrome often says no until the app has been used for a while, Firefox asks the person, and Safari clears storage the person
  has not visited for about a week. A refusal is shown as such.

The Launch page used to show a memory figure for the whole app (the browser's own estimate, Chrome and Edge only; see [bundles.md](bundles.md) section 5). **It is not shown now**: on Warzone 2100 it read 259 MB, then 2.4 GB, while Chrome's total rose only 0.3 GB, so it is not reported until it is understood (section 9, A11). An app's own heap number, which it can send itself, is still shown in Details > App.

The bar under the app shows the total (for example "3.2 GB stored") next to the frames. The same rows, with Clear, Erase everything and Ask the browser to keep it, are also in the app's **Settings** in the Library, read from the app's own address by a small page with none of the app's code, so a player can see and clear them **without starting the app** (2026-11-28; how it is kept safe is in `security-review.md`).

Storage lives in the browser profile on that computer, not on the Helios host.

## 5. Keeping big files in the browser: `samples/helios-cache/helios-cache.js` (built, copy it into your bundle)

A small module that stores fixed-size blocks of a file in the Cache API, keyed by the file's path and `ETag` rather than the launch address:

```js
import { HeliosCache } from './helios-cache.js';
const cache = new HeliosCache();                                         // 4 MB blocks, 6 at a time
const bytes = await cache.read('data/world.pak', 5_000_000_000, 65536);  // exactly those bytes
cache.prefetch('data/world.pak', 5_000_000_000, 64 * 1024 * 1024);       // warm what comes next
```

- Blocks are found again on the next launch, and dropped on their own when the file's `ETag` changes (a newly approved build).
- `read` fetches only the blocks the range touches, several at once, and never fetches the same block twice at the same moment.
- If the browser's storage is full the data is still returned, just not kept.
- **Blocks are kept in the Origin Private File System by default (2026-11-27).** `new HeliosCache()` now keeps blocks with OPFS, read and written in a small worker (made from the helper's own text, so there is no second file) with synchronous access handles: a file's blocks sit in files of up to 256 MB (`<name>.0`, `.1`, ...) **packed one after another in the order they arrive** (since 2026-11-28; before that each block sat at its own place in the big file), and a `<name>.map` file is the table, four bytes a block: 0 when the block is not kept, else its slot plus one; a block is entered only after its bytes are flushed, so a crash can lose a block (fetched again) but never keep a missing one, and the table is checked against the files when they are opened. So the files grow only by what is fetched. `read` takes exactly the bytes asked for straight from disk instead of assembling whole blocks. Files of an older build of the same file are removed when the new ones are opened, and blocks an earlier version kept with the Cache API for it are dropped. Where the browser cannot (no worker or OPFS, another tab holds the files, the disk is full) the Cache API is used as before; `{ storage: 'cache' }` forces it, `{ storage: 'opfs' }` forbids the fallback. Only one tab can have an app's files open at a time; a second tab uses the Cache API.
- Blocks are asked for compressed (`?helios-block=`), the helper records and replays what starting reads (`booted()`, `boot.json`), and an admin's switch turns keeping off: all described in sections 5a and 7a.
- It trusts what Helios served: Helios has already checked the file against the approved build, but the helper does not re-hash blocks.

## 5a. What Helios does to make big apps faster: the rules (built 2026-11-27)

Nothing here needs a change in the app, except the helper in section 5. Where each number comes from is in sections 6 and 7; the plan is "Big apps: faster starts and fewer bytes" in [plan.md](plan.md).

**Compressed copies of whole files** (plan step 2; code `AppCompression`)
- Built in the host, not at pack time, so it covers every app already in a library with no change to the build format or its fingerprint.
- Kinds: `.wasm`, `.js`, `.mjs`, `.html`, `.htm`, `.css`, `.json`, `.svg`, `.txt`, `.xml`, `.map`, `.wat`, `.glsl`, `.wgsl`, `.frag`, `.vert`. Files under 1 KB, other kinds (a `.data` file among them), and files that shrink by less than 8% are sent as they are (a note stops retries).
- The first request is answered as the file is and queues a background job: compress (Brotli quality 9, or gzip), **decode the copy again and require it to hash to exactly the bytes read** (a changed or half-written file is dropped), and only then keep it in `data/compressed/`, outside the app's folder.
- Later requests get it with `Content-Encoding`, its own `ETag` and `Vary: Accept-Encoding` (set on every answer for such a file). Only a browser that says it reads `br` or `gzip` gets a copy (Chrome offers `br` over HTTPS and on `localhost`, gzip over plain `http://`).
- A request with a `Range` header is always answered from the file itself (ranges and encodings do not mix). The entry page (to which Helios adds its frame scripts) is never compressed. Isolation and policy headers are unchanged.

**Keeping the `.wasm` in the browser** (plan step 2b; `FrameProbe.KeepScript`)
- A small second script after the frame script on the entry page of an app **with its own approved build** (a provider app has no fingerprint to key a copy on, so nothing is kept) wraps `fetch` for a same-origin, whole, signal-free GET of a `.wasm`: if Cache Storage holds this build's copy it answers from it, otherwise the request goes out as usual and a whole 200 answer of 512 KB or more is stored in the background.
- The store is named `helios-wasm-<app id>-<build fingerprint>`; older builds of the app are removed; the entry is the file's path inside the app, never the per-launch address. Any doubt (no secure context, a failed read, a full store) sends the request out as usual.
- **Limits:** an engine that loads its module in a worker or by XHR is not covered; the copy is written in the background, so closing the app within moments of the first launch can lose it; the browser may remove it under disk pressure (the Keep button helps).

**Compressed blocks of big data** (plan step 3; `?helios-block=`)
- A block is asked for as a whole answer of its own: `file?helios-block=N&helios-size=S[&helios-etag=...]`. Helios reads it, compresses it (Brotli quality 5 or gzip), **decodes it again and requires the exact bytes** before keeping it in `data/compressed/`, and sends it with `Content-Encoding`. The browser unpacks it, so no worker and no `DecompressionStream` are needed.
- A block that shrinks by less than 8%, a browser that reads neither coding, or a file changed while it was read is answered with the plain bytes. At most two blocks are compressed at a time.
- Only files the build lists are reachable; a size outside 64 KB to 32 MB, no number, a `Range` header or a method other than GET is refused; a stale `helios-etag` is a 412. `helios-cache.js` uses it by default and falls back to range requests on a host that refuses.

**Keeping it in check** (who pays for the disk)
- **On the host (the admin's disk):** `data/compressed/` is measured at start and after every copy; over its limit (4 GB, `Helios:CompressedCacheMegabytes`) the oldest copies go until it is under nine tenths of it. Each app has its own folder marked with its build, so a changed build clears its old copies and removing an app removes its copies. **Admin overview > Saved downloads** shows the size and has **Clear the compressed copies**.
- **In the player's browser (the player's disk):** the Launch page's Status tab shows **Downloads kept for faster starts** with a **Clear** button. Clear asks the app's own page (it is another origin) to empty every Cache Storage store named `helios-*` entry by entry (deleting by name alone leaves the space counted while the page is open), the helper's OPFS folder and the saved start-up list. **It never touches an app's own stores, so saved games stay.** For a player who wants all of it gone, the row above it, **Browser storage used by this app**, has **Erase everything**: after two confirmations in the row it removes every IndexedDB database, Cache Storage store, service worker registration, Origin Private File System entry, localStorage and sessionStorage of the app's address, **saved games and settings included**, and restarts the app fresh. It is not offered on the portal's own address, and it says so when apps share one address (an admin has turned the app ports off). The data lives in the browser's own site data for the app's address (in Chrome under Settings > Privacy and security > Site settings > View permissions and data stored across sites), not in a folder a person can open.
- **Admin switch:** `downloads.json` `keepInBrowsers` (on by default; a checkbox under Saved downloads). Off, the page gets a flag instead of the keep script and the helper stores and fetches ahead nothing.
- **Warning and sizes:** from 1 GB (`Helios:KeepWarningMegabytes`) the **Library** says "This app can keep up to about N on this device" before Open; the estimate is the largest listed `.wasm` plus every chunked big file when the bundle carries `helios-cache.js` (`KeptEstimate`). **Admin > Manage Library** has a **Size** column: the app on disk, the most it can keep on each device, and the compressed copies kept for it here.
- **Added 2026-11-28:** the Launch bar says how far fetching ahead has got ("Starting... getting ready 25% (100 MB of 400 MB)"), and the Status tab says when the browser has under 1 GB left for the app ("Room left on this device"); the helper itself stops keeping and fetching ahead when less than `minRoom` (256 MB) plus what it would keep is left, and still reads right. Only the browser knows its quota, so this is its own estimate, which shrinks as the disk fills; a really full disk has not been tried.

## 6. Measured: Helios Big (2026-11-25)

`samples/helios-big` is our own example: one small C program built as wasm32 and as wasm64 (Memory64), and a 3 GB generated data file in 16 MB chunks where every byte can be
checked. A page in the app times both builds and reads the file through `helios-cache.js`. Build it with `scripts/make-sample-big.ps1` (needs an installed Emscripten; the data
is generated, so it goes under `artifacts/`). **Run once, in headless Chrome with its own profile, on an 8-thread PC with 15.8 GB of RAM (about 3 GB free), opening the app twice:
first launch (nothing kept yet) and second launch (what the first kept).** One machine, one browser, one session: treat the figures as an order of magnitude, not a benchmark.

| What | First launch | Second launch |
|---|---|---|
| wasm64 / wasm32 load (script, compile, start) | 57 ms / 34 ms | 31 ms / 34 ms |
| 400-million-step integer loop, wasm64 / wasm32 | 523 / 457 ms | 455 / 449 ms |
| 256 MB scattered memory walk, wasm64 / wasm32 | 9.6 / 9.6 s | 9.7 / 9.2 s |
| Checking 256 MB of data, wasm64 / wasm32 | 431 / 370 ms | 416 / 388 ms |
| Memory asked / got, wasm64 | 4608 / 4608 MB (heap 4.7 GB) in 0.5 s | same |
| Memory asked / got, wasm32 | 4096 / 4032 MB | same |
| Sequential read, 512 MB in 32 MB reads | **61 MB/s** (from Helios) | **580 MB/s** (kept from the first launch) |
| Random 64 KB reads, 100 of them, median / 95th | **110 / 155 ms** | **7.9 / 17 ms** |
| Frames during the sequential read | 53 fps, worst frame 385 ms | 33 fps, worst frame 383 ms |
| Wrong bytes found in everything read | 0 | 0 |

What it shows:

- **wasm64 gave a 4.6 GB heap that wasm32 cannot have** (wasm32 stopped at 4,032 MB), and the same code ran at about the same speed: within 1 to 7% in the second launch's three tests (wasm32 was faster by that much; first
  launch 0.86x to 1.00x), which is about what two runs of the same build differ by. On this PC and this code wasm64 costs little; it is not a speed-up, which agrees with the plan.
- **What the browser keeps works across launches.** Every launch gets a new address, yet the second launch found the first launch's blocks (856 MB of browser storage) and read them about ten times
  faster, and a small random read went from 110 ms to 8 ms. A cold read's cost is mostly the 4 MB block each small read pulls in (a 64 KB read downloads 4 MB, 64 times what it asked for), so
  the block size is a real trade-off for an app with scattered reads.
- **The cold read (61 MB/s) is the browser's own download speed here, not the helper.** A follow-up test read one primed 512 MB region from a bare range server with no Helios code, six 4 MB
  requests at a time: with no cache at all the page got 33 to 75 MB/s over several runs; through the helper 46 to 62 MB/s (4 MB blocks) and 53 to 60 MB/s (16 MB blocks). The spread between runs is larger than
  the gap between variants, so no variant is clearly faster. Storing a block costs little on the way in; **what it buys is the second read: 270 to 350 MB/s from the kept copy**, against 33 to 75 MB/s
  downloading again. The 205 MB/s measured earlier came from a non-browser client; a headless Chrome page reading through `fetch` and `arrayBuffer` does not get that on this PC. Not tested: a visible browser,
  other machines, or a streaming read instead of `arrayBuffer`.
- **Checking the data on the page's own thread costs frames** (33 to 53 fps with 380 ms worst frames while 4 MB pieces were copied in and checked), and the 10-second compute tests stop the page completely
  (the frame counter shows one 10-second frame). That is the example doing its work on the main thread; a real game would use a worker.
- **The scattered memory walk took 9 to 10 seconds in both builds** (about 150 ns a step), so it measures this PC's memory latency, not wasm64.
- **Not measured:** a real 16 GB heap (this PC does not have the memory), Safari and phones (Edge and Firefox are covered below), a PC other than this one, a visible (not headless) browser window, and the Keep-storage button
  (the Status tab showed "Browser will keep it: No" with its button; it was not pressed).

### Other browsers (2026-11-25)

The same checks in headless Chrome 158, Edge 158 and Firefox 161 on that PC (a small page on a plain local server, each browser with its own empty profile): **all three have Memory64**, started the wasm64 build,
got a 4,608 MB request in full (heap 4,640 MB) where the wasm32 build stopped at 4,032 MB, read 64 MB of the data file in chunks through `helios-cache.js` with 0 wrong bytes, and reported storage through the Cache API.
The 400-million-step loop took 0.6 to 0.7 s in wasm64 in all three. Through Helios, Edge ran the full Helios Big page twice: the same 4,608 MB heap, 0 wrong bytes, and the Status tab showed Memory64, threads, SIMD, WebGL 2 and
WebGPU as available, "Browser will keep it: No" with its button, and 856 MB of storage used; cold read 45 MB/s, kept read 225 to 274 MB/s. Edge is Chromium, so this mostly confirms Chrome's results. Firefox was
tested on the plain page only, not through Helios (signing in to Helios in Firefox was not driven). **Not tested:** Safari (not available on this PC; its Memory64 support was not checked here, so plan for a wasm32 fallback or a clear message), any other PC, a visible window, phones, and a real 16 GB heap. Timings from the Edge runs were noisy (the PC was busy); read them as "works", not as a comparison between browsers.

### Threads (2026-11-25)

`samples/helios-threads` is a second example: one C program with threads (pthreads), built as wasm64 and wasm32 (`scripts/make-sample-threads.ps1`; the build needs `-pthread` and a pool of workers
that exists before the first thread is asked for). Run through Helios in headless Chrome 158, three times, on the same busy 8-thread PC. **Threads work under Helios with nothing extra from the app**: the app
address and launch frame are already cross-origin isolated (the page saw `crossOriginIsolated` true and `SharedArrayBuffer`), and the content policy already allows the app's own workers.

- **Correct:** four threads adding to one shared counter lost no updates (12,000,000 of 12,000,000 in every run, both builds). A 64 MB buffer written by four threads was read back correctly by the page
  (4,096 random bytes) and checked by one thread and by four threads with 0 wrong bytes, in wasm64 and wasm32.
- **Parallel:** with every thread doing the same 200 million integer steps, the time for 1, 2, 4 and 8 threads grew only a little (for example 452, 551, 704 and 571 ms in wasm64 in the last run), which is
  about 1.6x to 3.5x the single-thread work in the same time at 2 threads, 2.6x to 5.1x at 4 and 4x to 7x at 8 across the three runs. The run-to-run spread is large (the PC was busy and a cold first job is slow),
  so read it as "threads give a real, several-fold speed-up on this PC", not as a figure. wasm64 and wasm32 scaled alike.
- **Big shared memory:** four threads allocating at the same time got the whole 4,608 MB in wasm64 (heap 4,768 MB, about 1 to 1.5 s); the same program in wasm32 got 3,968 MB of 4,096 and stopped there.
  The 16 GB maximum was accepted for a shared Memory64; a real 16 GB heap was not tried (this PC has too little memory).
- **The page stays free:** 55 to 60 fps with worst frames of 17 to 66 ms while threads ran integer work and allocated 4.6 GB, against the 380 ms to 10 s frames when the same work ran on the page's own thread.
- **Not tested:** threads in Edge, Firefox or Safari, other PCs, a visible window, thread counts above 8, and threads that wait for each other with locks (the example only uses atomics and joins by polling).
  The `emcc` recipe in `helios-build.json` has no option for `-pthread` yet, so threaded apps are built by hand, as the example does. (It does have `"memory64": true`, checked end to end through Helios's own Build from source with Emscripten 7.0.1: the bundle is listed as wasm64, the module has 64-bit memory, and the built app printed 64-bit pointers and an 8,192 MB heap limit in Chrome, Edge and Firefox.)

### Compiling a big module, the browser's cache and HTTP/2 (2026-11-26)

Plan step 1 for big apps ([plan.md](plan.md), "Big apps: faster starts and fewer bytes"). **Method:** synthetic modules of 15, 60 and 150 MB made by a script (thousands of small functions of constant arithmetic, so compile time scales with size like real code; a stand-in, not a game), served by a test server with the headers Helios sends on an app address (`Cache-Control: private, no-cache`, a strong `ETag`, COOP, COEP, CORP), at a **stable address** and at a **per-launch `/t/<token>/` address** like Helios's. Headless Chrome 158 with its own profile, kept between launches and deleted before each run, so launch 1 is cold and launches 2 and 3 are "the next time the person opens the app". The page times `WebAssembly.compileStreaming(fetch(url))` (download and compile overlap; on this machine the download is loopback), then keeps the hot functions busy for 8 seconds and sits idle for 5 so the browser can save its work. This PC was busy (other programs, 3.9 GB of 15.8 GB free, antivirus), and the same setup differed by 2x between runs, with one 7.6 s outlier, so **read these as an order of magnitude.**

| Module | Address | Compile, launch 1 / 2 / 3 (ms) | Downloaded |
|---|---|---|---|
| 15 MB | stable | 1,045 / 732 / 334 | once in full, then 304 (kept by Chrome) |
| 15 MB | per launch | 683 / 510 / 443 | in full every launch |
| 60 MB | stable | 1,315 / 1,608 / 2,375 | **in full every launch** |
| 60 MB | per launch | 2,744 / 7,596 / 2,308 | in full every launch |
| 60 MB, every function hot, 5 launches | stable | 960 / 1,315 / 1,306 / 1,371 / 1,446 | in full every launch |
| 60 MB, every function hot, 5 launches | per launch | 1,251 / 1,256 / 1,444 / 1,559 / 1,448 | in full every launch |
| 150 MB | stable | 1,714 / 1,868 / 2,482 | **in full every launch (158 MB)** |
| 150 MB | per launch | 2,283 / 1,975 / 2,465 | in full every launch |

What it shows:

- **Compiling is about 1 to 3 seconds for modules up to 150 MB** on this PC, not ten. A game engine's `.wasm` is unlikely to cost more than a few seconds to compile.
- **Chrome kept the 15 MB module in its cache but not the 60 MB or 150 MB ones:** at a stable address the 15 MB file was downloaded once and then revalidated with `304`, while the larger files were downloaded in full on every launch. Chrome's disk-cache entry limit is somewhere between 15 and 60 MB here (it depends on the disk cache size). V8 keeps its compiled code with the cached file, so **above that size there is no compiled-code cache either, whatever the address.**
- **Whether the compiled-code cache helps at 15 MB is not shown:** a stable address went 1,045 / 732 / 334 ms and a per-launch one 683 / 510 / 443 ms, which is within the noise. So a stable address would help only modules small enough to compile in under a second anyway.
- **The real cost of a big module is the download, every launch:** 158 MB each time for the 150 MB module, whatever the address. That makes compressed delivery (steps 2 and 3 of the plan) and keeping the module in the browser worth more than the compile cache.
- **HTTP/2 is on.** The HTTPS port and the HTTPS app ports negotiate `h2` with a browser that asks for it and answer a request over HTTP/2 (`LivePortsTests`, on real Kestrel). Plain `http://` stays HTTP/1.1 (about six connections per address), which is another reason big downloads belong on HTTPS. HTTP/3 is not offered and is not planned.
- **A copy kept by the page (plan step 2b), measured the same day.** The page stored the module the first time (fetched from a stable address and written to Cache Storage, or to OPFS with a streamed write), and on later launches compiled it from the store with `WebAssembly.compileStreaming` (a `Response` over the stored bytes, `Content-Type: application/wasm`). Same headless Chrome, a fresh profile per run, three launches, loopback download, so the saving in a real network is the download time on top of these:

| Module | Per-launch address (what Helios does today) | Kept in Cache Storage: launch 1 / 2 / 3 (ms) | Kept in OPFS: launch 1 / 2 / 3 (ms) |
|---|---|---|---|
| 15 MB | 485 / 381 / 336 | 380 / 56 / 69 | 1,004 / 108 / 96 |
| 60 MB | 2,043 / 5,386 / 2,458 | 2,446 / 254 / 189 | 5,348 / 383 / 405 |
| 150 MB | 2,359 / 2,558 / 2,491 | 4,669 / 613 / 541 | 11,522 / 559 / 606 |

  - **From the second launch nothing is downloaded** (the request log shows the module fetched once per store and never again), and the module is ready in about 0.1 to 0.6 seconds, against 2 to 2.5 seconds for a big module fetched and compiled on every launch. On a real network the difference is the whole download.
  - **Cache Storage and OPFS are close on later launches.** Cache Storage was faster to fill (3.4 s against 10.9 s for 150 MB; OPFS's streamed write was slow here) and simpler (no worker, `match` gives a `Response`). The first launch costs extra, once: fetch, store, then read back.
  - **The earlier failure was the Windows 260-character path limit**, not the API: the test profile sat in a very deep folder and Chrome could not create its Cache Storage files there ("Unexpected internal error"). In a short folder it works. A real person's profile is not that deep, but it is a reason the fallback to the network must stay.
  - **Quota is not a problem for one app:** the browser offered about 10 GB here; a 150 MB module used 151 MB. Chrome may still evict a store under disk pressure, which is why a missing copy falls back to the network.
  - Not measured: Firefox, Safari and phones for these stores, a real engine-built module, and eviction.

### Keeping the module in the browser (2026-11-27)

Plan step 2b. An app with its own approved build has its `.wasm` download kept in Cache Storage after the first load and answered from there on later launches, whatever the per-launch address. Checked in headless Chrome, app framed from another origin, new token per launch, Brotli served: 15 MB 1.9 s then 0.1 s; 60 MB 5.0 s then 0.3 s; 150 MB 8.4 s then 0.9 s (loopback; on a network the saving is the whole download). Without the script the same 60 MB and 150 MB modules took about 2 s and 4.5 s on every launch. Limits: section 5a.

### Benchmark: Cache API against OPFS (2026-11-27)

Plan step 4. 256 MB in 4 MB blocks (64 blocks), headless Chrome 158, Edge 158 and Firefox 161 on this PC (busy; each with its own empty profile on a local server, the second run after the browser was started again, the operating system's file cache warm, so read these as relative). **Cache API** is what `helios-cache.js` used; **OPFS main** is the async OPFS API with one file per block; **OPFS worker** is a worker with synchronous access handles on four 64 MB files. Every read was checked against the expected bytes.

| Browser | Backend | Fill 256 MB (ms) | Read all blocks in order (MB/s) | 256 random reads of 64 KB (per second) |
|---|---|---|---|---|
| Chrome | Cache API | 2,368 | 253 | 78 |
| Chrome | OPFS main | 3,508 | 260 | 259 |
| Chrome | **OPFS worker** | 693 | **1,113** | **3,160** |
| Edge | Cache API | 2,985 | 268 | 77 |
| Edge | OPFS main | 2,878 | 246 | 253 |
| Edge | **OPFS worker** | 3,607 | **1,089** | **4,830** |
| Firefox | Cache API | 4,603 | 161 | 44 |
| Firefox | OPFS main | 3,503 | 186 | 238 |
| Firefox | **OPFS worker** | 1,728 | **931** | **4,129** |

- **The worker with synchronous handles is about 4 times faster on whole blocks and 40 to 90 times faster on small reads** in all three browsers (the Cache API must load a whole block to hand back 64 KB; the main-thread OPFS API is no faster than the Cache API for whole blocks). That is the backend `helios-cache.js` now uses.
- **Filling** was not consistently faster (Edge's first fill was slower than its Cache API fill); the gain is on reading, which is what a running game does.
- **Not measured:** a 3 GB file (the benchmark used 256 MB), a cold operating-system cache, Safari, phones, and a slow disk. The page and runner were throwaway scripts, not kept in the repository.

**Checked end to end in the same three browsers** (`helios-cache.js` against a server that speaks Helios's protocol: ranges, ETags, `?helios-block=`): the bytes of a 2 MB read, 200 small reads in odd places, the last 10 bytes, a zero-length read and a second `HeliosCache` on the same page were all right; a relaunch downloaded no blocks; a new ETag removed the old files and made new ones; `storage: 'cache'` used the Cache API; a host that refuses blocks fell back to ranges; the admin switch off stored nothing; and the Launch page's Clear (asked from a frame on another origin, while the worker had files open) took the kept size from 6.3 MB to 0 and the app then read correctly again. Firefox failed to start once in the first Clear run and passed on the second try (a harness start-up issue, not seen again).

### Warzone 2100 through a live host, second launch (2026-11-28)

A throwaway Helios (own data folder, port 5391, app ports 5395 to 5399, request logging on), Warzone added from its packed folder and opened twice in Chrome (Windows 11, `localhost`). First launch: **Play Now** started the game (main menu, 60 fps). Second launch (after End and Open, same browser profile), from the host's request log:

| File | Answered | Bytes |
|---|---|---|
| `warzone2100.wasm` | **not requested** (kept in Cache Storage by the keep script, step 2b) | 0 (13.6 MB the first time) |
| `warzone2100.js` | 200 once, then 304 | 122,523 (the Brotli copy; plain is 725,145) |
| `pkg/music/warzone2100-music.js` | 200 | 3,822 (Brotli copy) |
| `index.html` | 200 | 96,576 (plain plus Helios's two small scripts; the entry page is never compressed) |
| `warzone2100.data` | 200, again | **64,424,618 (plain)** |
| `pkg/music/warzone2100-music.data` | 200, again | 8,314,177 (plain) |

So steps 2 and 2b worked on a real engine build: the module was not downloaded again, and scripts came as the checked Brotli copies (the host's `data/compressed/` held the `.wasm` copy at 3.84 MB, the loader at 122.5 KB and the music loader at 3.8 KB). The game data came again in full both times; that is what plan step 8 would shrink. A window narrower than 640 x 480 makes Warzone show its own "Too small" page; Wide mode fixes it.

### Warzone 2100 on real data: how well it compresses (2026-11-27)

The project's own web build (`play.wz2100.net/latest/`, web-2026-11-24; Emscripten, wasm32, threads), packed unchanged with `Helios.Pack`. Brotli with the settings the host uses (quality 9 for whole files, 4 MB blocks at quality 5, a block counts only if it shrinks by 8% or more), one thread on this PC. This is the compression only; the game was not started for these numbers.

| File | Size | Compressed | Of original | Time |
|---|---|---|---|---|
| `warzone2100.wasm` | 13,567,057 | 3,837,206 | 28.3% | 13.4 s |
| `warzone2100.js` | 725,145 | 122,523 | 16.9% | 0.2 s |
| `index.html` | 90,930 | 22,199 | 24.4% | 0.04 s |
| `warzone2100.data` (whole, q9) | 64,424,618 | 38,065,568 | 59.1% | 30.1 s |
| `warzone2100.data` (16 blocks of 4 MB, q5) | 64,424,618 | 38,873,578 sent | 60.3% | 10.4 s in all, slowest block 1.2 s |
| `warzone2100-music.data` | 8,314,177 | 8,314,205 | 100% (not worth it: sent plain) | 3.1 s |
| `warzone2100-terrain-classic.data` | 819,194 | 775,344 | 94.6% | 0.2 s |

- **The module and scripts shrink a lot** (`.wasm` to 28%), so on the internet the first launch moves about 4 MB instead of 13.6 MB for the module. That is the step 2 gain, measured on a real engine build.
- **The game data shrinks to about 60%, unevenly:** blocks 10 to 15 (probably the textures and maps that compress well) fall to 20 to 46%, blocks 0 to 3 and 6 to 68 to 83%, and five blocks (4, 5, 7, 8, 9: probably already-compressed images or audio) shrink by under 8% and are correctly sent as they are. The music file does not compress at all.
- **Time:** the first request for a block pays about 0.3 to 1.2 s (compression runs once, in the background, and the result is kept), and two blocks are made at a time, so a first player can wait about one second per block that is not yet made; every later player gets it ready. A whole-file copy of the 64 MB data takes 30 s of one core once.
- **Findings for the plan:**
  1. Warzone loads `warzone2100.data` with one `fetch` of the whole file (not by range). Its Emscripten loader has code to keep the file in the browser's IndexedDB, **but the live second launch (below) downloaded all 64.4 MB again**, so in this setup the data is fetched on every launch. Helios's whole-file compression does not cover `.data` (the list of kinds is in `AppCompression.Extensions`), so every launch moves the 64 MB plain. Adding `.data` to that list would take it to about 38 MB (59%) at the cost of 30 s of background work once; the music file would be tried and found not worth it (a note stops retries). Not done: it is the owner's call, since a `.data` file can be anything.
  2. The keep script (2b) keeps only `.wasm`, so the 64 MB `.data` and the 8 MB music file are fetched at every launch. Whether to keep a whole-file `.data` too (a size limit, the same Clear and switch) is open; step 8 would at least make the download smaller.
  3. `helios-cache.js` (steps 3, 4 and 6) is for apps that read big files by range or block; Warzone does not, so they were measured here only as compression, not in the game.

## 7. Arranging a big game to start fast

What the unofficial browser ports of very large games (GTA V among them: 20 GB, 5,800 files) found, as engineering lessons only; those projects are not candidates for Helios, since
their source is leaked or reverse engineered and their licensing is doubtful:

1. **Split the data into a boot set and the rest.** Fetch the few hundred megabytes needed to reach the first screen whole, in a handful of large downloads, before starting;
   stream the rest on demand.
2. **Many requests in flight beat one fast stream.** One connection gave a fraction of what dozens in flight did. Over Helios, keep blocks of a few megabytes and about six at once.
3. **Record what the game actually reads at start-up** and replay those reads as the prefetch list for the next run. One port cut its time to a playable world roughly in half this way (not measured here; `helios-cache.js` does this now, see section 7a).
4. **Hints from the engine help most.** If the game knows what it will read next (the next level, the next map tile), tell the cache with `prefetch` before the read.
5. **Keep it in the browser's private file storage** (the helper uses OPFS, with the Cache API as its fallback) and ask for persistence, since losing 20 GB to an eviction is a very bad day.
6. **Compress at pack time, not at serve time.** Server-side compression does not combine with range requests; compress each chunk or block as the content is made if at all. (Helios found a third way: it compresses each block as its own whole answer, section 5 and plan step 3, so an app does not need to.)

## 7a. Notes for app authors (2026-11-27)

What to do, and not do, so that a big app starts fast and costs players little. All of it is advice; nothing here is checked by `Helios.Pack`.

1. **Prefer wasm32 when the app fits in 4 GB.** wasm64 pays for a bounds check on every memory access: one Mozilla microbenchmark measured about 17%, our own Helios Big run 1 to 7%. Use wasm64 (Memory64) only when the heap really must pass 4 GB.
2. **Keep the first download small and stream the rest.** The module, its glue script and what is needed to reach the first screen should be the whole of what the player waits for. Everything else (levels, textures, audio, movies) belongs in big files read by range or by block while the app runs, not in a preloaded `.data` file.
3. **Do not use LZ4 for Emscripten's `.data` file** (`-sLZ4` / `--lz4`): the file system it builds is read-only, and the whole file is still downloaded first. Ship the data plain; Helios compresses on the way out.
4. **Ship plain files, not pre-compressed ones.** Do not put `.br` or `.gz` copies in the bundle, and do not ask for `Content-Encoding` yourself: Helios makes a checked Brotli (or gzip) copy of the module, scripts, pages and style sheets in the background and serves it to a browser that can read it, and compresses big data one block at a time. A file you compressed yourself would be sent as a file of that name and would not unpack in the browser.
4a. **Put your page's styles, scripts and fonts in the bundle; do not load them from a CDN.** An app on Helios runs under `default-src 'self'` and lists no outside hosts by default, so a `<link>` or `<script>` for `cdnjs.cloudflare.com`, Google Fonts and the like is refused and the page shows bare (Warzone 2100's start page is the example: its Bootstrap comes from a CDN, so it shows as plain text and buttons). Copy the files into the app folder and use relative addresses. It also makes the app work offline and removes a request that a slow or blocked network can stall.
5. **Do not rely on the browser's own cache for a big file.** Every launch has a new address (`/t/<token>/...`), and Chrome keeps no file above some tens of MB in its cache. What Helios keeps for you is below.
6. **A big `.wasm` is kept for you.** On an app with its own approved build the entry page carries a small script that keeps a `.wasm` of 512 KB or more in the browser's Cache Storage, so the second launch downloads nothing (60 MB: about 5 s then 0.3 s). It covers a module loaded with `fetch` from the page; an engine that loads its module in a worker or by XHR just downloads it each time. It needs no change in the app.
7. **For big data, use the helper.** Copy `samples/helios-cache/helios-cache.js` into the bundle, so it is part of the build (Helios then also counts it when it warns about what an app keeps).

   ```js
   import { HeliosCache } from './helios-cache.js';
   const cache = new HeliosCache();                           // make it early: it starts fetching the last start-up's blocks at once
   const bytes = await cache.read('data/world.pak', offset, length);   // exact bytes, from disk when kept
   cache.prefetch('data/world.pak', nextOffset, 64 * 1024 * 1024);     // a hint: warm what will be needed soon
   // ... when the app shows its first screen:
   cache.booted();
   ```

   - Blocks are 4 MB with six requests in flight by default; compressed delivery and the range fallback are automatic.
   - `booted()` ends the recording of what starting read and saves it; the next launch fetches those blocks ahead, in parallel. To help a **new** player's first start too, run the app once, run `JSON.stringify(cache.exportBoot())` in the console and save the text as `boot.json` next to the page (an old or wrong list is ignored).
   - Options: `blockSize`, `parallel`, `compress`, `storage` (`'auto'`, `'opfs'` or `'cache'`), `boot`, `bootLimit` (1 GB), `bootSeconds` (90), `minRoom` (256 MB: stop keeping and fetching ahead when the browser says less than this, plus what the blocks would take, is left). Each is described at the top of the file.
   - Use `forget(path)` when the app knows a file is stale, and `size()` to show how much is kept.
8. **Know what you cost the player.** Everything kept lives on the player's own disk. The Launch page shows what an app has kept and has a **Clear** button; the **Library** warns before an app that can keep 1 GB or more; **Manage Library** shows the size per app; an admin can switch keeping off for the whole host, and then the helper stores and fetches ahead nothing. Write the app so it works when nothing is kept (it is only slower), and ask for persistent storage if losing the download would hurt.
9. **Limits to design around.** One tab per app at a time has the OPFS files (a second tab falls back to the Cache API). An app that never calls `booted()` records for 90 seconds or 1 GB, whichever comes first. Safari, phones and a 3 GB file have not been tried.

## 8. Not built

The steps for big apps are in [plan.md](plan.md), "Big apps: faster starts and fewer bytes"; all but the real-game checks are built, and what is still to be tested is in section 9 below. The items below are what is not built today.

- Fetching many small files in one request.
- Checking each block against its chunk hash in the browser (the manifest has the hashes; the app cannot read it yet).
- The 16 GB case: Helios Big asks for 4.5 GB because the PC it ran on has 15.8 GB of RAM, so a heap that large is still unproven here, as are threads, other browsers and other machines.
- Faster first downloads: the browser's own `fetch` path limits a cold read to roughly 30 to 75 MB/s here, so the lever is fewer bytes (compressed blocks, a boot set) rather than helper tuning.
- `immutable` caching for the browser's own cache, which a per-launch address rules out.

## 9. Still to test (checklist)

The plan is "Big apps: faster starts and fewer bytes" in [plan.md](plan.md) (W13); how each part works and what was measured is in sections 5a to 7 above. Everything below passes in the automated tests and in the headless Chrome, Edge and Firefox runs described there. What is listed here is what **has not been checked**: in the owner's own Chrome, on real game data, and on devices not tried.

**How to use this list.** Tick a line when done, write the number you saw next to it, and note the browser. Warzone 2100 is the real-data case (an Emscripten build with a data file of about 64 MB). Getting it needs a download, so the owner's OK comes first; it is to be packed with `Helios.Pack` and added through Admin > Manage Library like any app, in its own folder, and removed after.

### A. Before Warzone: the owner's own Chrome, with any app

These need only an app already in the library (Helios Big or a sample).

| # | Check | Expect | Done |
|---|---|---|---|
| A1 | Open an app with a `.wasm` over 512 KB, close it, open it again. In DevTools > Network, look at the `.wasm` row | First launch: a download. Second launch: served from the page (size shows as ServiceWorker/cache, or 0 bytes transferred) and much quicker | [x] |
| A2 | Launch page, Status tab | A row "Downloads kept for faster starts" with a size that matches what was kept | [x] |
| A3 | Press **Clear** on that row, then reopen the app | Size goes to 0; the app starts, only slower (downloads again) | [x] |
| A4 | The Library, for an app that can keep 1 GB or more (Helios Big) | The line "This app can keep up to about N on this device" shows before pressing Open | [x] |
| A5 | Admin > Manage Library | A Size column with three figures per app; removing an app removes its compressed copies | [x] |
| A6 | Admin overview > Saved downloads: press **Clear the compressed copies** | `data/compressed/` shrinks; the next launch refills it | [ ] |
| A7 | Admin overview: untick **keep downloads in browsers**, save, open an app that keeps | Nothing is stored (Launch Status shows 0 kept); the app still works | [x] |
| A8 | Help page | The "Big downloads kept" row reads right and matches what the pages do | [ ] |
| A9 | Over a real network (phone on mobile data, or a home connection from outside) | The compressed `.wasm` is much smaller on the wire than plain, and the second launch downloads nothing | [ ] |
| A10 | `data/compressed/` after several apps and builds | Stays under the limit (4 GB by default); a rebuilt app's old copies are gone | [x] |
| A11 | **Is the app memory figure the app's, or the browser's?** Open an app, note the bar's "app memory" and the Status tab figure; compare with Chrome's Task Manager (Shift+Esc) for that tab and the app's frame, and with the same app in a second browser profile with nothing else open | The owner saw about 2.3 GB while Chrome's stats showed about 2 GB for the whole browser. The two should be close only if the figure is the app's. If it follows the browser instead, the label is wrong and the number should be dropped or the method changed **Run 2026-11-28 (Chrome, Warzone 2100 at its main menu, nothing else of ours open):** Chrome's whole-browser total was 1.3 GB before and about 1.6 GB while the game played (the owner's Task Manager reading, +0.3 GB). The bar read **259 MB** 10 seconds after Play Now and **2.4 GB** about a minute later (the Status tab, same figure). So the figure is not the browser's total (it started far below it), and it is not the extra memory Chrome showed (it ended about eight times above it). Likely cause, not yet confirmed: the estimate counts the WebAssembly memory the game has set aside (a threaded Emscripten build grows a large shared heap) in full, while Task Manager shows memory actually used. **Decision (owner, 2026-11-28): the figure is not shown at all until it is understood** (hidden in the bar and Status tab, Help updated; the page still receives it). To confirm: in Chrome's own Task Manager (Shift+Esc inside Chrome, not Windows Task Manager, which lumps every Chrome process into one "Google Chrome (18)" row, 1,359.8 MB in the owner's screenshot `artifacts/task_manager_memory_test.png`) read the "Memory footprint" of the Warzone tab and of its subframe (`localhost:5395`) and compare with the page's figure. Helios.Host does not run the game (it only serves files: 58 MB and 32 MB in the screenshot, two hosts), so it is not where the game's memory is. **Result (2026-11-28, Chrome's own Task Manager, snapshots `artifacts/chrome_task_manager_before.png` and `_after.png`):** the game's frame (`Subframe: http://127.0.0.1/`, the app's own origin) went from **33,404K to 615,632K**, about **0.6 GB**; the Launch tab (`Tab: Warzone 2100 - Helios`) stayed at about 37 MB. In the same minutes the browser's estimate went from **2 MB to 2,410 MB**, about **four times the real footprint**, and stayed at 2,410 MB while the game sat at its main menu. So the figure is neither the browser total nor the game's footprint. It fits the idea that it counts WebAssembly memory the game has set aside whether or not it is used (the shared heap of a threaded build), but that is not proven. **The figure stays hidden.** If a memory number is wanted again, Chrome's own footprint for the app's frame is the number to match, and the browser's estimate does not. | [~] |

### B. With Warzone 2100: step by step

| # | Plan step | Check | Expect | Done |
|---|---|---|---|---|
| B1 | 2, compressed copies | Open Warzone once, wait, open again. Look at `data/compressed/` and the Network tab | Brotli copies of the `.wasm`, scripts and pages exist; `Content-Encoding: br` over HTTPS (`gzip` over plain HTTP); size on the wire is smaller; the game runs the same | [ ] |
| B2 | 2, real ratio | Note the plain and compressed sizes of the `.wasm` and the time Helios took to make the copy | **Measured 2026-11-27 (compression only, same settings):** `.wasm` 13.6 MB to 3.8 MB (28%) in 13 s, `.js` 17%, `index.html` 24%; see "Warzone 2100 on real data" above. Still to see in the live host: the copy appearing in `data/compressed/` and `Content-Encoding: br` | [~] |
| B3 | 2b, keep the module | Open, close at once, open again | If the `.wasm` is loaded with `fetch`, the second launch downloads no module. If it is not (worker or XHR), record that: it just downloads each time. **Done 2026-11-28 (Chrome, throwaway host): the second launch did not request `warzone2100.wasm` at all.** The 64 MB `.data` was downloaded again. | [x] |
| B4 | 3, block compression | Warzone's `.data` is one 64 MB file loaded whole by the engine. Run it through the helper in a test page that reads it by blocks (`helios-cache.js` with `?helios-block=`), or read it by hand: `GET data?helios-block=N&helios-size=4194304` | **Measured 2026-11-27 (compression only):** 16 blocks, 11 shrink (to 20 to 83%), 5 are under the 8% line and go plain; 60.3% on the wire overall; 0.3 to 1.2 s per block; the music file does not compress. Still to see through the live host: the decode check and the bytes | [~] |
| B5 | 4, OPFS | Same test page: read the whole file twice, then once more after closing the browser | Second read comes from disk (no block requests); Launch Status shows the kept size; Clear takes it to 0 | [ ] |
| B6 | 6, boot list | Same page: read the way the game starts, call `cache.booted()`, close, open again | The next start fetches the recorded blocks ahead and the first reads are fast; `JSON.stringify(cache.exportBoot())` saved as `boot.json` helps a browser with nothing kept | [ ] |
| B7 | 6, real gain | Time "open the app" to "first screen" with no list, with the saved list, and with a shipped `boot.json` | Three times; this is the number that says whether step 6 is worth it on a real game (the "halved" claim is from another project) | [ ] |
| B8 | 2b with limits | Warzone's Size on Manage Library and the Library note | Size is right; the note appears only if the estimate reaches 1 GB (it will not for 64 MB, which is correct) | [ ] |
| B9 | Clean-up | Remove Warzone from the library, delete the download | Its compressed copies are gone from `data/compressed/` | [ ] |

**Finding while measuring:** Warzone fetches its `.data` whole (not by range) and the second live launch downloaded it all again (64.4 MB plain), so steps 3, 4 and 6 do not apply to the game as built and the data costs a full download each launch; B5 to B7 need a test page that reads the file by blocks, which says little about the game. Whole-file compression of `.data` is not on (see above).

### C. Not tried anywhere yet

| # | Check | Why it matters | Done |
|---|---|---|---|
| C1 | A 3 GB file through the helper (OPFS segments of 256 MB) | The benchmark used 256 MB | [ ] |
| C2 | Safari and iPhone/iPad: Cache Storage, OPFS in a worker, Clear | Not tried; quotas are small and evict sooner | [ ] |
| C3 | An Android phone in Chrome | Memory and disk are tighter; the worker and the 256 MB segments may behave differently | [ ] |
| C4 | Two tabs of the same app | The second should fall back to the Cache API and still read right | [ ] |
| C5 | Low disk space on the device | The helper stops keeping and the Launch page says so (done with the browser's estimate faked, `scripts/check-helper.py` and `scripts/check-launch-progress.py`); **a really full disk is still to be tried** | [ ] |
| C6 | A browser closed during the first write of a big module | Next launch writes it again and nothing is half-kept | [ ] |
| C7 | The 16 GB-RAM case: a 4.5 GB heap, threads (`-pthread`), another machine | Unproven (see section 8) | [ ] |
| C8 | Many players at once on a slow link | The two-at-a-time compression and the six-in-flight blocks under load | [ ] |

### D. Known gaps (nothing to test; decide if they are worth building)

- Compressing any kind of file when a checker says it pays: planned as step 8 of W13 in plan.md (Warzone's `.data` would go from 64 MB to about 38 MB on the first launch).
- Fetching many small files in one request.
- Checking each block against its chunk hash in the browser.

### E. The proof pass, 2026-11-28 (Chrome 158 on Windows 11, a throwaway host, request logging on)

**Setup:** a fresh throwaway Helios (own empty data folder, port 5391, app ports 5395 to 5399) with four apps added through Manage Library: Helios Check, Warzone 2100 (the project's own web build), Helios Big (repacked with the current `helios-cache.js`, 3 GB data file) and Helios Threads. Every number below is from the page or from the host's request log. Nothing crashed, nothing returned wrong bytes, and the host logged no errors except one stale antiforgery token from an older session on the same address.

| # | What | Result |
|---|---|---|
| E1 | **Helios Big, first launch** (empty browser): wasm64 and wasm32 builds, a 4.6 GB heap, 512 MB read in 32 MB reads over 4 MB blocks, 100 random 64 KB reads | Finished, **0 wrong bytes** in every phase. Cold sequential read 41 MB/s, random reads median 138 ms. The host logged 214 block requests (897,581,056 bytes, all 200 and plain: the data is random, so no block shrinks) |
| E2 | **Helios Big, second launch** | **0 wrong bytes.** Sequential read **1,203 MB/s** (29 times faster), random reads median **0.4 ms** (about 350 times faster). The host log shows **no block requests** at all, only the 1-byte range probes; the module and scripts came as the small compressed copies (`big64.wasm` 3,748 bytes of 9,215) |
| E3 | **Clear while the app was open**, then launch again | The Launch page said "Cleared"; the app's storage went from 3.0 GB to 259 MB and the page did not crash. The next launch started from empty: all 214 blocks fetched again, **0 wrong bytes**, finished |
| E4 | **Admin switch off, then Warzone 2100** | Warzone downloaded its data and ran (main menu); the Launch page said **"Nothing kept yet"**. Switch back on: saved in `downloads.json` |
| E5 | **Warzone 2100** (first launch and the earlier second launch, 2026-11-28) | Ran at 60 fps; second launch did not request `warzone2100.wasm` at all and got the Brotli loader (see "second launch" above) |
| E6 | **Helios Threads** (wasm64 and wasm32, 8 worker threads) | Finished: shared counter exactly 12,000,000 on both, checks "wrong: 0", heap 4,768 MB (wasm64), the page stayed at 58 to 60 fps while the threads ran |
| E7 | **Helios Check** | Ran at 60 fps; the bar shows only the app's own "heap memory" (the browser's memory estimate is hidden, as decided) |
| E8 | **Library and Manage Library** | Helios Big: "This app can keep up to about 3.0 GB on this device" before Open, and "up to 3.0 GB kept on each device" in the Size column |

**Found by the pass (not a crash, not wrong bytes):**
1. **Kept size is far larger than what was fetched.** After E1 the host had sent **856 MB** of blocks, but the Launch page counted **2.8 GB kept** (storage 3.3 GB). The helper writes each block at its own position inside a 256 MB segment file, and a file grows to the highest position written, so reads scattered across a big file leave the segment files almost full-length even though most blocks were never fetched. A sequential read of the first 512 MB would keep about 512 MB; random access to a 3 GB file can reach the full 3 GB. The worst case is the "up to 3.0 GB" warning, which is therefore right, but the real cost is higher than the data used. **Fixed 2026-11-28 (plan step 4b): blocks are now stored densely in the order they arrive, with a small table from block number to slot.** Checked in headless Chrome, Edge and Firefox on a 20 MB file in 1 MiB blocks: 12 scattered reads fetched 12 blocks and the old layout kept **20,000,020 bytes** (the whole file) where the new one keeps **12,582,992 bytes (12 MiB plus the 80-byte table)**; 7 scattered blocks kept 7,340,112 bytes instead of 20,000,020; every read returned the right bytes; a second launch fetched nothing; reading the rest of the file fetched only the missing blocks; files of the earlier layout were removed on first use. The one extra cost is that the file's short last block takes a whole slot. The earlier checks (a second helper on the page, a new ETag, the Cache API fallback, a host that refuses blocks, the admin switch) still pass in Chrome. **Live, on the 3 GB Helios Big (1.2.0, in the same Chrome that had the old 2.8 GB layout):** the first launch after the upgrade fetched 214 blocks (897,581,056 bytes) and the Launch page said **856 MB kept** where the same run had said 2.8 GB; every phase finished with 0 wrong bytes, and the read from the kept copy ran at 453 MB/s.
2. **Incompressible blocks left a marker each. Fixed 2026-11-28.** The host kept a 0-byte `.none` file per block that did not shrink (214 files for this run, about 25,000 for a 100 GB file of noise); it now keeps one small file per big file, one bit a block (plan W15 step 7).
3. **The helper asked for `boot.json` at every launch and an app that shipped none got a 404 each time. Fixed 2026-11-28:** the host tells the entry page when the build has none (plan W15 step 7).

**Not run in this pass:** two tabs of the same app (two Helios Big pages would each allocate 8 GB of heap, too much for a working machine), Firefox and Edge through the live host, a slow or real network, low disk space, a browser closed in the middle of a first write, Safari and phones (rows A6, A8, A9 and section C stay open).

## 10. Appendix: keeping data in the browser, per app (research, 2026-11-28)

Why: plan step 9 in [plan.md](plan.md) is "a general way to handle data files, per app". The owner's worry is that what Helios keeps in a player's browser (a cache to start faster) may **affect saves** (the player's own progress) or **grow very large**. This note collects what is known, from web search results read on 2026-11-28 (not from the browsers' source code), says how sure each point is, and ends with what it means for the design. Read the confidence marks: **[doc]** is from the browsers' or standards bodies' own pages, **[forum]** is from forum or bug-tracker reports, **[ours]** is something measured or read in this project.

### 1. What a browser does with what a site keeps

1. **One origin, one pool.** Cache Storage, IndexedDB, OPFS, localStorage and service workers of one origin share one quota and, by default, one eviction decision. **[doc]** [MDN: Storage quotas and eviction criteria](https://developer.mozilla.org/docs/Web/API/Storage_API/Storage_quotas_and_eviction_criteria).
2. **Every Helios app is its own origin** (its own port, `127.0.0.1:5395` and so on, or its own name later). So an app's saves and the downloads Helios keeps for it sit in the **same pool**. **[ours]**
3. **Two modes: best-effort and persistent.** Without a grant, data is best-effort: the browser may remove it when disk is short, **a whole origin at a time**, not file by file. With `navigator.storage.persist()` granted, the browser will not evict it (Cache API, IndexedDB, File System API, localStorage and service workers all covered), though the user can still clear it themselves. **[doc]** [web.dev: Persistent storage](https://web.dev/articles/persistent-storage).
4. **Who grants persistence:** Chromium browsers decide by themselves from the user's history with the site, with no prompt; Firefox asks the user; Safari uses heuristics (for example a Home Screen web app). **[doc]** same pages. **Not found:** the exact signals Chrome uses (installed app, bookmark, engagement). Helios's Launch page already offers "Ask the browser to keep it". **[ours]**
5. **How much one origin may keep:** up to about **60% of the total disk** in Chromium and in Safari 17 and later (with all origins together capped near 80%); Firefox computes it from total disk and may not let an origin reach it. A private/incognito window gets a few percent. **[doc]** [MDN](https://developer.mozilla.org/docs/Web/API/Storage_API/Storage_quotas_and_eviction_criteria), [WebKit: Updates to Storage Policy](https://webkit.org/?p=14403). **So the quota is rarely the limit; the player's free disk space is.**
6. **How often eviction really happens:** Chrome's own research found stored data is "very rarely" cleared automatically for sites a person visits regularly. **[doc]** web.dev. Firefox evicts least-recently-used origins when disk is low. **[doc]** [web.dev: storage for the web](https://web.dev/articles/storage-for-the-web).
7. **Safari is the dangerous one for anything precious.** Safari's tracking prevention deletes **all script-writable storage** (IndexedDB, Cache API, service worker registrations and, per a WebKit bug thread, apparently OPFS too) for a site after **seven days of Safari use without the person interacting with that site**. A web app added to the Home Screen has its own counter and is not affected the same way. **[doc/forum]** [web.dev](https://web.dev/articles/storage-for-the-web), [WebKit bug 276998](https://bugs.webkit.org/show_bug.cgi?id=276998), [Apple forum](https://developer.apple.com/forums/thread/710157). Reports from 2020 to 2024; whether it still holds today was not checked.
8. **Storage Buckets (Chrome and Edge 122 and later only).** `navigator.storageBuckets.open(name, { persisted, durability, quota?, expires? })` makes a **separate bucket** that is the unit of eviction: one bucket can be marked "evict me first" (`persisted: false`) while another keeps persistence. IndexedDB and the Cache interface are available per bucket. **Firefox and Safari: not supported** (Firefox lists a positive position, Safari unknown). Whether OPFS is available per bucket was **not found**; whether the `quota` option shipped was **not confirmed**. **[doc]** [Chrome: Storage Buckets](https://developer.chrome.com/docs/web-platform/storage-buckets), [caniuse](https://caniuse.com/mdn-api_storagebucketmanager_open).

### 2. Where an app's own saves go (Emscripten, which Warzone uses)

- **IDBFS** keeps a file system in IndexedDB; nothing is saved until the app calls `FS.syncfs(false)`, so an app that forgets, or is closed first, loses the save. Emscripten is moving to **WasmFS with an OPFS backend**, which needs no manual sync; a newer `autoPersist` option for IDBFS exists. IDBFS data is best-effort unless persistence is granted. **[doc/forum]** [Emscripten File System API](https://emscripten.org/docs/api_reference/Filesystem-API.html), [emscripten issue 2492](https://github.com/emscripten-core/emscripten/issues/2492), [PR 21938](https://github.com/emscripten-core/emscripten/pull/21938).
- **So an app's saves live in the same origin, in IndexedDB or OPFS, next to what Helios keeps.** **[ours, to be confirmed for Warzone]**: where Warzone writes its saves and settings, and how big they are, has not been looked at.
- **What Helios's Clear touches today** **[ours]**: Cache Storage stores named `helios-*`, the OPFS folder `helios-cache`, and the `helios-boot` localStorage key. It never touches an app's own IndexedDB, stores or folders. That separation must stay.

### 3. What this means for the design

1. **Saves and caches must be treated differently, always.** A cache is **rebuildable** (re-download); a save is not. Everything Helios keeps by itself must be rebuildable, which means **a file of the app's own approved build** (its path, size and SHA-256 are in `build.json`). Helios never keeps, prunes, clears or measures-for-deletion anything else.
2. **Growth can put saves at risk.** A big best-effort cache makes the origin a bigger loss when it is evicted, and a full disk is the usual trigger. Three defences: **(a)** ask for persistence (already offered); **(b)** keep what Helios keeps **small and bounded** (a per-app limit, least-recently-used removal inside an app, a warning from 1 GB, which exist in part: the per-device total across apps is not tracked); **(c)** on Chrome and Edge, put Helios's kept files in **their own Storage Bucket with `persisted: false`** so a squeeze evicts the cache first and leaves the app's own bucket alone, with a plain fallback on other browsers.
3. **Saves cannot rely on the browser, least of all on Safari.** The seven-day rule and best-effort eviction mean a save held only in the browser can vanish. This is the case for the backlog item **Saves, step 1: Save/Restore backup** (the host keeps a copy of an app's save data, and the browser copy is treated as the working copy). Step 9's keeping must not make that harder: it keeps only rebuildable files, so the two stay separate.
4. **The check that a kept file is the real one is cheap:** the build lists each file's SHA-256, and hashing 64 MB in the browser is a fraction of a second, so a kept copy could be verified before use and dropped if it differs (a damaged or partly written copy). Not built.
5. **Growth across apps:** each app is a separate origin, so one app's page cannot see the others' totals. Totals could be estimated on the host from what each player has opened and each app's `KeptEstimate`, and shown on Now playing; real per-device totals need the player's browser (a Helios page cannot read other origins' storage). Open question.
6. **What the checker (step 8) and the keeper (step 9) have in common:** both decide per file from facts the host already has (size, kind, SHA-256, how the app asks for it), with no setting for the developer to make.

### 4. To find out before step 9 is built

| # | Question | How |
|---|---|---|
| R1 | Where does Warzone write saves and settings (IDBFS, OPFS, localStorage), and how large are they? | Play, save, then look at the app origin's storage in Chrome's DevTools (Application tab) on a throwaway host |
| R2 | Does a whole-file keep (the `fetch` wrapper) help Warzone: does its loader use a stored copy for `warzone2100.data`, and why is its own IndexedDB copy not used? | A test page that fetches like Warzone's loader; the request log method from large-apps.md |
| R3 | Do Storage Buckets work with Cache Storage and OPFS in current Chrome, and does a `persisted: false` bucket really evict before the default bucket? | A test page; Chrome's `chrome://settings/content/all` and DevTools; eviction itself is hard to trigger, so read the documented behaviour and check the API only |
| R4 | Is a kept file verified by hash worth the time on a 64 MB file in a phone browser? | Time `crypto.subtle.digest` on 64 MB in Chrome now, a phone later |
| R5 | What does the Safari seven-day rule do to OPFS today? | Needs Safari; keep as a limit to state until tried |

Sources are as linked above; read on 2026-11-28 by search, not by fetching the pages in full. Treat each as a pointer to confirm before relying on it.
