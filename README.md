# Helios

A login-gated web portal for running apps in your own browser using third-party **WebAssembly**
software that Helios installs and manages, as long as you **own or license** the app.

> **Status: version 1.0.0.** Helios runs **WebAssembly apps in your own browser**. Working and tested: accounts and roles,
> the Library, a **Catalog** of apps Helios downloads from their makers' own sites (checked against checksums), apps that carry
> their own WebAssembly build (approved by fingerprint and served from their own address), **Outside access** that an admin
> sets for each app, Build from source with Emscripten (including wasm64), the audit log and HTTPS management. Not yet done: proof of HTTPS on a real network.
> See [doc/plan.md](doc/plan.md) for the design and the roadmap.

## Legal notice: read this first

Helios is for apps you own or license. You sign in, and before you run an app that is not under an
open license you state that you own or license it. Helios includes no third-party apps, games,
firmware, BIOS images, or keys, and does not bypass copy protection or license checks. Ownership
can't be verified by the software, so **you are solely responsible** for your use of it.

Using Helios requires agreeing to the full terms in **[LEGAL.md](LEGAL.md)**, which are shown at
setup and at each person's first sign-in.

![The Helios Library: every app as a card, with where it is and its Settings](doc/images/library.png)

## Use cases

1. **App and game companies** can deliver their software straight to users in the browser, with nothing to
   download or install and no executables to distribute.
2. **Portal admins** can host licensed apps for their users, with sign-in, roles and an audit log.
3. **Teams** can develop software or run AI workloads in one place.

## What it does

- **Sign-in first.** Nothing is served to someone who is not signed in. Each person has their own
  account (a member, or an admin: any number of people can be admins); an admin-only audit log records who did what.
- **Run WebAssembly apps in your browser**, on your own CPU and GPU. There is no streaming and no
  server-side emulation, so the host needs no graphics card. Apps are `wasm32` or `wasm64`; Helios
  picks the best build your browser can run.
- **Own it or license it.** Apps that are not under an open license ask you to state that you own or
  license them. An admin can revoke that. Helios cannot enforce a license once an app's files are in
  your browser, and does not claim to.
- **WebAssembly is the first provider**: a third party that runs apps, that supplies an engine. It is
  built in: browsers already run WebAssembly, so there is nothing to download and Helios stays small. Emscripten installs as a
  checked framework for Build from source. Each provider runs separately from Helios and keeps its own license. (Adding a provider
  from a GitHub project or a download link is designed but not built yet.)
- **Every game or app is listed under Apps.** You type its folder and Helios checks it, then choose
  what runs it: **Use app folder** (it carries its own build) or a provider from the list. Large apps
  are read in chunks over HTTP range requests, so nothing is loaded whole, and Helios sends scripts and the program file compressed and
  helps the browser keep them for the next start (see **Privacy** for what that keeps on your device). Helios never bundles
  third-party software.
- **Third-party code is kept apart** from the portal: apps load from a separate origin in a sandbox,
  so they cannot reach your sign-in.
- **Only WebAssembly.** An emulator is welcome if it is a WebAssembly build (installed as a provider). Native emulators are out of
  scope, because they run on the host's CPU and cannot run in a browser.

### What is built today

**People and control**
- Accounts and roles, sessions, and Legal Notice acceptance.
- Ownership statements, kept even after an app or person is removed.
- An audit log (including warnings and errors from Helios itself), daily log files, backup, security headers and rate limits.

**The Library and apps**
- The **Library**: one home, with running apps first, then recent ones, each with its own Settings panel, plus categories.
- The **Catalog**: Warzone 2100, N64Wasm, TabStationToo, Ruffle, BrowserPod and Helios Check, each downloaded and checked by Helios itself.
- **Set up a folder as an app**, and Add and Edit pages that show the build's details.
- **Outside access**, set per app.
- **Build from source** with Emscripten.

**Running apps**
- The app bundle format and checks: `build.json`, fingerprint approval, big files in chunks, an optional data folder and start-up arguments.
- Apps served from their own address, with launch tokens and isolation headers; compressed delivery for big apps.
- The Launch page: what the browser can do, frames, storage, a frame limit of 30 to 120 per app, and what an app has kept for faster starts, with a Clear button.

**HTTPS and devices**
- One Security page for HTTPS: a Let's Encrypt certificate for a public IP address or a domain, an uploaded certificate, a home-network certificate, redirect, HSTS and reverse proxies.
- A page that checks a device (`/Check`).
- The Windows release package.

**Not built yet:** adding a provider from a GitHub project or a link, several apps running at once with Pause, saves on the host, and threads in Build from source. See [doc/plan.md](doc/plan.md).

## Requirements at a glance

- **The computer that runs Helios (the host):** Windows 10 or 11 on x64 (the only platform it has been run on so far; Linux x64 is expected to work but is untested). The Windows package needs nothing installed. From source you need the .NET 10 SDK. There is no database to install (SQLite is built in), no graphics card, and no streaming: apps run in each person's own browser. Run it as an ordinary user, not as Administrator or root.
- **The people playing:** a supported browser, nothing else to install. The best-tested are current desktop Chrome and Edge (Chrome 158 and Edge 158 so far); Firefox runs the capability checks; Safari, phones and tablets are untried. The browser must run WebAssembly, and each app may also need threads, 64-bit memory, WebGL 2 or WebGPU. Helios measures what the browser can do and says so in plain words before an app starts (see **Browsers** below).
- **The network and HTTPS:** one inbound port you choose (default `5000` for the package, `5171` from source), and outbound HTTPS only when an admin asks Helios to download a provider. **The host provides HTTPS** for anyone not on the host PC: browsers give apps threads, shared memory and the fastest features only on a secure connection (HTTPS, or `localhost` on the host PC itself). Helios can get a free Let's Encrypt certificate for a public IP address or domain, use one you upload, or make a home-network certificate (see **Using Helios from other devices (HTTPS)**).
- **The apps:** Helios includes none. You bring apps you own or license, packed with `tools/Helios.Pack` or built from source with Emscripten ([doc/bundles.md](doc/bundles.md)). The Catalog offers the small Helios Check test app, and `samples/` holds the sources of four test apps.

Details and the full tables are under **Requirements to run on a server** below.

## Quick start (Windows)

1. **Download** `helios-1.0.0-win-x64.zip` from the [Releases page](https://github.com/ramseur/helios/releases) and unzip it somewhere you can keep it. Helios keeps its accounts and settings in a `data` folder next to `Helios.exe`.
2. **Double-click `Helios.exe`.** A console window opens and stays open while Helios runs; closing it stops Helios. Windows may warn about an unknown publisher, because the program is not code-signed yet: choose **More info**, then **Run anyway**.
3. **Open <http://localhost:5000>** in your browser. Helios does not open it for you, and port 5000 answers on this PC only. If that port is busy, start it from a terminal with `Helios.exe --urls http://localhost:5290` and use that address instead.
4. **Set up the admin.** The first visit goes to the setup page. It asks for a one-time code: the console says where it is, and it is in `data\setup-code.txt` next to `Helios.exe`. Enter the code, choose a user name and a password of at least 12 characters, and accept the Legal Notice.
5. **Try an app.** Open **Admin > Manage Library > Catalog**, press **Add** beside **Helios Check**, then open it from **Library**.

That is all you need to start. The steps below cover adding your own apps and people, other devices and HTTPS, and building from source.

## Getting started

1. **Get Helios.** On Windows, unzip the release package and double-click `Helios.exe` (see **Run the Windows package**); or from a source checkout run `dotnet run --project src/Helios.Host` (see **Build and run**).
2. **Set it up.** Open `http://localhost:5000` (package) or `http://localhost:5171` (source). The first visit goes to the setup page. It asks for the one-time setup code in `setup-code.txt` in the data folder, a user name and password for the first admin, and your agreement to the Legal Notice. A forgotten admin password is fixed with `--recover` (see **First run and updates**).
3. **Try a test app.** In **Admin > Manage Library > Catalog**, press **Add** beside Helios Check, then open it from **Library**. It shows what your browser and this host can do.
4. **Add an app.** In **Admin > Manage Library > Catalog**, press **Add** beside an app Helios can fetch (it downloads and checks every file, then asks you to approve it). Or add one you already have: in **Manage Library > Apps > Add an app**, give the app's name and category, choose its folder on the host with **Choose folder**, and choose **Use app folder** (it carries a `build.json`) or a provider. Helios shows what it found and asks you to approve that exact build. Each person may be asked to state that they own or license an app before first opening it.
5. **Add people.** In **Admin > Users > Add user**, choose a user name, a starter password and a role (Member, or Admin; any number of admins). They sign in, accept the Legal Notice and choose their own password.
6. **Use it from other devices.** Open **Admin > Security** and choose how people will reach Helios (a public IP address with a free Let's Encrypt certificate, your own domain, an uploaded certificate, or only this PC). The **Check a device** page tests a phone or TV. See **Using Helios from other devices (HTTPS)**.
7. **Build it yourself (optional).** You need the .NET 10 SDK (10.0.103 or a later 10.0 release; `global.json` pins it) and nothing else. From the repository root:
   - `dotnet build Helios.slnx` builds everything (warnings are errors).
   - `dotnet test Helios.slnx` runs all the tests (about 600; the integration tests take several minutes). Stop a running Helios first on Windows, because it locks its own files.
   - `dotnet run --project src/Helios.Host` starts it for development on `http://localhost:5171`. Run it from the repository root in Development mode, or it opens an empty data folder and shows unstyled pages (see **Run from source**).
   - `pwsh scripts/publish.ps1` makes the Windows release package (a self-contained folder, a zip, release notes and checksums) in `release/`.
   - To build an **app** for Helios rather than Helios itself, use `tools/Helios.Pack` to pack a folder, or **Admin > Manage Library > Build** (**Set up a folder as an app** for finished web app files, **Build from source** for a project) to build a C or C++ project with Emscripten (see [doc/bundles.md](doc/bundles.md)).
8. **Look after it.** Back up the `data` folder while Helios is stopped (or use the backup on the Admin overview). The **Help** page in Helios explains every screen in plain words.

## Privacy

Helios has no telemetry and no analytics, and its pages load nothing from other sites. Apps run in your own browser and Helios sends them only your provider and app files, from the host
to your browser. Helios records, for the admin's audit log, when you sign in, open, pause, resume or end
an app, and state that you own or license one; it records nothing you do inside an app. Apps and
providers are third-party code in a sandbox that can contact only the sites they list. Anything an app
saves stays in your browser, not on the host and not under your Helios account. For faster starts Helios may also keep copies of the app's own files (its program file and pieces of big data files, never your saves) in your browser: the Launch page shows how much and has a **Clear** button (and **Erase everything** removes all of an app's browser storage, saves included, after two confirmations), and an admin can switch it off for the whole host. Saves are not backed up: people who share one
browser profile share an app's saves, so give each person their own profile or device. Each app gets its own port
(5200-5219 unless an admin changes it under Security > App ports), so each is its own browser address and can't read another's saves; if an admin turns the ports off, all the apps share one address and can read each other's saves. Your Helios sign-in is never
visible to an app. Helios keeps a record of every statement that someone owns or licenses an app, and of every Legal Notice acceptance, with the names as they were, **even after the app or the account is removed** (an admin can export them from the Audit log page; unlike audit entries they never expire). The only outbound connections are the
downloads an admin asks for (a provider from a GitHub project or a download link); they come from
GitHub (`api.github.com`, `github.com`, `*.githubusercontent.com`) and, for the Emscripten framework, `storage.googleapis.com`. The same statement, in plainer words, is shown
to every signed-in person in My settings.

## How it fits together

The portal is an ASP.NET Core app with a SQLite database. It serves each app's files to signed-in, entitled people from the
app's own address (one port per app by default), with cross-origin isolation turned on for that address so threads and shared
memory work. The Launch page frames the app, shows what the browser can do and how the app is running, and the app's files are
read in chunks with HTTP range requests, so nothing is loaded whole. The design, the app bundle format and the roadmap are in
[doc/plan.md](doc/plan.md) and [doc/bundles.md](doc/bundles.md). Which apps and games have been tried, and what happened, is
recorded in [doc/supported-apps.md](doc/supported-apps.md); big games and the measurements for wasm64 and threads are in
[doc/large-apps.md](doc/large-apps.md).

> **The sections below cover running Helios:** HTTPS, reverse proxies, configuration, the data folder and building.

## Requirements to run on a server

Helios is meant to run on Windows and Linux. **Windows 11 x64 is the only platform it has been run
on so far.** Linux x64 is expected to work (the app is plain .NET and ships SQLite's Linux libraries)
but has not been tested yet.

### What the Helios host needs

| Need | Windows | Linux |
|---|---|---|
| Operating system | Windows 10/11 or Windows Server, x64 | A glibc-based x64 distribution such as Debian or Ubuntu (untested) |
| Runtime | ASP.NET Core Runtime 10.x | ASP.NET Core Runtime 10.x |
| To build from source | .NET 10 SDK (10.0.103 or a later 10.0 feature release, pinned in `global.json`) | Same |
| Database | None to install. SQLite is built in and stored in a single file | Same |
| Disk | Writable data folder (see below), plus space for providers | Same |
| User account | A normal, low-privilege account. Don't run as Administrator | A normal, low-privilege user. Don't run as root |

The web UI is built into the app (server-rendered pages, a little JavaScript for dialogs), so there is
nothing else to install or serve. Its files ship in the `wwwroot` folder beside the program.

### Browsers

Apps run in the person's own browser, so what an app can do depends on it. Helios measures what the browser can
do (WebAssembly, threads, SIMD, large memory, WebGL 2, WebGPU, controllers; Launch > Details > Status shows them)
and never guesses from the browser's name. Before an app starts, Helios compares what each of the app's builds needs
with that, and says so in plain words if none can run, with **Open it anyway** if the person wants to try.

| Browser | State |
|---|---|
| Chrome 158 (desktop) | Tried: Helios Check, Warzone 2100, Helios Big and Helios Threads run, with wasm64 and threads |
| Edge 158 (desktop) | Tried: Helios Big runs through Helios, with wasm64 |
| Firefox 161 (desktop) | The capability page runs (wasm64, a 4.6 GB heap, chunked reads); an app has not been run through Helios in it yet |
| Safari, phones and tablets | Not tested. Where a browser lacks 64-bit memory an app needs a wasm32 build, so Helios shows what each browser can do before an app starts |

"Not tested" means nobody has run Helios there, not that it fails. Threads need a secure connection (HTTPS, or `localhost`
on the Helios PC); see Security.

### What providers need

A provider is third-party software that Helios downloads when an admin asks. Each provider's description
says what it needs (the browser features, memory and disk), and Helios shows that before anything is
installed. Helios never adds antivirus exclusions itself. Helios ships no apps of your own; keep your
app folders outside the Helios folder.

### Network

- **Outbound HTTPS (port 443)** to `api.github.com`, `github.com`, and `*.githubusercontent.com`,
  and, for the Emscripten framework, `storage.googleapis.com`, used only to list and download what an admin asks for.
- **Inbound:** one TCP port of your choosing (set with `ASPNETCORE_URLS`, for example
  `http://0.0.0.0:5171`). Open it in the firewall only for the networks you trust.
- **Set up before you share.** Creating the admin account needs a one-time code that Helios writes to a file in the data folder, so a stranger who reaches the port cannot do it, but finish setup yourself before opening the port to anyone else. The package listens on `localhost` only until you change `ASPNETCORE_URLS`.
- **Built-in protections:** security headers and a Content-Security-Policy on every page, a limit of 600 requests a minute per address (`Helios__RequestsPerMinute`), and 10 sign-in attempts a minute. See [doc/security-review.md](doc/security-review.md) for what was reviewed and what is still open.
- **HTTPS is built in** (see "Using Helios from other devices" below): upload a certificate, use Let's Encrypt, or make a
  home-network certificate; redirect and HSTS; and a list of reverse proxies whose forwarded addresses Helios believes. It has
  been tested but not yet proven against Let's Encrypt itself or on a real second device, so keep Helios on a network you trust for now.

## Run the Windows package

The easiest way to run Helios on Windows is the release package, which needs nothing installed:
unzip it, double-click `Helios.exe`, and open `http://localhost:5000`. The first visit goes to
the one-time setup page. `README.txt` inside the package has the same steps. Build the package
yourself with `pwsh scripts/publish.ps1` (it recreates a `release/` folder with the ready-to-run folder, `helios-<version>-win-x64.zip`,
release notes, a START-HERE guide and checksums).

## Using Helios from other devices (HTTPS)

Over plain `http://` on your network, passwords and the sign-in cookie travel unprotected. Browsers also
give apps their fastest features (threads and shared memory, WebGPU, saving large downloads in the
browser) and read a controller only on a secure connection: `https://`, or `localhost` on the PC that
runs Helios. Ordinary keyboard input works either way. Opened any other way (for example
`http://192.168.1.20:5000` from a phone) the page loads but apps can't use those features and may not
start. To use Helios from another device or over the internet, sign in as an admin and open **Admin > Security**. It starts
with the address other devices should type (with Copy, Test, Renew now and **Check a device**), then asks one question, **How will
people reach Helios?**

- **Over the internet, with this network's public IP address (recommended).** A Let's Encrypt certificate for an IP address needs no
  domain and is trusted by every device, but lasts only about six days. Type the public IP address, forward the ports the page lists on
  your router to this PC (port 80 for Let's Encrypt's check, the secure port and the secure app ports), agree to the terms and press
  **Get certificate**. Tick the test-servers box first to check your set-up, then press **Get the real certificate**. Helios renews it by
  itself at half its life (checked at start-up and every few hours), records every renewal in the Audit log, and warns under Needs
  attention if renewing keeps failing. Devices on your own network that open the public IP address need a router that loops the
  connection back (most do). If this PC has a public IPv6 address, Helios adds it to the certificate and apps use it (see "Where apps
  open" below).
- **With my own domain name.** The same, for a domain that points at your public IP address.
- **On my home network only.** The **Home network certificate** (below), for people with no public address; each device installs its
  certificate authority once.
- **Only on this PC.** Turns automatic certificates, the redirect and HSTS off.

Helios opens the secure port (5443; `Helios:HttpsPort` changes it), the challenge port (5080, `Helios:AcmePort`; the router forwards
port 80 to it) and the secure app ports itself, with no restart, as soon as a certificate is installed. Under **Advanced** you can also
upload a certificate (a `.pfx` or `.p12` with its password, or a PEM certificate with its private key). A certificate must be in date and
name the address people use. Helios keeps its own protected copy and never shows the private key. HTTP on `localhost` always stays on,
so a bad certificate cannot lock you out. Open ports on your router or firewall only if you want to play away from home, run Helios as
a normal user, and read the privacy and security notes first.

**Check a device.** Open `/Check` (no sign-in needed) on the phone, TV or PC itself, for example `https://<your address>:5443/Check`. It
tests, in that browser, the secure connection, whether the apps' address can be reached, threads, large memory, WebGPU, storage and
controllers, and ends with "This device is ready" or one line saying what to fix.

## Behind a reverse proxy, redirect and HSTS

Everything below is on **Admin > Security** and applies as soon as you save, with no restart.

- **Home network certificate:** if you have no domain name, Helios can make a small certificate authority of its
  own and a certificate for this PC's name and addresses. You download the authority's certificate once and install
  it on each device that will play (the page lists the steps for Windows, Mac, iPhone, Android and Firefox). The
  authority is limited to local names and private addresses, so even a stolen key could not vouch for a public site.
  It renews the certificate by itself.
- **Redirect to HTTPS:** sends plain `http://` visits from other devices to the secure address. A visit to
  `localhost` on the PC itself is never redirected, so you cannot lock yourself out.
- **HSTS:** tells browsers to use only HTTPS for this address for six months. Use it only with a certificate browsers
  trust; if that certificate later expires, browsers will refuse the address until it is fixed.
- **Trusted proxies:** if Caddy, nginx or another proxy sits in front of Helios, list its address. Helios then
  believes the visitor address and HTTPS use the proxy reports, so the sign-in and request limits count each visitor
  separately. Headers from any other address are ignored. The proxy must pass the original `Host` header.
- **Proxy logs:** an app's files are requested at an address that contains a short-lived access token (`/t/<token>/...`), so a
  proxy's access log will contain those tokens. A token is only good while that person's session is open, but keep proxy logs
  short-lived or leave the app address's path out of them. Helios's own logs do not record request addresses.
- **App ports:** Helios opens the http app ports itself when it starts (5200-5219 unless changed; set `Helios:DefaultAppPorts` to a range, or `none`, to change the starting value), on the address it listens on, and skips any port something else is using. Free up 5200-5219 or change the range if another program uses them.
- **HTTPS app ports:** while a certificate is installed, Helios also opens one HTTPS port per app (6200-6219 unless changed under
  Security > App ports, or `Helios:DefaultHttpsAppPorts`) and secures it with the same certificate, so apps work over HTTPS with no
  proxy. These, the HTTPS port and the challenge port open and close as you install or remove a certificate, with no restart.
- **Where apps open:** Helios chooses by itself. Over HTTPS, when this computer has a public IPv6 address, apps use it (it is added to the
  Let's Encrypt certificate) while people sign in at the public IPv4 one; for that, let port 80, the HTTPS port and the HTTPS app ports in
  to this computer over IPv6 on the router. Otherwise each app uses the address people signed in at, on its own port; the sign-in is
  HttpOnly and tied to the browser, so an app can neither read it nor plant one. `Helios:AppHost` can still name a second host for apps.
- **App ports behind a proxy:** only if you put a proxy in front anyway: with app ports each app has its own port, so the proxy must
  listen on each port in the range and pass the `Host` header with its port. A proxy that drops the port, or serves only 443, cannot serve apps.

Caddy (gets its own certificate), with `127.0.0.1` listed as a trusted proxy:

```
play.example.com {
    reverse_proxy 127.0.0.1:5000
}
```

nginx, with `127.0.0.1` listed as a trusted proxy :

```
location / {
    proxy_pass http://127.0.0.1:5000;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

## Build and run

Build and test (any platform with the .NET 10 SDK):

```
dotnet test Helios.slnx
```

Publish and run like a server (the steps below were run on Windows; the commands are the same on Linux):

```
dotnet publish src/Helios.Host -c Release -o ./publish
```

Create a folder to run from, copy the provider manifests into it, and start the app from there:

```
mkdir helios-run
cp -r providers helios-run/providers          # PowerShell: Copy-Item -Recurse providers helios-run\providers
cd helios-run
ASPNETCORE_URLS=http://127.0.0.1:5171 dotnet ../publish/Helios.Host.dll
# PowerShell: $env:ASPNETCORE_URLS = "http://127.0.0.1:5171"; dotnet ..\publish\Helios.Host.dll
```

Helios creates a `data` folder next to where you start it. Open the address you chose (for example
`http://127.0.0.1:5171`) in a browser; the first visit goes to the one-time setup page. To check it's
running without a browser: `curl http://127.0.0.1:5171/api/health`.

### Run from source (development)

From the repository root:

```
dotnet run --project src/Helios.Host
```

This serves `http://localhost:5171` in development mode. When Helios runs from inside a source
checkout in development mode, it keeps `data/` and finds `providers/` at the repository root (it looks
for `Helios.slnx` above the build folder), so you don't need to start it from any particular folder.
Production runs are unaffected: they use the folder you launch from. Development mode only adds
detailed error pages and finds the static files. Started any other way (a built `Helios.Host.exe` run without
`ASPNETCORE_ENVIRONMENT=Development`, or from another folder), Helios uses that folder's own empty `data/`, sends you to first-time setup and shows
unstyled pages, so start it from the repository root in Development mode.

To change the address, add `-- --urls http://localhost:5200` to the command. While the app runs
from `bin`, rebuilding fails on Windows because the running program locks its files; run a copy of
the build output instead if you want to keep it running while you work.

### First run and updates

- **First run:** create the admin account on the setup page (or with `POST /api/setup`). Setup
  works once; after that the page sends visitors to sign-in. Setup needs the one-time setup code
  that Helios wrote to `setup-code.txt` in the data folder when it started with no admin (the JSON
  call sends it as `setupCode`). The code is never printed or logged, and the file can be read only
  by the account running Helios. Helios deletes it once the admin exists.
- **Upgrades:** database changes are applied automatically at start-up. Back up `data` first.
- **Passwords:** stored only as salted hashes. There is no reset by email, so the admin
  gives new users a starter password, and they choose their own at first sign-in.
- **A forgotten admin password:** stop Helios, then on the PC where it runs start it with `--recover`
  (`Helios.exe --recover`, or `dotnet run --project src/Helios.Host -- --recover` from source). Helios does not start. It gives the
  oldest admin a starter password, writes it to `recovery-password.txt` in the data folder (not to the console), ends that account's
  sessions, records it in the audit log, and exits. Start Helios, sign in with the starter password and choose a new one. There is no
  recovery page. Anyone who can run the program as the account that owns the data folder can do this, and could already replace the
  database, so keep that folder to the account that runs Helios.

### Configuration

Set these as environment variables (a double underscore stands in for the colon) or in
`appsettings.json`.

| Setting | Environment variable | Default | Meaning |
|---|---|---|---|
| URLs to listen on | `ASPNETCORE_URLS` | `http://localhost:5000` | Address and port to serve on |
| Environment | `ASPNETCORE_ENVIRONMENT` | `Production` | `Development` shows detailed error pages |
| Database file | `Helios__DatabasePath` | `data/helios.db` | SQLite file; installs, staging, and keys go beside it |
| Provider manifests | `Helios__ProvidersPath` | `providers` | Folder of `<id>/manifest.json` files |
| Compressed copies limit | `Helios__CompressedCacheMegabytes` | `4096` | Most the compressed copies in `data/compressed/` may take; the oldest go first |
| Keep warning | `Helios__KeepWarningMegabytes` | `1024` | The Library warns before an app that can keep this much on a device |
| Request limit | `Helios__RequestsPerMinute` | `600` | Most requests a minute one address may make to the portal (app files are not counted); `0` turns it off |
| Sign-in limit | `Helios__SignInsPerMinute` | `10` | Most sign-in and password attempts a minute one address may make. Raise it only if many people sign in from behind one address |

**Memory.** Helios is set up to use little: it runs the .NET workstation garbage collector with background collections and a conserving heap (in `Helios.Host.runtimeconfig.json`, from `Helios.Host.csproj`), which measured about 50 MB of private memory in use after some traffic, where the web template's default server collector used 77 to 85 MB, with the same speed for ten people playing at once. A host with many players and plenty of memory can switch back with the environment variable `DOTNET_gcServer=1` (and `DOTNET_GCConserveMemory=0`); nothing else needs to change.

Relative paths are relative to the folder you start Helios from. The app's own files (`wwwroot`,
`appsettings.json`, `LEGAL.md`) are always found beside the program, wherever you start it.

### What's in the data folder, and backups

```
data/
  helios.db           users, accepted legal versions, apps and their statements, categories, installed
                      provider versions, and the audit log
  helios.db-wal/-shm  SQLite working files while Helios runs
  providers/<id>/<version>/   installed providers and frameworks (Emscripten)
  builds/<id>/        Build from source: the exact source and the built bundle
  apps/<id>/          apps the Catalog downloaded (the app runs from this folder)
  staging/            downloads waiting for approval (cleared at start-up)
  compressed/         checked Brotli and gzip copies of apps' files (safe to delete; made again as needed)
  downloads.json      the admin's switch for keeping downloads in browsers
  keys/               keys that sign session cookies, so sign-ins survive a restart
  certs/              the HTTPS certificate Helios saved, if any
  logs/               one text file a day of warnings, errors and major events (kept 30 days)
```

Back up `data/` (at least `helios.db` and `keys/`) by copying it while Helios is stopped. An admin can
also download a backup zip (a consistent copy of the database, without the sign-in keys, providers, or
app files) from the Admin Overview page. Keep this
folder out of version control and out of any shared location; it holds password hashes and the
session keys. On Windows the keys are encrypted for the account running Helios, so restore them under
the same account. On Linux they are plain files: make the folder readable only by the Helios user.

## Contributing

Contributions are welcome through **pull requests** on GitHub. By opening a pull request you agree that your contribution is
licensed under the same license as the project (the [Business Source License 1.1](LICENSE), which becomes Apache-2.0 on the Change Date).
Please keep to these rules:

- Do not add games, firmware, BIOS images, keys, decrypted assets, or other copyrighted
  material.
- Do not add tooling that circumvents copy protection or obtains content you have no right to.
- Make sure you can explain and maintain anything you submit, including AI-assisted changes.
- Add a line to [CHANGELOG.md](CHANGELOG.md) for anything a user or admin would notice, and keep
  [doc/plan.md](doc/plan.md) up to date in the same commit. If it changes what a person sees or can do, change its section of the Help page
  (`src/Helios.Host/Pages/Help.cshtml` and its design, `doc/design/help.html`) in the same commit.

## Contact and takedown requests

Concerns, takedown requests, and legal questions: contact the maintainer at
<https://github.com/ramseur>. See section 9 of [LEGAL.md](LEGAL.md).

## License

Helios is licensed under the [Business Source License 1.1](LICENSE) (see also [NOTICE](NOTICE)).
You may read, copy, modify and run it, including in production for yourself, your household, your
organization and the people you give accounts to. You may **not** make Commercial Use of it: selling it
or code from it, including it in something you sell, or offering it to others as a paid service, which includes charging the
people who use it (for accounts, access or subscriptions). That
needs a commercial license; contact the maintainer (see above). On **2030-12-03** this version
becomes available under the Apache License, Version 2.0. Source files carry an
`SPDX-License-Identifier: BUSL-1.1` header. This is source-available, not open source, until then.
Providers and the apps Helios serves keep their own licenses, which apply only to them: Helios includes none of a provider's code, and all of Helios is under the license above.

Helios is not affiliated with, endorsed by, or sponsored by any console manufacturer, game
publisher, or emulator project.
