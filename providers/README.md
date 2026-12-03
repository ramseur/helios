# Provider descriptions

Each folder here holds a `manifest.json` that describes one provider Helios offers as a **staff choice**:
its name, license, where its releases come from, and what it needs. Only this small description ships with
Helios; the provider itself is downloaded when an admin asks.

A provider has a **role**: `engine` (the default; it runs apps and appears in an app's Runs with list) or
`framework` (it builds apps and supplies libraries and an SDK that engines use, and it never appears there). WebAssembly is built into Helios and has no folder here.

- `emscripten/`: the framework Build from source uses. Its description carries the pinned installer and archives with their SHA-256 for each platform with checked downloads (Windows so far); Helios downloads
  and checks them itself before the installer runs (`doc/plan.md`, "Emscripten is a staff provider").
