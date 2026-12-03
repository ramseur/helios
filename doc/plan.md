# Helios: Plan (.NET 10)

A .NET web portal where people sign in and run third-party apps built as WebAssembly, in their own
browser, as long as they own or license the app. Helios ships no third-party apps, firmware, keys, or
game data.

Companion files: [`README.md`](../README.md) (how to run it), [`LEGAL.md`](../LEGAL.md) (terms users
accept), [`CHANGELOG.md`](../CHANGELOG.md) (what changed and when). This file is the design, the status
and the roadmap. Update it, and the changelog, in the same commit as any change that affects them.

The rest of `doc/`: [`bundles.md`](bundles.md) (the app bundle, the license notice standard, how an app is
served, what an app can tell Helios and what Helios measures, building from source, the samples, Emscripten
install measurements), [`large-apps.md`](large-apps.md) (big games, wasm64, threads, measurements, browser-storage
research), [`supported-apps.md`](supported-apps.md) (what has been tried), [`security-review.md`](security-review.md)
(reviews and open security items) and `design/` (one plain page per screen).

---

## Status today (2026-12-03, version 1.0.0)

| Area | State |
|---|---|
| Stack | .NET 10 (pinned in `global.json`), ASP.NET Core Razor Pages, EF Core + SQLite, xUnit. Windows 11 x64 is the only platform the maintainers run; Linux is untested |
| Tests | About 600 pass (unit and integration). Coverage measured 2026-11-28: 93% of C# lines and 86% of script lines; what is left is mostly code that talks to the outside world (Let's Encrypt for domains, the real Emscripten download, the public address lookup) |
| Accounts and roles | **Working.** Setup with a one-time code, admin and member roles, Legal Notice acceptance, password rules, `--recover` for a lost admin password, sign-in rate limit. No account lockout (open, see `security-review.md`) |
| Library and apps | **Working.** One Library home (running apps first, then recent ones, each with a Settings panel), categories, fingerprint approval of an app's own build, ownership statements kept after removal |
| Catalog and Outside access | **Working.** The Catalog downloads apps from their makers' own sites, each file checked against a shipped SHA-256 (Warzone 2100, N64Wasm, TabStationToo, Ruffle, BrowserPod, Helios Check). An admin sets Outside access per app (scripts, styles, fonts, pictures, media, workers, frames, connections, WebSockets, forms, running text as code, builds with no WebAssembly file) and it is part of the approval |
| Bundles and big games | **Working.** `build.json`, `Helios.Pack`, a background check with progress, an optional data folder and start-up arguments, the `helios-cache` helper. See [`bundles.md`](bundles.md), [`large-apps.md`](large-apps.md) |
| Providers and building | **Working.** WebAssembly is built in; Emscripten installs as a checked framework; **Build from source** with the `emcc` recipe (`memory64` supported, threads not yet); **Set up a folder as an app**. Adding a provider from GitHub or a link is backlog |
| Serving apps | **Working.** Own address and port per app (5200-5219 by default), launch tokens, CSP, COOP/COEP, Fetch Metadata, compressed copies, ranges |
| Launch page | **Working.** Details panel (App, Status, Help), a bar of frames and browser storage, a per-app frame limit (30 to 120), Clear, Erase everything and Keep, plain messages when a browser cannot run an app |
| Audit and logs | **Working.** Audit log with filters, CSV export, retention, a System area and a Needs attention tab; daily files in `data/logs` |
| HTTPS | **Built and tested, not proven on a real network.** One Security page: the address to type, how people reach Helios (this PC only, public IP, own domain, home network), app ports, upload, redirect, HSTS, proxies. Let's Encrypt certificates for a public IP address come from Helios's own ACME client. `/Check` tells a device whether it is ready |
| Measured | wasm64 with a 4.6 GB heap and threads, in Chrome 158, Edge 158 and Firefox 161 ([`large-apps.md`](large-apps.md)). A real 16 GB heap, other machines, Safari and phones are untried |
| Legal | `LEGAL.md` and the BUSL-1.1 terms: wording points still open (W1) |

---

## Direction (decided 2026-11-22)

Helios is a **login-gated portal for running apps built as WebAssembly** (wasm32 or wasm64). People sign in,
see the apps they are entitled to, and run them **in their own browser, on their own CPU and GPU**. There is
**no streaming** and no server-side emulation. An app is supported only if the publisher ships it as
WebAssembly; **emulators are welcome only as WebAssembly builds.** Performance in the browser comes first.

A **provider** is a third party that runs apps (it is not an app); **WebAssembly is the first provider and is
built in**, because browsers already run it. Every game or other software is an **app**, with **its own
folder** and one choice of what runs it: **Use app folder** (the app carries its own build) or a provider.
An app's own build is approved by an admin by its fingerprint and re-checked before each open.

Owner decisions:
1. **WebAssembly is the only provider, for now.** No native programs, no server GPU.
2. **Login-gated.** Nothing is served to an anonymous visitor.
3. **Own it or license it.** The software cannot check this; it asks, records the statement and lets an admin revoke it.
4. **Best performance we can get**, using what browsers offer.
5. **The host stays as the shell:** accounts and roles, sessions, the audit log, Legal Notice acceptance, security headers and rate limits, the HTTPS pages, backup and the library.
6. **Retired:** launching native processes, native emulator providers, FFmpeg, window capture, the video player and the streaming WebSocket.

---

## Design notes

Short summaries of how each area works. The details are in the code, the tests, the changelog and the other docs.

**Providers.** A provider is described by a shipped manifest (name, license, pinned version, checksums, size, platforms). Emscripten is a **framework** provider: an admin installs it from Manage Library > Providers, Helios downloads every archive itself, checks it against the shipped SHA-256 and shows the license before anything is unpacked. It is the only toolchain that builds the C and C++ projects people already have, and Build from source uses it.

**Entitlement (own or license).** An **operator statement** when an admin adds an app (they may host it) and a **person statement** before each person first opens an app that is not under an open license. Statements can be revoked, are audited, and are kept after an app or person is removed.

**Safety of third-party code.** An app is code the portal did not write. It runs from its own address (one port per app, and the public IPv6 address over HTTPS when there is one), so it is a different origin from the sign-in. The portal's cookie is cleared before the first byte of any app file, requests an app starts are refused (Fetch Metadata), files need a launch token that names the session and build, and the app's own Content-Security-Policy limits what it can load and contact (everything outside is Off unless an admin turned it On).

**Performance.** Pick the best build the browser can run by feature detection (threads, SIMD, Memory64, WebGL 2, WebGPU), never by user agent. Serve files with ranges and a strong `ETag`; send compressed copies of the module, scripts and pages; read big data a block at a time.

**Big apps: faster starts and fewer bytes (W13).** Compressed copies of whole-file downloads; the big `.wasm` kept in Cache Storage so the next start downloads nothing; big data files sent compressed a block at a time (`?helios-block=`); `helios-cache.js` keeping blocks in the browser's private file system and fetching ahead what starting reads; notes for authors in [`large-apps.md`](large-apps.md) section 7a.

**App settings without opening the app (W14).** A Settings panel per app in the Library: how it starts (Normal, Wide, Full screen), the frame limit, and what the app keeps in this browser (Total, Cache, App data) with Clear, Erase everything and Ask the browser to keep it. It reads storage through a settings token and a storage page on the app's own address, so nothing starts.

**Smaller and faster under load (W15).** For 5 to 10 people at once: a launch token's checks remembered for a few seconds (revoking stays instant), one database query for the signed-in person every few seconds instead of per page, portal files compressed and kept by the browser, and the lighter .NET workstation garbage collector (about 50 MB instead of 77 to 85 MB). A load test with real users is kept in `scripts/load-test.cs`.

**The Library is the one home (W20).** One catalog of every app the person can open; each card says where it is (Running with End, Played on a date, Approved, or Needs your statement); running apps come first, then the most recent. Settings opens at the bottom of the page. There is no separate Now playing page.

**Catalog and Outside access.** One shipped data file lists each entry's files (URL, size, SHA-256), entry page, builds, license and links. Press Add and Helios downloads and checks every file, then asks for approval of exactly what it found. Outside access is a generic table by kind of request (scripts, styles, fonts, images, media, workers, frames, files without a resource policy, connections, WebSockets, forms, running text as code, no-WebAssembly builds); each is Off or On per app and is covered by the fingerprint. The person's side (asking each person, downloads, device features) is backlog.

**Build tab and Dev Studio.** Manage Library has five tabs: Apps, Catalog, Build, Providers, Categories. Build holds **Set up a folder as an app** (it looks inside, asks a few short questions, shows progress, and writes `build.json` last) and **Build from source**. A fuller Dev Studio for any kind of project is not designed.

**Apps with a data folder and start-up arguments (W16).** An optional second folder (for example an install of a game the person owns) served read-only under `/data/` and covered by the same fingerprint; `arguments` in `build.json` handed to the page as `self.__heliosArgs`; a folder picker so no path is typed.

**HTTPS.** Goal: every device that needs a secure connection can open Helios and run apps with full features. Built: a Let's Encrypt certificate for a public IP address (Helios's own ACME client, a short-lived profile of about 6 days, renewed at half life, every renewal reported), for a domain, an uploaded certificate, or a home-network certificate authority; the HTTPS, challenge and per-app HTTPS ports open and close while Helios runs with no restart; the app address is chosen automatically; redirect, HSTS (refused for untrusted certificates) and trusted proxies. Not yet proven on a real second device or against Let's Encrypt itself. A dynamic DNS name and the domain path with a second name for apps are backlog.

**Input and devices.** Keyboard, mouse and controllers work in the frame. Camera and microphone were dropped for now (apps get neither); a manifest permissions list is parked.

**Saves (W9, backlog).** Today an app's saves live in the browser's own storage for that app's address, so they belong to the browser profile, not the Helios account; Helios does not see or back them up. Step 1: **Save backup** and **Restore backup** on the App tab. Step 2: opt-in **Keep saves on this host**, per person and app, with a size cap, a My saves list, and a privacy-statement change before it ships.

**Browser support.** Launch measures what the browser can do and compares it with each build's `requires` before the frame starts; if no build can run, it says what is missing in plain words with **Open it anyway**. "Supported" means tested; the README lists what has been tried and says "not tested" for the rest.

**Sample acceptance test.** The product is proven when a real third-party WebAssembly app works end to end: MDN's `wasm-sobel` (CC0 with MIT parts, pinned to an upstream commit) through the acceptance stages in `tests/Helios.Tests.Samples` (run by hand), plus Helios Check, Big and Threads (W8).

**Statements and acceptances are kept (owner decision, 2026-11-23).** An ownership statement and a Legal Notice acceptance survive removing the app or the person: the link is cleared, the record keeps the names as they were, and it is ended with a reason (app removed, person removed, revoked by an admin, withdrawn by the person). Unlike audit entries they never expire. Admin > Audit log exports them as CSV.

---

## Roadmap, as of 2026-12-03 (version 1.0.0)

Status: **Done**, **Partly**, **Backlog** (designed or discussed, not built), **Open** (needs something outside our control).

| # | Item | Status | Notes |
|---|---|---|---|
| W1 | Legal wording | **Open** | Reviewed once the project is on GitHub. Points: the Additional Use Grant wording, the contribution terms, the retention wording in `LEGAL.md`, and whether a game runner that rebuilds a user's own copy of a game is acceptable |
| W2 | Remove the streaming path | **Done** | Streaming, FFmpeg, window capture, native launch and the emulator code are gone |
| W3 | App bundle format | **Done** | `build.json`, validator, fingerprint and re-check, `Helios.Pack`; see [`bundles.md`](bundles.md) |
| W3a | Providers | **Partly** | WebAssembly built in; Emscripten as a checked framework; Build from source. **Add a provider** (GitHub project or link), update checks and version switching are backlog |
| W3b | Input and devices | **Partly** | Keyboard, mouse, controller. Camera and microphone dropped for now |
| W4 | App folder and runs-with | **Done** | One folder and one Runs with choice per app |
| W5 | Entitlement | **Done** | Operator and person statements, revoke, audit, kept after removal |
| W6 | Delivery | **Done** | Own address per app, launch tokens, CSP, COOP/COEP, Fetch Metadata, compressed copies |
| W7 | Launch page | **Mostly done** | Feature detection, Details panel, frames and storage in the bar, per-app frame limit. **Not built:** several apps at once with Pause and Resume |
| W8 | Performance harness | **Done once** | Helios Check, Big and Threads, measured in Chrome, Edge and Firefox; not repeated on other machines |
| W9 | Saves | **Backlog** | Backup and restore in the browser, then opt-in saves on the host |
| W10 | Packaging and docs | **Done for 1.0.0** | Self-contained Windows package from `scripts/publish.ps1`, attached to the GitHub release |
| W11 | Logs | **Done** | System area and Needs attention tab in the Audit log; daily files in `data/logs` |
| W12 | Help page | **Done** | `/Help` for everyone, with a guide for admins. **Rule: when a feature changes, change its section in the same commit** (the design page and `Help.cshtml`) |
| W13 | Big apps: faster starts | **Mostly done** | Compressed copies, kept module, block reads, the cache helper. Left: checking on real game data (`large-apps.md` section 9), compressing any kind of file, and a general way to keep data files per app (research in `large-apps.md` section 10) |
| W14 | App settings without opening the app | **Done** | Settings panel per app in the Library |
| W15 | Smaller and faster under load | **Done** | See the design note above |
| W16 | Data folder and start-up arguments | **Done** | A first real engine from the owner's own files (DiabloWeb, Doom 3, OpenDiablo2) is still to try |
| W17 | Dev Studio | **Started** | The Build tab; a fuller Dev Studio is not designed |
| W18 | Art for apps | **Backlog** | Find a fitting picture in an app's folders and let the admin change it |
| W19 | Installing an app without AI or the command line | **Mostly done** | The Catalog and Set up a folder as an app are built; the rest is backlog |
| W20 | The Library is the one home | **Done** | Now playing was merged into the Library |

---

## Backlog

Designed or discussed, not built. None blocks 1.0.0.

- **Add a provider** from a GitHub project or a download link, with update checks and version switching. Open question: what happens to apps when a provider is updated or removed (proposed: apps keep the version they were last tested with until an admin moves them; Remove is refused while in use).
- **Several apps at once** with Pause and Resume, and a **memory guard** for apps that run a whole machine in the browser (the memory at risk is the person's computer).
- **Saves** (W9), as above.
- **Outside access, the person's side:** asking each person, a line before a large download, device features (camera, location, USB), and a host-wide default.
- **Serving an app at the root of its own address**, so single-page apps that assume they sit at a site's root (BrowserCode, JupyterLite, marimo and similar) run unmodified.
- **More Catalog entries:** container2wasm (Linux in the browser; needs Docker to make, GPL parts), Perspective, DuckDB-Wasm (needs a page written for Helios; its extensions come from outside), PGlite, JupyterLite, Pyodide, Tesseract.js, WebLLM. Each is judged against the Helios test (license, `eval`, outside loads, memory) and tried on a throwaway host first. See `supported-apps.md`.
- **BrowserPod:** more starter templates, an editor and AI tools; the licence needs the runtime loaded from the vendor's servers, so Helios never hosts it.
- **An AI workbench** built on a browser Node.js engine, so code written by an AI can run in a sandbox; and **Blazor and .NET** as a second build recipe next to Emscripten.
- **Art for apps** (W18), **install state on the Providers page** (a framework install takes minutes and the list says nothing while it runs), and **a fuller Dev Studio** (W17).
- **HTTPS extras:** a dynamic DNS name, and the domain path with a second name for apps on one certificate.
- **Saves-style extras:** per-app saves folders and add-on folders (patches, DLC).

---

## Security

Details, findings and open items are in [`security-review.md`](security-review.md). Done so far:

- **Setup needs a one-time code** in `setup-code.txt` in the data folder (a new one each start, deleted once an admin exists), for the page and the JSON call alike, from this PC as from anywhere else.
- **An app never runs beside a portal sign-in:** the app address clears the portal's cookie before the first byte, and a visit from this PC must use a name for this PC (`localhost`, `127.x`, `::1`) or the admin's app host (DNS rebinding).
- **Cookies:** `__Host-helios.session` over HTTPS (Secure, Path=/, no Domain), HttpOnly, SameSite=Strict, tied to the browser it was made in, 7 days unused or 30 at most; the anti-forgery cookie is Strict and HttpOnly.
- **Recovering a forgotten admin password:** `--recover` on the exe gives the oldest admin a starter password in a file only the account running Helios can read, ends every session, writes an audit entry and exits. There is no recovery page.
- **Names and CSV:** app and category names refuse control, invisible and direction-changing characters; CSV cells starting with `=`, a tab or a carriage return are defused.
- **App ports:** HTTP ports 5200-5219 open by default; an empty range is a choice and is kept as none.

Open items from the reviews: HTTPS and the proxy address, no account lockout, many addresses can overload a small host, unsigned programs, dependency checks by hand, and the retention wording in `LEGAL.md`.

---

## Open questions

1. **License wording** (W1, D6): **decided 2026-12-03:** an operator who charges the people who use Helios (for accounts, access or subscriptions) is making Commercial Use and needs a commercial license; there is no carve-out. Contributions come as pull requests under the project's own license.
2. **Saves:** in the browser (private, lost if storage is cleared) or on the server per person (follows the login, but the host then stores people's data and the privacy statement changes).
3. **Where packages come from:** an admin's folder and the Catalog, or later a publisher feed with signed manifests.
4. **App address at home:** with a public IP, apps use the public IPv6 address on the same certificate when there is one, else the same host on their own port. Still to prove on a real device and a real IPv6 network.
5. **COEP mode:** built as `require-corp`; an app that needs files without a resource policy switches to `credentialless` through the Outside access option.
6. **First real engine:** which real third-party WebAssembly engine to try first from the owner's own files.

---

## Architecture (as built)

```
Helios.slnx   global.json   Directory.Build.props   Directory.Packages.props   .config/dotnet-tools.json (dotnet-ef)
src/
  Helios.Domain/                 entities and constants (HostUser, AuditEntry, LibraryItem, AppStatement, AppSession, TermsAcceptance, LegalNotice, ...)
  Helios.Data/                   EF Core + SQLite: DbContext, migrations
  Helios.Apps/                   the app bundle: manifest, packer, validator, fingerprint gate, build recipe (no web code)
  Helios.Providers.Abstractions/ provider manifest and framework types
  Helios.Providers.Runtime/      manifest loader and the installer (download, check, unpack), process runner
  Helios.Host/                   ASP.NET Core: Pages/, Auth/, Library/ (apps, app address, launch, build from source, frame probe), Audit/ (audit log, system log),
                                 Network/ (HTTPS, proxies), Acme/, JSON API endpoints, wwwroot/
tools/Helios.Pack/               packs an app folder into a bundle (build.json with hashes)
tests/                           Helios.Tests.Unit, Helios.Tests.Integration, Helios.Tests.Samples (opt-in, by hand)
providers/emscripten/            the shipped description of the Emscripten framework
samples/                         helios-check, helios-big, helios-threads, helios-cache (all CC0)
scripts/                         publish.ps1 (the Windows package), make-sample-*.ps1
doc/                             this folder; doc/design/ holds one plain page per screen
```

**Accounts, sessions and security.**
- **Passwords:** salted one-way hashes (PBKDF2-HMAC-SHA512, 210,000 iterations, upgraded at sign-in).
- **Roles:** Admin and Member, re-read from the database on every request, so promotion, removal and a new Legal Notice version take effect at once.
- **Users:** admins add them with a starter password; people choose their own at first sign-in. Changing a password signs out other devices.
- **Cookie:** `helios.session` (`__Host-helios.session` over HTTPS), `HttpOnly`, `SameSite=Strict`, 7 days unused or 30 days at most; the keys live in `data/keys/`.
- **Sign-in limit:** 10 attempts a minute per address, then 429; the same error for an unknown user and a wrong password.
- **Defaults:** anything not public needs a member, admin pages need the Admin policy, every form has an anti-forgery token, and a person who owes the Legal Notice or a new password is sent to that step.
- **Isolation is tested** (`IsolationTests`). Details and open items are in [`security-review.md`](security-review.md).

**Data.**
- **Database:** SQLite (WAL, foreign keys on, migrations applied at start-up) behind interfaces so Postgres is possible later.
- **Tables:** Users, TermsAcceptances, InstalledProviders, LibraryItems, AppStatements, AppSessions, LibraryCategories, AuditEntries, HostSettings.
- **Data folder** (`Helios:DatabasePath` moves it): `helios.db`, `keys/`, `providers/`, `builds/`, `logs/`, `certs/`, setup and recovery files. Back it up while Helios is stopped, or use Admin > Backup (the database only, no keys).
- **Apps** stay where the admin keeps them; Helios stores paths and serves files read-only.
- **Schema changes** are EF migrations in `src/Helios.Data/Migrations/`; add one with `dotnet tool run dotnet-ef migrations add <Name> --project src/Helios.Data --startup-project src/Helios.Host --output-dir Migrations`.

---

## Legal and compliance principles

- **Bring your own files.** Helios ships no apps, games, firmware or keys, and does not link to any.
- **Legal Notice in source control.** `LEGAL.md` says people must own or license what they run, that Helios cannot check this, and that the **person is responsible**. It is linked from the README and shown at `/Legal`.
- **One checkbox, with a version.** Setup and each new person's first sign-in require agreeing to the Legal Notice. Each acceptance stores the person, the time and the version; when `LEGAL.md` changes, `LegalNotice.CurrentVersion` is bumped and everyone must accept again (a test fails if the constant and the "Last updated" line drift apart). These are records of what someone stated, never proof of ownership.
- **Statements are kept.** An ownership statement per person and app, and each acceptance, survive removing the app or the person (see "Statements and acceptances are kept").
- **Limits of the liability shift.** A notice allocates responsibility; it does not protect the project from claims about its own conduct.
- **No piracy tooling.** No scrapers, torrent or file-host integrations, key extraction, or protection bypass.
- **Sharing:** `LEGAL.md` section 7 allows sharing with household and friends only if each person has an account, has accepted the notice, and owns or licenses what they run; it rules out a public or commercial service.
- **Get real legal review** before any public launch. Nothing here is legal advice.

---

## History

Helios began (v0.1.0, 2026-11-03) as a **streaming host** for native emulators: the game ran on the host, FFmpeg captured and encoded it, and a player in the browser showed it. On 2026-11-22 the direction changed to the WebAssembly portal described above, because a spike showed that the emulator it was built around runs guest code directly on the host CPU and so cannot run as WebAssembly, and because running in the person's own browser gives the best speed and needs no graphics card on the host. Version 1.0.0 (2026-12-03) is the first public release.

## Decisions that still stand

| ID | Decision | Outcome |
|---|---|---|
| D1 | .NET version | **.NET 10** |
| D2 | Execution model | **WebAssembly in the browser, login-gated** (2026-11-22). Streaming was retired |
| D3 | Frontend | **Razor Pages** with small scripts |
| D6 | Helios license | **Business Source License 1.1** (2026-11-22; `LICENSE`, `NOTICE`, SPDX `BUSL-1.1` headers). The owner wants a fee only from people who take the code and sell it, which BSD cannot express. Licensor: Eric Ramseur. Additional Use Grant: production use is allowed except **Commercial Use** (selling the code, putting it in something sold, or offering it to third parties for a fee). Change Date 2030-12-03, Change License Apache-2.0 (GPL-compatible, as the BSL requires). Outside contributions come as pull requests under the project's own license (decided 2026-12-03) |
| D7 | Database | **SQLite**, Postgres possible later |

Dated choices that still hold, from the first month:
- **Single legal checkbox** at setup instead of per-game prompts; re-acceptance is enforced when the notice changes.
- **Admin screens are minimal by design:** no email, no password reset; one admin role, and any number of people can hold it (chosen when adding a person or changed in the Users list); only admins add apps.
- **A signed-in person changes their password** by giving the current one and the new one twice; the forced first change after an admin's starter password asks only for the new one; other sessions are signed out. (An earlier rule that skipped the current password was reversed by the 2026-11-23 review, because a stolen session cookie could otherwise lock the owner out.)
- **Checksum policy:** downloads are checked against a published checksum, or an admin explicitly approves a fingerprint; a level cannot silently drop.
- **"Apps", not "games":** categories are editable and the wording is generic.
- **The design folder is one plain, working copy of the app** (`doc/design/index.html` is the Library home): one version per page, no scripts, no generator. Mocks may show things that are not built; a test requires that everything the real page says is in its mock.
- **Logging is quiet by default** (address, warnings, real errors); antivirus can briefly lock freshly unpacked files, so moves and deletes retry; SQLite cannot sort a `DateTimeOffset`, so such lists are ordered after loading.
