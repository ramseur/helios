Helios
======

Helios lets you play apps and games you own, from a browser, on hardware you control.
It includes no games, firmware, or keys: you bring your own.

To run it
---------
1. Unzip this folder somewhere you can keep it. Helios stores its data (accounts, settings,
   downloaded providers) in a "data" folder next to Helios.exe.
2. Double-click Helios.exe. A console window opens; leave it open while Helios runs.
3. Open http://localhost:5000 in a browser. The first visit goes to the setup page: it asks for the
   one-time code in "setup-code.txt" in the data folder, then you create the admin account and
   accept the Legal Notice.
4. In Admin > Manage Library > Catalog, press Add beside Helios Check to try it, or press Add beside any
   app Helios can fetch. To add an app you already have, use Manage Library > Apps > Add an app.

About running apps
------------------
Apps run in your browser, on your own computer: Helios serves their files and nothing is streamed.
Apps that carry their own WebAssembly build open today; see README.md for what is and is not built.

If port 5000 is already in use, run it from a terminal instead:
    Helios.exe --urls http://localhost:5290

To stop Helios, close the console window.

Before you run it
-----------------
* Read LEGAL.md (also shown inside Helios). You must own what you run through it.
* Providers are separate projects with their own licenses; Helios downloads them only from
  where an admin points it, and only when asked.
* Some antivirus software flags unsigned downloads. That is up to you and your antivirus.

Checking this download
----------------------
SHA256SUMS lists a checksum for each file. Compare it with the checksum published with the
release you downloaded.

More: https://github.com/ramseur  (contact for concerns and takedown requests)
Licensed under the Business Source License 1.1 (becomes Apache-2.0 on 2030-12-03). See LICENSE and NOTICE.
