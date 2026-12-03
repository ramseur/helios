# Legal Notice

**Please read this before using Helios.** By installing, running, signing in to, or contributing to
Helios you acknowledge and agree to the terms below.

> This document is a project notice, not legal advice. It has not yet been reviewed by counsel.
> If you are unsure whether your use is lawful where you live, consult a qualified lawyer.

## 1. What Helios is

Helios is a web portal. People sign in to it and run apps in their own web browser. The software
that runs them is a "provider", for now WebAssembly: third-party software that Helios manages. An app
may instead carry its own WebAssembly build in its folder. Helios does not write, sell or license
providers or apps, and it does not run them on the server. It checks that you are signed in, records what
you state about owning or licensing each app, and delivers the build and the files of the app you open to
your browser. (Building an app from source on your host, when that is available, is a separate step an
admin starts; see section 8.)

## 2. What Helios does not include

Helios and its repository do **not** contain, host, distribute, or link to:

- providers' code, or apps, games, ROMs, disc images, or other app data belonging to anyone else;
- console firmware, BIOS images, system software, or encryption keys;
- proprietary assets belonging to any manufacturer or publisher;
- tools for obtaining any of the above from sources you do not have the right to use.

Helios does not download your apps, and it does not bypass, remove, or defeat copy protection,
license checks, or access controls. Contributions that do any of these things will not be accepted.

Helios installs a provider only when an admin chooses it, from the project's own release page or from a
download link the admin gives. Some providers are pre-configured as "staff choices"; they are still
downloaded only when an admin asks. A provider runs separately from Helios and is never linked into it.
Helios does not run emulators or other native programs; a provider is supported only as a WebAssembly
build.

## 3. Your requirements as a user

To run an app through Helios you must:

1. **Own a valid license or copy** of every app you open, or be otherwise entitled to use it (for
   example under an open-source or free license that covers your use), and respect the license of the
   provider that runs it.
2. **State, when Helios asks, that you own or license the app.** Helios asks before you first open
   each app and records your statement.
3. **Own or be entitled to any system the app is made to stand in for**, where the law or the app's
   license terms require it, and supply only files you are legally entitled to use.
4. **Comply with the law** of your jurisdiction and with the license and terms of every app and
   service you use. Rules about backups, circumventing technical protection measures, and emulation
   differ from country to country, and you are responsible for knowing and following them.
5. **Not use Helios for piracy**, including copying, sharing, redistributing, or reselling apps or
   their files, or giving a person access who does not own or license the app.
6. **Not take an app's files out of Helios** to share them. Your browser receives them so the app can
   run. That does not give you the right to copy or pass them on, except as the app's own license allows
   (for example, source code you are offered under an open-source license).

## 4. Ownership cannot be verified

Helios has no practical way to confirm that you own or license an app. It relies on your honest
statement. During setup, and at each person's first sign-in, you tick a box confirming that you have
read and agree to this notice. Before you run each app, you confirm that you own or license it. These
records are stored on the host you sign in to. They record **what you stated**; they are not proof of
ownership, and Helios never shows them as verified. An admin can revoke your statement for an app.

Once an app's files reach your browser, Helios cannot stop them being copied. Helios is not a
copy-protection system and does not claim to be one.

## 5. Responsibility and liability

**You are solely responsible for your use of Helios**, including the apps you run, what you state
about them, and, if you operate a host, the apps you add or build and who you allow to access it.

To the fullest extent permitted by law, the Helios authors and contributors are not responsible
or liable for how you use the software, for any app or content added to it, or for any claim, loss,
or damage arising from your use or misuse of it. You agree to use Helios only in ways that are
lawful where you are.

The software is provided "as is", without warranty of any kind. See the project license for the
full warranty disclaimer and limitation of liability.

## 6. Third-party providers, apps and trademarks

- Providers and apps are separate works with their own authors, licenses, and terms. Helios does not
  own, control, or vouch for them. Read a provider's license and notices before it is installed or an
  app's own build is approved; Helios shows them to the admin who does it, and doing it is their choice.
- Helios includes none of a provider's code. It downloads the provider's published release as is and
  runs or serves it as a separate work. A provider's license applies to that release for its own use;
  all of Helios's own code is under Helios's license, whatever providers are installed.
- A provider's or app's license continues to apply to it. Where a license requires the source or
  notices to be offered with it (for example the GPL), the host shows where they are.
- **The license notice standard.** An app's package states its license, links to the license terms and to the
  exact source it came from, and carries a notices file that names its components and includes each license's
  text. Helios checks that these are present and shows them to everyone who opens the app, so the license is clear
  to all. A package that lacks them is flagged to the admin, who may still add it, on their own responsibility.
- **What an app can see and keep.** An app runs in your browser, in its own frame at a separate address. It cannot see your Helios
  sign-in or any other Helios page, and it gets your keyboard, mouse and controller only while it is in front (Helios gives apps no
  camera or microphone today). Whatever an app saves is kept **by your browser, not by Helios and not under your Helios account**:
  everyone who uses the same browser profile on the same device shares an app's saves, so give each person their own browser profile
  or device. Unless an admin has given each app its own port (Admin > Security > App ports), all the apps on a host share one browser
  address and **can read and change each other's saves**; even with ports, cookies that an app sets can be seen by other apps on the
  same host. Only add apps you trust.
- Product, console and game names, logos, and trademarks belong to their respective owners. Helios
  is not affiliated with, endorsed by, or sponsored by any app publisher, console manufacturer, or
  emulator project.

## 7. Operators, and no public service

**If you run a Helios host** you are responsible for it. Before you install a provider or add an app
you must hold the right to host it and to serve it to the people who use your host, and Helios asks
you to state this when you add each app. Only give accounts to people you know and are entitled to serve,
require each of them to accept this notice, and remove anyone who has not or who does not own or license
what they run.

**Having an account does not give anyone the right to run an app they do not own or license.**
Each person needs their own account and must accept this notice for themselves (Helios asks the
first time they sign in, and again whenever this notice changes).

Helios is software for you to host. This notice does not permit you to use it to rent, sell, or
offer access to other people's apps to the public or to anyone who is not entitled to them.
Whether and how to charge for access to your own or licensed apps is your business and your legal
responsibility, subject to the license of Helios itself and of each app.

## 8. Apps you build from source

If your host can build apps from source (a feature that is coming), these terms apply to everything you
build with it. To "build" means to compile a project to WebAssembly on your host.

1. **Build only what you may.** Build and serve only projects that you own or are licensed to build and
   serve, including the source of a game you own. Do not build a project to remove copy protection, to
   extract or publish content you have no right to, or to get around a license.
2. **The built program keeps its license.** Whatever license the project has applies to the program you
   build; Helios does not change it. You are responsible for following it, including the duties that apply
   when a program is given to other people. Letting the people on your host run a program in their browser
   is giving it to them.
3. **License and source are shown to everyone who can open the app, for every build, whatever its
   license.** Helios keeps the exact source it built (the archive, the commit and the build recipe) and shows
   each person who opens the app its license, a link to that source, and the notices the build needs,
   including those of the compiler's runtime libraries. This is so the license is clear to all. It helps you
   meet a license's duty to offer source; it does not replace your duties, which depend on the license
   and on where you are.
4. **No license found.** Helios looks for a license in the project. If it finds none, it shows you a warning
   before saving. You may still save the build, but by doing so you state that you have the right to build and
   serve the project. A project with no license is, in most places, not free for others to copy or share:
   continue only if you own it or have the owner's permission.
5. **What the build pulls in.** A build may fetch other projects (dependencies). Each keeps its own license,
   Helios lists what it found, and you are responsible for them too.
6. **Builds are isolated, not guaranteed safe.** A build runs in its own folder on your host with limits on
   time, memory and size. That limits mess; it is **not a security guarantee**. Build scripts run with the
   permissions of the account Helios runs as, so build only projects whose source you trust, and run Helios
   as a normal user.
7. **Helios's own code is unaffected.** Helios does not copy a project's code into itself and serves a built
   app as it was built. The program you build is a separate work from Helios, and its license does not apply
   to Helios.

## 9. Reporting concerns and takedowns

If you believe something in this repository, or an app delivered by a host, infringes your rights or
should be removed, open an issue or contact the maintainers at the address in the repository's
`README.md`. Include enough detail to identify the material and your claim. We will review
reports promptly and remove material from this repository where appropriate. Claims about an app on
a particular host must also be sent to that host's operator, who controls what it serves.

## 10. Changes

This notice may change. Material changes will be recorded in the repository history and you will be
asked to re-acknowledge them in the application.

---

*Last updated: 2026-11-23*
