# Helios Threads

A small test app for Helios: one C program with threads (pthreads), built as **wasm64** (Memory64) and as **wasm32**. The page measures what extra threads give (speed-up on integer work),
whether threads and the page see the same memory (a 64 MB buffer written by threads and checked by the page and by other threads), whether shared counters lose updates, and whether a
4.5 GB heap works with four threads allocating at the same time. It also records frames, to show that the page stays free while threads run.

Everything is CC0 (see `NOTICE.txt`). Build it with `scripts/make-sample-threads.ps1 -Framework <an installed Emscripten>`; the bundle goes to `artifacts/samples/helios-threads` (not kept in git).
Results are in `doc/large-apps.md`.

Threads need the page to be cross-origin isolated. Helios sends the headers and the launch frame permission for that on the app's own address, so an app needs to do nothing except build with `-pthread`.
