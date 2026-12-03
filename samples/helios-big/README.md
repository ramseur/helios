# Helios Big

Our own example for big games: a small C program built as **wasm32 and wasm64 (Memory64)**, a **3 GB generated data file** listed in 16 MB chunks, and a page that times both builds and reads
the file through `samples/helios-cache/helios-cache.js`, checking every byte it reads. Results from one run are in `doc/large-apps.md`, section 6.

- `src/main.c` (CC0): the same file built twice. Integer and memory-bound loops, a buffer in the module's memory, a check of file bytes against the pattern that generated them, and a large-allocation test.
- `web/index.html` (CC0): the page. It starts by itself when opened: the first launch reads from Helios (cold); a later launch finds what the first kept in the browser (warm). The buttons run it again,
  forgetting the kept files or using them. Results appear in the page and in Helios's Details panel under the app (the App tab).
- `tools/make-data.cs` (CC0): writes the data file (byte at offset *o* is a fixed function of *o*, the same one `main.c` checks against).
- `NOTICE.txt`: license notice (the Emscripten runtime is MIT/NCSA).

## Build it

Needs an installed Emscripten (**Manage Library > Providers** installs one, or run the install test with `HELIOS_FRAMEWORK_TEST_FOLDER='C:\hx'` and `HELIOS_FRAMEWORK_KEEP=1`) and the .NET SDK:

```
pwsh scripts/make-sample-big.ps1 -Framework C:\hx\emscripten\<version>     # about 3 GB of disk; the first wasm64 build also compiles Emscripten's wasm64 libraries (minutes)
```

The bundle is written to `artifacts/samples/helios-big` (ignored by git). Add that folder under **Manage Library > Add an app**; checking 3 GB takes seconds and shows progress. Its memory test asks for 4.5 GB
(past the 4 GB wasm32 limit), so keep a few GB of RAM free. Needs a browser with Memory64 (Chrome 133 or newer); without it the page runs wasm32 only and says so.
