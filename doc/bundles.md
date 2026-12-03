# Bundles and building apps

How an app is packaged for Helios, how Helios checks and serves it, and how Helios can build one from source. For people who make apps and for admins who add them. The design and roadmap are in [`plan.md`](plan.md); what an app can tell Helios is in section 5 below; big games are in [`large-apps.md`](large-apps.md); what has been tried is in [`supported-apps.md`](supported-apps.md).

## 1. The app bundle

An app is a folder Helios serves as published (read-only, in place). An app that **uses its own build** ("Use app folder") has this shape:

```
<app folder>/
  build.json        name, version, publisher, license (SPDX id, terms link, source link), notices file, runtime ("wasm"),
                    builds (wasm64 and/or wasm32, and what each needs), entry page, network hosts (default none),
                    optional start-up arguments (see below),
                    and every file in wasm/ and app/ with its size and SHA-256 (large files as per-chunk hashes)
  wasm/             the .wasm file(s)
  app/              the entry page, glue script and assets
  ...               the app's own data (read in chunks)
```

`build.json` is written by [`tools/Helios.Pack`](../tools/Helios.Pack), which also checks it. A file over 64 MB is listed in 16 MB chunks with a hash each (`--chunk-over-mb`, `--chunk-size-mb`); the manifest is written compact and may be up to 8 MB. Limits and timings are in [`large-apps.md`](large-apps.md) section 1.

**What the validator checks:** the schema, every listed file against its size and hash, paths that escape the folder or are links (refused), `.wasm` files as valid WebAssembly (a structural check; nothing is run), the builds (a missing wasm32 build only warns), the entry page, and the network hosts. It refuses a license that is not a plain SPDX expression, a link that is not https, and a notices file that is not in the file list.

**Data folder.** An app can have an optional second folder on the host, chosen on the Add or Edit page, for data kept apart from the app (an install of a game you own, for example). It is not part of `build.json`: the path is kept with the app record. Helios serves it read-only under `/data/` on the app's own address (so `/data/base/pak0.pak`), never copies or changes it, and lists it itself: every file that is not hidden, a dot-file, a link or an oddly named one, with its size and SHA-256, up to 20,000 files. One fingerprint covers the build and the data folder, so a changed, added or removed data file refuses the open until an admin approves it again. It cannot be the app folder or inside it, and is only for an app that runs with its own build.

**Start-up arguments.** `build.json` may have `"arguments": ["-data", "/data"]`, a list of plain text that an engine wants as its command line. `Helios.Pack` writes it from `--argument <text>` (repeat the option, in order); `helios-build.json` takes the same `arguments` field for a build from source. Helios checks it (at most 64 values, each 1 to 256 characters with no control characters, 4,096 in all), shows it on the Add page, includes it in the fingerprint, and gives it to the entry page as `self.__heliosArgs` (section 5 below); the app's page passes it to its engine (for Emscripten, `Module.arguments = self.__heliosArgs || []`). It is not read by an app that does not ask for it.

**Approval by fingerprint.** When an admin saves an app with Use app folder, Helios validates the bundle and shows its files and a **fingerprint** (over the manifest and every listed file). The admin approves exactly that: a folder has no publisher checksum, so this is the same first-use approval the installer has. The fingerprint is checked again before each open, so a build that changed underneath is refused until it is approved again. On the Add page the check runs in the background with a progress bar and a Stop button, and approving reuses it while nothing in the folder changed. An app that picks a **provider** instead needs no approval on the app; the provider is managed on the Providers page.

## 2. The license notice standard

Every bundle, whether a third party's prebuilt app served as published or one Helios builds, carries four things in `build.json`:

1. an **SPDX license expression** (for example `CC0-1.0 AND MIT`),
2. an **https link to the license terms**,
3. an **https link to the exact source** (pinned to a commit or an archive), and
4. a listed **notices file** naming every component and carrying each license's full text.

The validator **warns** when a link or the notices file is absent. Helios shows the license, the source link and the notices to everyone who opens the app (`LEGAL.md` sections 6 and 8). A notices file may say honestly that some notices are not itemised (the compiler runtime in the samples is the example); that is a known gap, not a clean bill.

**Proprietary apps.** Some apps have no public source because their operator has the right to run them. Such an app uses a custom SPDX identifier (`LicenseRef-Proprietary` or any `LicenseRef-...`). For those the validator asks for no source link, terms link or notices file and shows no warning about them; a link that is given must still be https, and the Launch page shows a Source link only when there is one. The person still states they own or license the app, and the admin still approves the exact build. Open-source licenses keep the warnings, because there a missing source link is usually a real obligation.

## 3. How an app is served

- **Its own address.** Each app is opened from its own origin, never the portal's: by default one port per app (5200-5219 over HTTP, 6200-6219 over HTTPS, Admin > Security > App ports), on `Helios:AppHost` if set, else on the other of `localhost` and `127.0.0.1`, else (over HTTPS) on another address on the certificate such as this computer's public IPv6 address, else on the portal's own host. Browsers send a host's cookies to every port on it, so on a shared host the app sees the portal's sign-in cookie in its requests: it is HttpOnly (the app can't read it), tied to the browser (the app can't plant one, see `BrowserBinding`), and the portal refuses requests the app starts (`FetchMetadataMiddleware`). A sign-in on a different host name than the portal's is cleared before the app's first byte.
- **A launch token.** Files come from `/t/{token}/...`. The signed token (4 hours) names the session, the build and the portal; the session and the person's statement are checked on every request, so ending a session or revoking a statement stops the files. An unknown token, the portal's own host, a path outside the folder, a file the build does not list, `build.json`, hidden files and links all answer 404. Browsers are refused an app file as a page (Fetch Metadata), so an app is only usable inside the Launch frame.
- **Headers.** Range requests and a strong `ETag`, `.wasm` as `application/wasm`, the app's own Content-Security-Policy (inline scripts and `wasm-unsafe-eval` allowed, `connect-src` only the hosts in `build.json`, framed by the portal only), and the isolation headers (COOP and COEP, `Cross-Origin-Resource-Policy`) that give threads and shared memory. Only the Launch page may frame the app address.
- **Caching and compression.** Every launch has a new address, so the browser's own cache never reuses a file. Helios makes up for it: it keeps a checked Brotli or gzip copy of the module, scripts, pages and style sheets and serves it with `Content-Encoding` (ranges are never encoded), keeps the app's `.wasm` in the browser for the next launch, and answers `?helios-block=` for big data a block at a time. Ship plain files: do not pre-compress them. An app that reads big files keeps them with `helios-cache.js`. Rules, limits and how a player or an admin clears or switches it off: [`large-apps.md`](large-apps.md) sections 5 and 5a.
- **One small addition.** The entry page is served with a short script added after its head tag, which counts frames, measures storage and applies the person's frame limit (section 5 below). Nothing on disk changes and the fingerprint stays the approved one; a page that cannot be changed safely is served exactly as it is.

## 4. Building from source

An admin can give Helios a local project folder (a GitHub project is planned) of something they own or are licensed to build and serve. It compiles with an installed **Emscripten** and goes through the same validator and fingerprint approval.

- **Emscripten.** Installed from Admin > Manage Library > Providers (a framework). Every download is checked against a shipped SHA-256; the install is about 2 GB and needs room for it plus a margin. Measurements are in section 7 below.
- **`helios-build.json`** at the project's root: `schemaVersion`, `name`, `version`, `license`, optional `publisher`, `termsUrl`, `sourceUrl`, `notices`, `network`, `recipe: "emcc"`, and an `emcc` section with `sources`, `includes`, `defines`, `optimize`, `memoryGrowth`, `maximumMemoryMb`, **`memory64`**, `shell` and `preload`. **There is no free-form flag field:** Helios assembles the compiler command itself, every path must be inside the project and not a link, defines are `NAME` or `NAME=value` only, and the optimize level is from a short list.
- **`memory64`** builds for 64-bit addressing so memory can grow past 4 GB (up to 16 GB with `maximumMemoryMb`); the result is listed as a wasm64 build. A 32-bit recipe asking for more than 4096 MB is refused. The first wasm64 build also builds Emscripten's 64-bit system libraries (about 5 minutes); later builds take seconds. Checked end to end with Emscripten 7.0.1 (`tests/Helios.Tests.Samples/Wasm64BuildTests.cs`, run by hand): the bundle is wasm64, its module has 64-bit memory, and the built app printed 64-bit pointers and an 8,192 MB heap limit in Chrome, Edge and Firefox.
- **Not supported yet:** `-pthread` (threaded apps are built by hand, as `samples/helios-threads` does), a GitHub project as the source, and build recipes other than `emcc`.
- **How it runs.** Helios copies the project (not hidden files, links or `node_modules`; at most 20,000 files and 500 MB) into `data/builds/<id>/source`, which stays as the exact source, runs the framework's Python on the compiler script there (no shell, a scrubbed environment, a 15-minute limit, output in `build.log`), packs `data/builds/<id>/bundle` with `build.json`, and checks it like any other app. The admin then uses **Add it as an app**.

## 5. What an app tells Helios, and what Helios measures

An app runs in a frame on its own address, so the Helios page around it (the Launch page) cannot read anything inside it. An app that wants to
show its own live numbers (frame rate, memory, level, anything useful for a bug report) can send messages to that page with
`window.postMessage`. They appear in the **App** tab of the Details panel under the screen, which stays closed unless something is wrong. Apps that
send nothing work exactly the same; this is optional.

```js
parent.postMessage({ helios: 1, type: 'stats', summary: '60 fps · heap memory 297 MB',
                     values: [{ label: 'Frames per second', value: '60.0' }, { label: 'Memory heap', value: '297 MB' }] }, '*');
```

The target origin is `'*'` because the app does not know the portal's address; send nothing private.

| `type` | Fields | What Helios does |
|---|---|---|
| `ready` | none | Clears the "Starting..." cover at once instead of waiting for the page to finish loading |
| `stats` | `summary` (text, up to 60 characters, shown as the first row of the App tab under Details), `values` (up to 24 of `{ label, value }`, label up to 40 characters, value up to 80, text or numbers) | Shows the summary and the values in the App tab (the slim bar under the screen is for the stats Helios itself measures: frames and the browser storage the app keeps). A value labelled exactly `Frames per second` also lets Helios mark the bar amber if the app stays under 20 for three updates in a row |
| `error` | `message` (text, up to 200 characters) | Marks the bar red, opens the Details panel and shows the message with a Restart suggestion |

Every message needs `helios: 1`. Anything else is ignored.

### Frames: shown for every app, with nothing sent by the app

The bar under the screen always shows a frame rate. Helios gets it in this order: (1) the app's own number (a value labelled `Frames per second`); (2) the frames the
app is actually drawing, counted by **a small script Helios puts at the top of the app's entry page as it serves it** (`FrameProbe`): it wraps the app's
`requestAnimationFrame`, counts the callbacks, and posts `{ helios: 1, type: 'frames', fps }` to the Launch page once a second; (3) only if that cannot run (an app that draws
from a worker, or an entry page Helios cannot change safely), how often the Launch page itself refreshes, shown as `screen N fps` so it is not mistaken for the app's rate.

What this changes about serving: the **approved files on disk are never touched** and the build's fingerprint is unchanged. Only the entry page's response differs, by that one script,
and only when the page is UTF-8, under 4 MB, and has a head or html tag; any other page or file is sent exactly as it is. The app can already post any message it likes, so a `frames`
number is informational, not a security boundary. Helios Check and other apps that report their own numbers keep working as before.

### Storage: shown for every app, with nothing sent by the app

The same script reports the browser storage the app's address uses (`navigator.storage.estimate()`, which only code on that address can see) as
`{ helios: 1, type: 'storage', usage, quota, persisted, kept }` every ten seconds (`kept` is what Helios keeps for faster starts). The bar under the app shows the total as "N stored". The Status tab shows it and whether the browser has promised to keep it. When it has not, the
**Ask the browser to keep it** button sends the one message Helios sends to an app, `{ helios: 1, type: 'persist' }`; the script, and only for a message from the portal frame, calls
`navigator.storage.persist()` and answers `{ helios: 1, type: 'persist', granted }`. An app can call `persist()` itself; this just gives the person a button. See [`large-apps.md`](large-apps.md).

### Memory: shown for every app, with nothing sent by the app

Where the browser offers it (Chrome and Edge, on a cross-origin isolated page, which an app's page is), the same script measures the whole page's memory with
`performance.measureUserAgentSpecificMemory()` (WebAssembly memory, JavaScript and workers together) and posts `{ helios: 1, type: 'memory', bytes }`, one measurement at a time,
15 seconds apart (the browser picks the moment, so the first number can take a few seconds). The number is received but **not shown for now**: it did not match Task Manager (259 MB, then 2.4 GB, while Chrome grew by 0.3 GB), so the Launch page reports nothing until it is understood ([`large-apps.md`](large-apps.md) section 9, A11);
a browser that cannot measure it shows "not measured". This is the app's whole cost on the person's device, so it is larger than the heap number an app may report itself
(Helios Check labels its own "heap memory N MB"). Like the other numbers it is informational, not a security boundary.

### Frame limit: chosen by the person, applied with nothing done by the app

Under **Details > Status > Frame limit** a person can keep **Match my screen** (the default: the app draws as often as the screen refreshes, so 60 on a 60 Hz screen and 120 on a 120 Hz one;
Helios itself sets no cap) or turn it off and choose **30 to 120** frames a second. The choice is remembered in that browser (it depends on that screen), not on the account, and **is saved for the app it was chosen in**: other apps keep their own, and an app with no limit of its
own uses the person's default. **Use this for every app** makes the current limit that default; **Use my default again** forgets the limit saved for this app. (Stored in the browser as `helios.fpsLimit.app.<app id>` and `helios.fpsLimit`; a value that is not 0 or a whole number from 30 to 120 is ignored.)
The Launch page sends it with `{ helios: 1, type: 'fps-limit', value }` (0 for match, or a whole number from 30 to 120; the script ignores anything else and anything not from the portal frame),
and the same script announces itself with `{ helios: 1, type: 'probe' }` so a saved limit is sent as soon as it is in place and again when the frame loads.

How it limits: the script hands the app's `requestAnimationFrame` callbacks out on a schedule and simply does not call them on the frames that come too soon; `cancelAnimationFrame` still works.
So a limit lowers the **average** rate to what was chosen (45 on a 60 Hz screen averages 45, but with uneven gaps, so the page suggests values that divide the screen's rate: 30 or 60 at 60 Hz, 60 or 40 at 120 Hz). A limit above the screen's rate changes nothing: a browser never draws more often than
the screen refreshes. It does not limit an app that draws without the browser's frame timer (a timer loop, or drawing from a worker); the page says so. The frames message carries the limit in effect as `limit`.
Measured in headless Chrome on a 60 Hz screen: limits of 30, 45 and 60 gave 30.7, 45.7 and 60.7 frames a second; 90 and 120 gave 60.7; a saved 45 was applied again on the next launch (45.3).

While the Details panel is open and covers most of the app, a browser may slow a hidden frame right down, so the frame count on the Status tab can read 0 then; close the panel to see the app's real rate.

### Start-up arguments: set by the build, handed to the app's page

An app's `build.json` may list `arguments` (see section 1 above). When it does, the entry page is served with one more small script after the others: `self.__heliosArgs = ["...", ...]`, the list in order. It is for an engine that wants command-line style arguments, for example an Emscripten page that sets `Module.arguments = self.__heliosArgs || []` before the engine starts. An app that does not read it is not affected, and an app whose build lists no arguments gets no script and no `__heliosArgs`. The values are written as JSON that escapes `<`, `>`, `&` and quotes, so an argument can only ever be text. The app cannot change the list, and an admin sees it when approving the build; changing it changes the fingerprint.

### Rules Helios applies

- A message is accepted only if it comes from **this session's app frame** and its origin is the app's address. Other windows, other frames and the page
  itself cannot send these.
- At most four `stats` messages a second are used; extra ones are dropped.
- Everything shown is set as **plain text** (never as HTML), cut to the limits above, and ignored if it is the wrong shape.
- Nothing is stored or sent anywhere: the numbers live in the page until it closes. **Copy details for an admin** (Help tab) copies what is shown, for pasting into a
  support message.
- Helios sends an app only these, read only by the Helios script in the entry page and only from the portal frame: `persist` (Ask the browser to keep it), `fps-limit` (the frame limit), `clear-kept` (Clear: the downloads kept for faster starts) and `clear-all` (Erase everything, after the person has confirmed twice). The Settings panel in the Library sends `persist`, `clear-kept` and `clear-all` to a small storage page on the app's address that carries only that part of the script and none of the app's code (see [`security-review.md`](security-review.md), "The storage page for the Settings panel").

`samples/helios-check` is a working example (`web/shell.html`, near the top of its script).

## 6. Samples

All are ours (CC0) unless noted, none ships third-party content, and the built bundles go under `artifacts/` (not in git).

| Sample | What it is | Build |
|---|---|---|
| `samples/helios-check` | A small C program that draws a picture and shows what this browser and host can do; built by Helios itself with Build from source. A prebuilt copy is in `dist/` | Build from source (the Samples test does it) |
| `samples/helios-big` | One program as wasm32 and wasm64, a 3 GB generated data file in 16 MB chunks, a timing page; results in `large-apps.md` | `scripts/make-sample-big.ps1` |
| `samples/helios-threads` | One program with threads as wasm64 and wasm32; scaling, shared memory, a 4.6 GB heap with four threads | `scripts/make-sample-threads.ps1` |
| `samples/helios-cache` | `helios-cache.js`, a helper that reads a big file a block at a time (compressed on the way), keeps the blocks in the browser's private file system between launches, and remembers what starting needs; usage in `large-apps.md` section 7a | copy into a bundle |
| wasm-sobel (MDN, CC0 with an MIT part) | A real third-party prebuilt app, pinned to a commit, used by the sample acceptance tests in `tests/Helios.Tests.Samples` | `scripts/make-sample-sobel.ps1` |

The `make-sample-*.ps1` scripts need an installed Emscripten (`-Framework <folder>`) and the .NET SDK. Known-good and deliberately broken bundles for the tests (a bad file hash, a path escape, an invalid `.wasm`, a bundle that tries to contact another host, an app folder that goes missing) live in the test projects.

## 7. Appendix: Emscripten install measurements

First measured 2026-11-22; the runs below are in date order.

Measured by installing the latest SDK with `emsdk` into a scratch folder on the development machine (Windows 11,
fast connection), then deleting it. This supported the "Build from source" idea in `plan.md`, which is now built (see
section 4 above).

| What | Result |
|---|---|
| Version installed | 7.0.1 (`emsdk install latest`) |
| Installed size | **2,028 MB** |
| Of which | the compiler and Emscripten 1,856 MB, Node 24.19.0 101 MB, Python 3.13.3 71 MB (it installs its own) |
| Time | 97 seconds |
| Compressed download | not measured (the installer deletes its archives after unpacking); the Node archive alone was 36 MB |
| First attempt | **failed** while unpacking Node because the folder path was too long for Windows; it worked from a short drive path. A Helios install location must be short |
| How it installs | the `emsdk` script clones, then downloads several parts; it is not one release file, so it does not fit the checksum and approve step that other providers use |

Compiling a project runs that project's build scripts on the host, which is why building from source needs a
sandbox designed before it is built.

### Verify-then-install experiment (2026-11-23)

Tested the plan's idea that Helios downloads and checks the archives itself, then lets `emsdk` use them. Emsdk tag 7.0.1 (GitHub
archive `emsdk-7.0.1.zip`, SHA-256 `9fb476308f259cb…` as downloaded) installed into `C:\hx\e` (a short path) on Windows 11.

| Finding | Result |
|---|---|
| `EMSDK_KEEP_DOWNLOADS=1 emsdk install 7.0.1` | Resolved to `sdk-releases-9146b21a8350e85c9934cf570f7a6ceb7470623b-64bit`; **84 s**. Kept the three archives in `downloads/` |
| The archives (all from `storage.googleapis.com/webassembly/emscripten-releases-builds/`) | `…/win/9146b21a…/wasm-binaries.zip` 708,455,295 bytes, SHA-256 `5a8913d76bd0f36ca575864236fc5049cd25a7cbe5d4d730b9814f50f8755a81`; `…/deps/node-v24.19.0-win-x64.zip` 37,304,352 bytes, `57f71ab3652e797d84acddc79c81cc9ff1c6ddb2a1974cdb83f00fee9bff4c73`; `…/deps/python-3.13.3-0-win-amd64.zip` 29,736,374 bytes, `6fe7a540c6b8b185780467cf7495e884ee62316ec4abb19e1c735b8a77c62465` |
| **Pre-placed files are used** | After deleting the installed folders and keeping `downloads/`, a second install printed "already downloaded, skipping" for all three and downloaded nothing. So Helios can download and hash the archives itself and place them there. (Emsdk does not check them, as the source reading said: whatever is placed is trusted, so Helios's own check must come first) |
| No `npm ci` ran | The install used the packages already in `wasm-binaries.zip`: nothing from the npm registry was downloaded in this run |
| `emsdk activate 7.0.1` (without `--permanent`) | Worked; wrote `.emscripten` in the install folder; no registry change |
| `emcc 7.0.1` compiles | A tiny C program built to wasm32 (`t32.wasm`) and, with `-sMEMORY64=1 -sALLOW_MEMORY_GROWTH=1 -sMAXIMUM_MEMORY=16gb`, to wasm64 (`t64.wasm`); the wasm32 build ran under Node and printed its line. emcc warns that `MEMORY64` is deprecated in favour of `-m64` / `--target=wasm64` |
| **First wasm64 build is slow** | It generated Emscripten's system libraries into the install's own `cache/` first: about **7 minutes** the first time (wasm32's were quicker). The install folder must therefore be **writable by Helios** and grows with use |
| Sizes | `upstream` 1,890 MB (including generated libraries), Node 106 MB, Python 78 MB: about **2.07 GB**; the three kept archives add **0.74 GB** while installing |

Consequences for the install slice: the disk check must count the installed size **plus the archives plus room for the cache**
(2.1 + 0.74 + margin), not the size plus a quarter; the archives can be deleted after a verified install; the verify step should
compile wasm32 first (fast) and pre-build the wasm64 libraries as a visible, cancellable step, or say that the first wasm64 build is slow.

### First real install through Helios (2026-11-23)

Helios's own installer (download, check, approve, install, verify) was run for real by `tests/Helios.Tests.Samples/EmscriptenInstallTests.cs`
into `C:\hx`: **about 2 minutes** in total, all four files matching their shipped checksums, and a real compile to WebAssembly at the end.
Three things the earlier hand experiment hid, because this PC has Python and a normal environment:

| Finding | What Helios does |
|---|---|
| **`emsdk.bat` cannot start without a Python.** It looks for `python/3.13.3_64bit/python.exe` inside the install, then for `python` on the PATH; it never bootstraps one | Helios unpacks its checked Python archive into that folder before the first run (`bootstrapInto` in the description) |
| **The installer then tried to unpack Python over the copy it was running from** and Windows refused (`Permission denied ... libcrypto-3.dll`), because a tool only counts as installed when its folder holds a `.emsdk_version` file naming it | Helios writes that file (`bootstrapTool`) after unpacking |
| **`emsdk.py` fails without `ProgramFiles`** in its environment (`KeyError`), so a fully empty environment is too empty | Helios passes a short fixed list of machine-level settings (`ProgramFiles`, `ProgramData`, `PROCESSOR_ARCHITECTURE` and similar; nothing user-specific or secret) and points `TEMP`, `HOME` and `APPDATA` inside the install |

So the earlier note that "Windows and macOS get Python from emsdk" was wrong for the first run: on Windows emsdk needs a Python before it can install one.

### Memory64 builds through Helios (2026-11-25)

With a restored copy of the 2026-11-23 install (Emscripten 7.0.1), Helios's own Build from source (`SourceBuildService`, `tests/Helios.Tests.Samples/Wasm64BuildTests.cs`) compiled a tiny project with `"memory64": true`. The first wasm64 build took **about 5 minutes** (it generated the 64-bit system libraries into the install's own `cache/`; the threaded variants, for a hand build with `-pthread`, took about another minute); the next took **11 seconds** in total, including packing and checking. The module's memory has the 64-bit flag, the bundle is listed as wasm64, and the built app ran in Chrome 158, Edge 158 and Firefox 161. The install folder therefore has to be writable by Helios and keeps growing as libraries are generated.
