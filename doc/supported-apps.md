# Supported apps and games

The apps and games that have been **tried on Helios** and what happened. One entry per app. It is a record of results, not a promise: an entry says what was
tested, on what, and what did not work. Anything not listed here has not been tried.

How apps reach Helios and what a bundle must contain is in [bundles.md](bundles.md) (the bundle, the license notice standard, approval by fingerprint, building from source).
What an app can tell Helios, and what Helios measures for it, is in [bundles.md](bundles.md) section 5. Big games, wasm64 and threads are in [large-apps.md](large-apps.md).

## Status words

| Status | Meaning |
|---|---|
| **Works** | Opened from the Library, played in the browser, and the owner confirmed it |
| **Works with limits** | The same, with the limits listed in its entry |
| **Tried, does not work** | Opened but could not be used; the entry says why |
| **Candidate** | Researched as a good fit, not yet tried |

## What every entry records

Source and version, what was downloaded (and its size), the exact bundle (files, license expression), what the browser needs, what was tested and by whom,
and what is known to be missing or untested. Results are dated. A build is approved by its fingerprint, so a changed build is a new test.

---

## Warzone 2100 (web build) — Works with limits

**Real-time strategy game, 3D.** Tried 2026-11-24 by the owner on a throwaway Helios (a separate data folder and port), commit `85904c9`.

| | |
|---|---|
| **What it is** | The Warzone 2100 Project's own web build, published at `https://play.wz2100.net/latest/` (Emscripten, WebAssembly, WebGL 2, threads). An unmodified copy: the page, loader, program and data as published. |
| **Project and source** | <https://github.com/Warzone2100/warzone2100> |
| **License** | Code and data GPL-2.0-or-later (the project's `COPYING.README`); a few files under CC BY-SA 3.0, CC0, OFL-1.1 and Boost, listed in its `COPYING.NONGPL`. In `build.json`: `GPL-2.0-or-later AND CC-BY-SA-3.0 AND CC0-1.0 AND OFL-1.1 AND BSL-1.0`. An open-source license, so Helios shows the source and terms links and keeps the missing-link warnings. |
| **Size** | About 84 MB: `warzone2100.data` 64.4 MB, `warzone2100.wasm` 13.6 MB, music 8.3 MB, terrain 0.8 MB, the loader and page about 0.9 MB, four icons 45 KB. 14 files. |
| **Build** | `wasm32` (the project publishes no Memory64 build). Entry `app/index.html`. No outside network hosts. |
| **Free to ship** | Yes: the game and all its data are free software, so the whole bundle can be built and shared (keep the notices and the source link). |

### What the browser and Helios must provide

- **Threads and shared memory**: the game asks for a shared `WebAssembly.Memory`, so the page must be cross-origin isolated. Helios's app address already sends the isolation headers
  (`Cross-Origin-Opener-Policy: same-origin`, `Cross-Origin-Embedder-Policy: require-corp`) and the launch frame carries `cross-origin-isolated`; worker threads are allowed.
- **WebGL 2** and a memory ceiling of about 1.5 GB (its default).
- A secure context: `localhost` and `127.0.0.1` count without HTTPS.
- On any host other than `play.wz2100.net` the page loads its data **relative to its own address**, so a self-hosted copy needs no changes.

### What was tested

Opened from the Library and played in Chrome on Windows 11 at `localhost`. The owner confirmed: the game loads, **the mouse works**, **audio works**, and **the frame rate shows in
the bar** with nothing sent by the game (Helios counts the frames the game draws; see [bundles.md](bundles.md) section 5). On the server side every file arrives at its exact size, the `.wasm`
has the right type, ranges work on the large data file, and the isolation headers are present.

**Speed-ups, measured 2026-11-28** on a throwaway host in Chrome (details in [large-apps.md](large-apps.md) section 6): on the second launch the 13.6 MB `.wasm` was not downloaded at all, the loader came as its 122 KB Brotli copy, and the 64 MB `.data` and 8 MB music file were downloaded again in full (the game's own loader does not keep them here). Compressed, the `.wasm` is 28% of its size and the `.data` about 60%.

### Known limits

- **The start page is unstyled** (plain text and buttons). Its styling is Bootstrap from `cdnjs.cloudflare.com`, which an app on Helios may not load (its policy is `default-src 'self'` and the build lists no network hosts), so the browser refuses it and the page is bare. The game itself is not affected: **Play Now** downloads the data and the game starts (seen again 2026-11-28 on a throwaway host: main menu at 60 fps). A copy that looks right would need the Bootstrap files put in the bundle and the page's two links changed, which makes it no longer a byte-for-byte copy of the project's page; not done. See "Notes for app authors" in [large-apps.md](large-apps.md).
- **No intro videos.** They are fetched from the project's own data host, `data.play.wz2100.net`, and Helios allows no outside hosts by default. The game skips them.
- **No service worker.** The page tries to register `service-worker.js`, which is not part of the bundle; it logs an error and the game does not need it.
- **Not tested:** keyboard play for long, controllers, saving and loading games, long sessions, multiplayer (the web build is single-player and skirmish), Firefox, Edge, Safari, phones and tablets.

### Make the bundle

Nothing from the game is kept in this repository. To rebuild it:

1. Download from the project's own site, into one folder `Warzone 2100/app/`: `index.html` (the page at `https://play.wz2100.net/latest/`), `warzone2100.js`, `warzone2100.wasm`, `manifest.json`,
   `pkg/music/warzone2100-music.js`, `pkg/terrain_overrides/warzone2100-terrain-classic.js`, and from `https://data.play.wz2100.net/latest/` the three data files
   `warzone2100.data`, `pkg/music/warzone2100-music.data`, `pkg/terrain_overrides/warzone2100-terrain-classic.data`, plus the four icons in `assets/` (the page asks for them).
2. Write `app/NOTICES.txt` naming the project, its licenses and the exceptions, and stating plainly that the program's statically linked libraries are not itemised (a known gap).
3. Pack and check it:

   ```
   dotnet run --project tools/Helios.Pack -- "Warzone 2100" --name "Warzone 2100" --version "web-<date>" --publisher "Warzone 2100 Project" ^
     --license "GPL-2.0-or-later AND CC-BY-SA-3.0 AND CC0-1.0 AND OFL-1.1 AND BSL-1.0" ^
     --terms https://github.com/Warzone2100/warzone2100/blob/master/COPYING --source https://github.com/Warzone2100/warzone2100 ^
     --entry app/index.html --build wasm32=app/warzone2100.wasm --notices app/NOTICES.txt
   ```
4. In **Manage Library > Add an app**, give the folder, tick the single box (approve this exact build, and state the right to host it). Each person then states they own or license it before first opening it.

A build published later is a new fingerprint: the app disappears from the Library until an admin approves the new one (Manage Library shows **Not approved** and an **Approve** button).

### What it taught Helios

- Threaded apps work through the existing app address and launch frame; no change was needed.
- An app that reports nothing still needs its frames shown, so Helios now counts them itself ("Frames the app is drawing"), shown in the bar for every app.
- Files the page asks for beyond what its loaders name (here, icons) must be in the bundle, or the page shows holes.
- A changed build (even icons added) correctly needs approving again.

---

## Helios Check (the test app that ships with Helios) — Works

A small C program built to WebAssembly with Emscripten, first-party, CC0. It reports its own numbers and is the example for [bundles.md](bundles.md) section 5. See `samples/helios-check/README.md`. Helios builds it itself with Build from source (the opt-in Samples test does this end to end).

---

## Helios Big and Helios Threads (first-party test apps) — Works

Two small CC0 C programs made to measure the browser, not to be played; see [large-apps.md](large-apps.md) for the figures and what they do not show. Both were opened from the Library through a throwaway Helios (own data folder and port) and run in headless Chrome 158 (Helios Big also in Edge 158 on a second run; the capability page in Firefox 161). Built with `scripts/make-sample-big.ps1` and `scripts/make-sample-threads.ps1`; the built bundles are not kept in git.

| | Helios Big | Helios Threads |
|---|---|---|
| **Builds** | wasm64 and wasm32 of one program, a 3 GB generated data file in 16 MB chunks | wasm64 and wasm32 of one program with threads (pthreads), a pool of 8 workers |
| **Showed** | wasm64 gets a 4.6 GB heap where wasm32 stops at 4,032 MB, at about the same speed; chunked reads cold (61 MB/s) and from the browser-kept copy (580 MB/s) with 0 wrong bytes | threads work with nothing extra from the app; a shared counter and shared buffer stayed correct; four threads allocated 4.6 GB together; the page stayed at 55 to 60 fps |
| **Not tested** | a real 16 GB heap, other machines, a visible window, the Keep storage button pressed | threads in Edge, Firefox and Safari, other machines, thread counts above 8, locks |

---

## Ruffle (Flash player) — Works with limits

Ruffle (`ruffle-rs`) plays Flash (.swf) files in the browser. In the Catalog, pinned to its npm package **0.8.0**, from its own files. Tried 2026-11-30 on a throwaway Helios with every Outside access option **Off**: its script and both WebAssembly files load from the app's own address, the engine starts and a Flash movie played at about 58 frames a second. It needs no outside access, no running of text as code and no data folder. Helios adds a small player page to open a .swf from your computer or play a built-in test movie. **Limits:** one headless run, not yet checked by the owner in their own browser; Flash files are the person's own (none ship); fonts default to none.

---

## N64Wasm (Nintendo 64 emulator) — Works with limits

`github.com/nbarkhina/N64Wasm` (MIT; the core carries GPL-2.0-only as well), a WebAssembly port of the ParaLLEl N64 core, shipped ready-made (about 3 MB). In the Catalog, from its maker's own files on GitHub. Tried 2026-11-29 (no game file): its page loads seven libraries from outside addresses and runs text as code in two places, so it **needs outside access an admin approves** (outside scripts, styles and running text as code); with those allowed the emulator page works inside Helios (module initialized, its save database created in the browser). The frame is cross-origin isolated, with SharedArrayBuffer, WebGL, WebGL2, WebGPU, audio and gamepad available. **Not tested:** running a game (you bring your own), speed, sound, controllers, save states across visits, plain `http://` on a network.

---

## TabStationToo (PlayStation 2 emulator, PCSX2) — Works with limits

`github.com/TabStationToo/TabStationToo` (GPL-3.0-or-later, with OFL-1.1 and MIT parts), PCSX2 compiled to WebAssembly; "early and experimental" by its own account. In the Catalog from its maker's files (about 16 MB, 33 files, demo build of 2026-11-29). Tried 2026-11-29 with no BIOS and no game: it **ran as it is, with no patching**; its page has no outside scripts and no running of text as code; its only outside address is optional disc-cover art, which Helios blocks (covers missing, nothing breaks). The emulator started. **Not tested:** a BIOS or a game, speed, sound, controllers. You bring your own BIOS and games.

---

## BrowserPod (Node.js terminal, IDE and AI workloads) — Works with limits

BrowserPod (`browserpod.io`, Leaning Technologies) runs Node.js (and bash) in a sandbox in the browser. It is an SDK under the proprietary BrowserPod Community Licence, so Helios does not copy or host it: **each person's browser loads the runtime and disk from BrowserPod's own servers**, the page shows "Powered by BrowserPod", and nothing loads until you press Start. The review offers the outside access it needs (scripts, connections, WebSockets, running text as code, no WebAssembly file of its own). The owner ran it in their own browser (2026-11-29): the pod booted and a bash shell opened. Helios adds a page offering a Terminal, BrowserCode's IDE (framed from its makers' site; needs **Outside frames**) and AI workloads. **Limits:** BrowserPod's and BrowserCode's servers see the person's address; the IDE and AI runners belong to BrowserCode, not Helios; the Enterprise Licence questions (self-hosting) are open in [plan.md](plan.md).

---

## Candidates

Researched on 2026-11-24 from each project's own pages. **None of these has been tried on Helios.** Licenses and data needs are as the projects state them; where a page did not say, it says "not stated".

| Project | Kind | Code license | Game data | Note |
|---|---|---|---|---|
| [Doom, via cloudflare/doom-wasm](https://github.com/cloudflare/doom-wasm) | Classic FPS (Chocolate Doom) | GPL-2.0 | Shareware `doom1.wad`, or [Freedoom](https://freedoom.github.io/about.html) (BSD-3-Clause, free) | Smallest and fully free with Freedoom; needs building with Emscripten; no prebuilt release. |
| [Pekka Kana 2](https://github.com/GMH-Code/PK2) | 2D platformer (indie) | MIT | Asset license not stated | Small; Emscripten build; a hosted build exists. |
| [Quake (Qwasm)](https://www.github.com/GMH-Code/Quake-WASM) | Classic FPS | not stated on the page | Shareware `PAK0.PAK`; a free version with bots is also offered | Single-player only. |
| [Quake 2 (Qwasm2)](https://www.github.com/GMH-Code/Quake2-WASM) | FPS | not stated on the page | Needs `pak0.pak` (demo or full), which cannot be hosted | Proprietary data: supplied by the person who owns it. |
| [OpenTTD](https://git.blob42.xyz/Archives/OpenTTD-patches/src/branch/master/os/emscripten/README.md) | Transport simulation | GPL-2.0 | Free OpenGFX, OpenSFX, OpenMSX | The Emscripten target was found in a patched fork; check upstream first. |
| [Hedgewars (WebWars)](https://raw.githubusercontent.com/apmlabs/webwars/HEAD/README.md) | Turn-based artillery | GPL-2.0 | Included (a 187 MB data file) | Needs a browser with JavaScript Promise Integration. |
| [fheroes2](https://ihhub.github.io/fheroes2/README_emscripten.html) | Strategy engine | not confirmed | Original data needed | Threaded build. |
| [d3wasm (Doom 3)](https://github.com/gabrielcuvillier/d3wasm) | 3D FPS engine | GPL-3.0 | Doom 3 demo (commercial) | No prebuilt release; last activity looked like 2023. |

Proprietary apps and games, which the person running Helios owns and runs, use a custom license (`LicenseRef-Proprietary`): Helios asks for no source link, terms link or notices file for them
(see "Proprietary apps" in [bundles.md](bundles.md)).
