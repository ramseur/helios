# Helios Check

A small test app for Helios. It is an ordinary C program built to WebAssembly with Emscripten, through Helios's own
**Build from source**, and it shows whether a browser and a Helios host can run apps well:

- a picture drawn by the compiled C code, taking the whole window;
- one slim row of controls under it: buttons that take and give back memory, and a short speed benchmark.

**It is an ordinary app.** Everything it knows is reported to Helios through the app messages (`doc/bundles.md`) and shown in the
Details panel under the app, on the **App** tab: frames per second, memory, whether the page is cross-origin isolated, the keys held and the
last key, the mouse position, buttons, wheel and mouse look, controllers, and the last memory and benchmark results. What the browser can do
(secure context and whether the connection is encrypted, threads, SIMD, large memory, WebGL 2, WebGPU, controllers) is measured by Helios itself
on the **Status** tab, for every app.

It uses no camera, no microphone and no network. Its source is CC0 (see `NOTICE.txt`).

## Build it

With Emscripten installed under **Manage Library > Providers**, open **Manage Library > Build from source** and give it this
folder (`samples/helios-check`). Or let Helios do it for you: a built copy ships in `dist/` and the Apps page offers
**Add the Helios Check test app**.

## Rebuild `dist/`

`dist/` is the built bundle that ships with Helios. To refresh it after changing the source:

```
$env:HELIOS_FRAMEWORK_TEST_FOLDER = 'C:\hx'      # a short, empty folder; about 3 GB is used and then deleted
$env:HELIOS_CHECK_DIST = "$PWD\samples\helios-check\dist"
dotnet test tests/Helios.Tests.Samples --filter Emscripten
```
