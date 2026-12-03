// SPDX-License-Identifier: BUSL-1.1
// helios-cache.js: keeps the pieces of a big file in the browser so a game does not download them again every time it is opened.
//
// Why an app needs this: Helios gives every launch a new address (/t/<token>/...), so the browser's ordinary HTTP cache never recognises a file it has seen before.
// This helper stores fixed-size blocks of a file in the browser instead, under the file's path and its ETag, so they are found again on the next launch, and are thrown away
// by themselves if an admin approves a new build of the app (the ETag changes). Nothing leaves the browser.
//
// Where the blocks are kept (options.storage): by default the Origin Private File System (OPFS), read and written in a small worker with synchronous access handles, as a few big
// files of up to 256 MB that are filled in the order blocks arrive (so what is kept is only what was fetched, however scattered the reads) and a small table of where each block is;
// it reads exactly the bytes asked for straight from disk (measured 3 to 4 times faster than the Cache API for
// whole blocks and 40 to 90 times faster for small reads, in Chrome, Edge and Firefox). Where the browser has no OPFS worker support, or anything about it fails (another tab has the
// files open, the disk is full), the Cache API is used, as before.
//
// Copy this file into your bundle's app/ folder (and list it in build.json; Helios.Pack does that), then:
//
//   import { HeliosCache } from './helios-cache.js';
//   const cache = new HeliosCache();
//   const bytes = await cache.read('data/world.pak', 5_000_000_000, 65536);   // a Uint8Array of exactly those bytes
//   cache.prefetch('data/world.pak', 5_000_000_000, 64 * 1024 * 1024);         // warm what will be needed soon; does not wait
//   cache.booted();                                                            // tell it the app has reached its first screen (see "Starting faster" below)
//
// Starting faster: the first seconds of a big game read many pieces of its data one after another, and each read waits for the one before. So the helper remembers which blocks the
// app read while it started (until you call booted(), or 90 seconds, or 1 GB) and, the next time the app opens, fetches those blocks in parallel straight away, before the app asks
// for them. It starts doing this when the helper is made, so make it early. The list is kept in this browser (localStorage, key "helios-boot") and goes with the Launch page's Clear
// button. The first time, on a new player's browser, there is nothing to replay unless you ship a list: run the app once, call JSON.stringify(cache.exportBoot()) in the console,
// and save the text as boot.json next to the page (any file in your app's folder is part of the build, so Helios.Pack lists it as it lists the rest). The helper reads that
// file too. Options: boot (true), bootLimit (bytes to fetch ahead, 1 GB), bootSeconds (90). Nothing is fetched ahead when an admin has switched keeping downloads off.
//
// Paths are relative to the page. See doc/large-apps.md.

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------
// The OPFS worker. It runs in its own thread (created from this function's text, so there is no second file to ship) and owns the files: a file's blocks live in
// <name>.0, <name>.1, ... (256 MB each), packed one after another in the order they arrive (slot 0, slot 1, ...), not at their place in the big file, so the files grow only by
// what is really fetched. <name>.map is the table: four bytes per block of the big file (little-endian), 0 when the block is not kept, else its slot number plus one.
// A block is entered in the table only after its bytes have been flushed to disk, so a crash can lose a block (it is fetched again) but never leave an entry for a block
// that is not there. The directory is "helios-cache"; the Launch
// page's Clear button empties it (it asks this worker to let go of the files first, over a BroadcastChannel).
function workerMain() {
  const SEG = 256 * 1024 * 1024, MAX_OPEN = 24;
  const files = new Map();    // name -> { slots, next, count, blockSize, size, pending, timer }: slots[i] is block i's slot plus one (0 = not kept), next is the next free slot
  const open = new Map();     // file name -> { handle, used }
  let dir = null, tick = 0;

  async function root() { return dir ??= await (await navigator.storage.getDirectory()).getDirectoryHandle('helios-cache', { create: true }); }

  // The handle for a file, opened once even when several writes ask for it at the same moment (a second open of a file that is already open is refused).
  async function handleFor(fileName) {
    let h = open.get(fileName);
    if (!h) {
      const ready = [...open.entries()].filter(([, o]) => o.handle);
      if (ready.length >= MAX_OPEN) { // Firefox is slow to open files, so a few are kept open; the least recently used one makes room
        const [oldName, old] = ready.sort((x, y) => x[1].used - y[1].used)[0];
        old.handle.flush(); old.handle.close(); open.delete(oldName);
      }
      h = { handle: null, used: 0 };
      h.ready = (async () => { const file = await (await root()).getFileHandle(fileName, { create: true }); h.handle = await file.createSyncAccessHandle(); })();
      open.set(fileName, h);
    }
    try { await h.ready; } catch (e) { if (open.get(fileName) === h) open.delete(fileName); throw e; }
    h.used = ++tick;
    return h.handle;
  }

  // Reads or writes bytes at a position in the file as a whole, split across its 256 MB pieces.
  async function io(name, position, bytes, write) {
    let done = 0;
    while (done < bytes.length) {
      const at = position + done, seg = Math.floor(at / SEG), within = at - seg * SEG;
      const n = Math.min(bytes.length - done, SEG - within);
      const handle = await handleFor(name + '.' + seg);
      const view = bytes.subarray(done, done + n);
      if (write) handle.write(view, { at: within });
      else if (handle.read(view, { at: within }) !== n) throw new Error('short read');
      done += n;
    }
  }

  function state(name) {
    const s = files.get(name);
    if (!s) { const e = new Error('not open'); e.code = 'notopen'; throw e; }
    return s;
  }

  const kept = (slots) => { let n = 0; for (let i = 0; i < slots.length; i++) if (slots[i]) n++; return n; };

  async function openFile({ name, prefix, size, blockSize }) {
    const known = files.get(name);
    if (known) return { present: kept(known.slots), count: known.count };   // opened already (a second HeliosCache on the page)
    const d = await root();
    for await (const [entry] of d.entries()) // files of an older build of the same file are no longer wanted
      if (entry.startsWith(prefix) && !entry.startsWith(name + '.')) { try { await d.removeEntry(entry); } catch { /* in use */ } }
    const count = Math.ceil(size / blockSize), slots = new Uint32Array(count);
    const mapFile = await handleFor(name + '.map');
    if (mapFile.getSize() === count * 4) {
      const raw = new Uint8Array(count * 4), view = new DataView(raw.buffer);
      mapFile.read(raw, { at: 0 });
      for (let i = 0; i < count; i++) slots[i] = view.getUint32(i * 4, true);
    } else { mapFile.truncate(0); mapFile.write(new Uint8Array(count * 4), { at: 0 }); }
    // A block counts only if its bytes are really in the file; the next free slot is after the highest one used.
    const sizes = new Map();
    let next = 0;
    for (let i = 0; i < count; i++) {
      if (!slots[i]) continue;
      const slot = slots[i] - 1, last = slot * blockSize + Math.min(blockSize, size - i * blockSize) - 1, seg = Math.floor(last / SEG);
      if (!sizes.has(seg)) sizes.set(seg, (await handleFor(name + '.' + seg)).getSize());
      if (sizes.get(seg) <= last - seg * SEG) slots[i] = 0;
      else next = Math.max(next, slots[i]);
    }
    files.set(name, { slots, next, count, blockSize, size, pending: [], timer: null });
    return { present: kept(slots), count };
  }

  // Data first, then the table: a block is entered only once its bytes are on disk.
  async function flush(name) {
    const s = files.get(name);
    if (!s || s.pending.length === 0) return;
    const batch = s.pending.splice(0);
    for (const [fileName, h] of open) if (h.handle && fileName.startsWith(name + '.') && fileName !== name + '.map') h.handle.flush();
    const mapFile = await handleFor(name + '.map'), entry = new Uint8Array(4), view = new DataView(entry.buffer);
    for (const i of batch) { view.setUint32(0, s.slots[i], true); mapFile.write(entry, { at: i * 4 }); }
    mapFile.flush();
  }

  async function write({ name, index, buf }) {
    const s = state(name), bytes = new Uint8Array(buf);
    if (bytes.length !== Math.min(s.blockSize, s.size - index * s.blockSize)) throw new Error('wrong size');
    if (s.slots[index]) return;                                   // kept already
    const slot = s.next++;                                        // the next free place: blocks are packed in the order they arrive
    await io(name, slot * s.blockSize, bytes, true);
    s.slots[index] = slot + 1; s.pending.push(index);
    if (s.pending.length >= 16) await flush(name);
    else if (!s.timer) s.timer = setTimeout(() => { s.timer = null; flush(name).catch(() => {}); }, 1500);
  }

  // Reads a range of the big file: block by block, each from its own slot.
  async function read({ name, start, length }) {
    const s = state(name), bytes = new Uint8Array(length);
    for (let done = 0; done < length;) {
      const at = start + done, i = Math.floor(at / s.blockSize), within = at - i * s.blockSize;
      if (!s.slots[i]) throw new Error('block not kept');
      const n = Math.min(length - done, Math.min(s.blockSize, s.size - i * s.blockSize) - within);
      await io(name, (s.slots[i] - 1) * s.blockSize + within, bytes.subarray(done, done + n), false);
      done += n;
    }
    return bytes;
  }

  // Lets go of every file (and forgets what it knew), so the directory can be emptied. The next call opens what it needs again.
  async function release() {
    for (const name of [...files.keys()]) { const s = files.get(name); if (s.timer) clearTimeout(s.timer); await flush(name); }
    for (const [, h] of open) { try { await h.ready; h.handle.flush(); h.handle.close(); } catch { /* already closed */ } }
    open.clear(); files.clear();
    dir = null; // the folder may be about to be removed; the next call asks for it again (and makes it if it is gone)
  }

  async function drop({ prefix }) {
    for (const name of [...files.keys()]) if (name.startsWith(prefix)) files.delete(name);
    for (const [fileName, h] of [...open]) if (fileName.startsWith(prefix)) { try { await h.ready; h.handle.close(); } catch { /* already closed */ } open.delete(fileName); }
    const d = await root();
    for await (const [entry] of d.entries()) if (entry.startsWith(prefix)) { try { await d.removeEntry(entry); } catch { /* in use */ } }
  }

  const ops = {
    ping: async () => ({}),
    open: async (m) => openFile(m),
    missing: async ({ name, indexes }) => { const s = state(name); return indexes.filter((i) => !s.slots[i]); },
    write: async (m) => { await write(m); return {}; },
    flush: async ({ name }) => { await flush(name); return {}; },
    read: async (m) => ({ bytes: await read(m) }),
    drop: async (m) => { await drop(m); return {}; },
    release: async () => { await release(); return {}; },
  };

  onmessage = async (e) => {
    const { id, op } = e.data;
    try {
      const result = await ops[op](e.data);
      postMessage({ id, result }, result.bytes ? [result.bytes.buffer] : []);
    } catch (err) { postMessage({ id, error: String(err.message || err), code: err.code || null }); }
  };

  // The Launch page's Clear button (the script Helios adds to the app's page) asks every worker like this one to let go before it removes the directory.
  const channel = new BroadcastChannel('helios-cache-release');
  channel.onmessage = async (e) => { if (e.data === 'release') { try { await release(); } finally { channel.postMessage('released'); } } };
}

// The page's side of the worker: one worker for the whole page (the files are locked while a worker has them open), and calls that return when it has answered.
class OpfsClient {
  static supported() {
    // createSyncAccessHandle exists only inside a worker, so it cannot be looked for here; a worker that cannot use it fails its first call, and the Cache API takes over.
    return typeof Worker === 'function' && typeof Blob === 'function' && !!globalThis.navigator?.storage?.getDirectory && !!globalThis.crypto?.subtle && typeof BroadcastChannel === 'function';
  }

  constructor() {
    this._next = 0;
    this._waiting = new Map();
    const url = URL.createObjectURL(new Blob([`(${workerMain.toString()})()`], { type: 'text/javascript' }));
    this._worker = new Worker(url);
    URL.revokeObjectURL(url);
    this._worker.onmessage = (e) => {
      const w = this._waiting.get(e.data.id);
      if (!w) return;
      this._waiting.delete(e.data.id);
      if (e.data.error !== undefined) w.reject(Object.assign(new Error(e.data.error), { code: e.data.code, fromWorker: true }));
      else w.resolve(e.data.result);
    };
    this._worker.onerror = (e) => { for (const w of this._waiting.values()) w.reject(Object.assign(new Error(e.message || 'the worker failed'), { fromWorker: true })); this._waiting.clear(); };
  }

  call(op, message = {}, transfer = []) {
    return new Promise((resolve, reject) => {
      const id = ++this._next;
      this._waiting.set(id, { resolve, reject });
      this._worker.postMessage({ ...message, id, op }, transfer);
    });
  }
}

async function digest(text) {
  const bytes = new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text)));
  return Array.from(bytes.subarray(0, 8), (b) => b.toString(16).padStart(2, '0')).join('');
}

export class HeliosCache {
  static _client = null; // the one worker of this page

  /**
   * @param {object} [options]
   * @param {string} [options.name]       the Cache API store to use (when the Cache API is what keeps the blocks)
   * @param {number} [options.blockSize]  bytes per stored block (default 4 MB). Bigger means fewer requests; smaller means less wasted download for small reads.
   * @param {number} [options.parallel]   how many blocks to fetch at once (default 6, which is what a browser allows per address over plain HTTP)
   * @param {boolean} [options.compress]  ask Helios for each block as an answer of its own, compressed when that makes it smaller (default true). The browser unpacks it, so
   *                                      what you read is the same bytes. Needs a block size from 64 KB to 32 MB; a host that does not offer it is detected and range requests are used.
   * @param {boolean} [options.boot]     remember what the app reads while it starts and fetch it ahead next time (default true). See "Starting faster" above.
   * @param {number} [options.bootLimit]  the most to fetch ahead and to record, in bytes (default 1 GB)
   * @param {number} [options.bootSeconds] how long after this helper is made reads count as starting up, when booted() is not called (default 90)
   * @param {number} [options.minRoom]    stop keeping blocks (and fetching ahead) when the browser says less than this many bytes are left for this address, plus what the blocks
   *                                      would take (default 256 MB). Reads still work: what is not kept is fetched each time. The Launch page is told, so it can say so.
   * @param {'auto'|'opfs'|'cache'} [options.storage] where blocks are kept: "auto" (default) is the Origin Private File System where the browser can, else the Cache API;
   *                                      "cache" always uses the Cache API; "opfs" does not fall back to it (reads fail instead).
   */
  constructor({ name = 'helios-files', blockSize = 4 * 1024 * 1024, parallel = 6, compress = true, storage = 'auto', boot = true, bootLimit = 1024 * 1024 * 1024, bootSeconds = 90, minRoom = 256 * 1024 * 1024 } = {}) {
    this.name = name;
    this.blockSize = blockSize;
    this.parallel = parallel;
    this.compress = compress && blockSize >= 64 * 1024 && blockSize <= 32 * 1024 * 1024;
    this.storage = storage;
    this._files = new Map();     // path -> Promise<{ url, etag, size }>
    this._inflight = new Map();  // key -> Promise<ArrayBuffer>
    this._cache = null;
    this._opfsBroken = false;
    this.opfsError = null;       // why the OPFS way was given up, if it was
    this._opened = new Map();    // path -> Promise<{ name }> once the OPFS files for it are open
    this.boot = boot;
    this.bootLimit = bootLimit;
    this.minRoom = minRoom;
    this._roomAt = 0; this._roomLeft = Infinity; this._toldLow = false;
    this._starting = boot && !globalThis.__heliosKeepOff;   // true while reads are being written down
    this._seen = new Map();      // path -> { list: [block, ...] in the order first read, set }
    this._bootBytes = 0;
    if (this._starting) {
      this._bootTimer = setTimeout(() => this.booted(), bootSeconds * 1000);
      setTimeout(() => this._replay(), 0);                  // fetch ahead what the last run (or the shipped boot.json) says will be needed
    }
  }

  async _store() { return this._cache ??= await caches.open(this.name); }

  // Tells the Launch page (the frame's parent) something about how starting is going: plain numbers, nothing the app reads or writes. Only a help.
  _tell(message) {
    try { if (window.parent && window.parent !== window) window.parent.postMessage({ helios: 1, ...message }, '*'); } catch { /* only a help */ }
  }

  // How much room the browser says is left for this address (its own estimate, asked at most every 5 seconds), or Infinity when it will not say.
  async _room() {
    const now = Date.now();
    if (now - this._roomAt < 5000) return this._roomLeft;
    this._roomAt = now;
    try {
      const e = await navigator.storage.estimate();
      this._roomLeft = e && e.quota > 0 ? Math.max(0, e.quota - (e.usage || 0)) : Infinity;
    } catch { this._roomLeft = Infinity; }
    return this._roomLeft;
  }

  // True when keeping `extra` more bytes would leave less than minRoom: nothing more is kept then, and the Launch page is told (once).
  async _tight(extra = 0) {
    if (!(this.minRoom > 0)) return false;
    const room = await this._room();
    const tight = room < this.minRoom + extra;
    if (tight && !this._toldLow) { this._toldLow = true; this._tell({ type: 'low-room', room: Number.isFinite(room) ? room : 0 }); }
    return tight;
  }

  // The worker, or null when the blocks are to be kept with the Cache API (or not at all, when an admin has switched keeping off).
  _opfs() {
    if (globalThis.__heliosKeepOff || this.storage === 'cache' || this._opfsBroken || !OpfsClient.supported()) return null;
    try { return HeliosCache._client ??= new OpfsClient(); } catch { this._opfsBroken = true; return null; }
  }

  // Size and ETag of a file, asked once per page with a one-byte range request.
  _info(path) {
    if (!this._files.has(path)) {
      const asked = (async () => {
        const url = new URL(path, document.baseURI).href;
        const response = await fetch(url, { headers: { Range: 'bytes=0-0' }, cache: 'no-store' });
        if (response.status !== 206) throw new Error(`${path}: the server did not answer a range request (${response.status})`);
        const total = Number((response.headers.get('Content-Range') || '').split('/')[1]);
        const etag = response.headers.get('ETag') || '';
        if (!Number.isFinite(total) || total <= 0 || !etag) throw new Error(`${path}: no size or ETag to key the cache on`);
        await response.arrayBuffer();
        await this._dropStale(path, etag);
        return { url, etag, size: total };
      })();
      asked.catch(() => this._files.delete(path)); // a failed ask is tried again next time
      this._files.set(path, asked);
    }
    return this._files.get(path);
  }

  _prefix(path) { return `https://helios-cache.invalid/${encodeURIComponent(path)}/`; }
  _key(path, etag, block) { return `${this._prefix(path)}${encodeURIComponent(etag)}/${block}`; }

  // Blocks stored for an older build of the same file are no longer wanted.
  async _dropStale(path, etag) {
    if (globalThis.__heliosKeepOff || this.storage === 'opfs' || this._opfs()) return;   // with OPFS the files of an older build are removed when the new ones are opened
    const cache = await this._store();
    const prefix = this._prefix(path);
    const keep = `${prefix}${encodeURIComponent(etag)}/`;
    for (const request of await cache.keys()) if (request.url.startsWith(prefix) && !request.url.startsWith(keep)) await cache.delete(request);
  }

  // One block from Helios, whole: compressed in transit when that is smaller (the browser unpacks it), else as a range.
  async _download(path, info, index) {
    const start = index * this.blockSize;
    const end = Math.min(start + this.blockSize, info.size) - 1;
    let data = null;
    if (this.compress) {
      // The block as a whole answer of its own: Helios sends it compressed (Brotli or gzip, whichever this browser takes) when that is smaller, and the browser unpacks it.
      const sep = info.url.includes('?') ? '&' : '?';
      const asked = await fetch(`${info.url}${sep}helios-block=${index}&helios-size=${this.blockSize}&helios-etag=${encodeURIComponent(info.etag)}`, { cache: 'no-store' });
      if (asked.status === 200) data = await asked.arrayBuffer();
      else {
        await asked.arrayBuffer().catch(() => {});
        if (asked.status === 400 || asked.status === 404 || asked.status === 405) this.compress = false; // a host that does not offer it: ranges from now on
        else if (asked.status === 412) throw new Error(`${path}: the file changed`);
      }
    }
    if (data === null) {
      const response = await fetch(info.url, { headers: { Range: `bytes=${start}-${end}`, 'If-Range': info.etag }, cache: 'no-store' });
      if (response.status !== 206) throw new Error(`${path}: the file changed or the server refused the range (${response.status})`);
      data = await response.arrayBuffer();
    }
    if (data.byteLength !== end - start + 1) throw new Error(`${path}: block ${index} came back the wrong size`);
    return data;
  }

  // The block through the Cache API: from the store if it is there, else downloaded and stored.
  async _block(path, info, index) {
    const key = this._key(path, info.etag, index);
    // An admin can switch off keeping downloads in browsers; Helios then sets this flag on the page and nothing is stored or read back from the cache.
    const keep = !globalThis.__heliosKeepOff;
    const cache = keep ? await this._store() : null;
    const hit = keep ? await cache.match(key) : null;
    if (hit) return hit.arrayBuffer();
    if (!this._inflight.has(key)) {
      const fetched = (async () => {
        const data = await this._download(path, info, index);
        if (keep && !(await this._tight(data.byteLength))) try { await cache.put(key, new Response(data)); } catch { /* storage full: the data is still returned, just not kept */ }
        return data;
      })();
      const done = () => this._inflight.delete(key);
      fetched.then(done, done);
      this._inflight.set(key, fetched);
    }
    return this._inflight.get(key);
  }

  async _plan(path, start, length, record = false) {
    const info = await this._info(path);
    if (!(start >= 0) || !(length >= 0) || start + length > info.size) throw new RangeError(`${path}: ${start}+${length} is outside the file (${info.size} bytes)`);
    const first = Math.floor(start / this.blockSize);
    const last = length === 0 ? first - 1 : Math.floor((start + length - 1) / this.blockSize);
    const indexes = [];
    for (let i = first; i <= last; i++) indexes.push(i);
    if (record) this._note(path, indexes);
    return { info, first, indexes };
  }

  // ---- starting faster: write down what the app reads while it starts, and fetch it ahead next time.

  _note(path, indexes) {
    if (!this._starting) return;
    let seen = this._seen.get(path);
    if (!seen) this._seen.set(path, seen = { list: [], set: new Set() });
    for (const i of indexes) if (!seen.set.has(i)) { seen.set.add(i); seen.list.push(i); this._bootBytes += this.blockSize; }
    if (this._bootBytes >= this.bootLimit) this.booted();
  }

  // The blocks read so far as runs ([first, count] pairs, in the order they were first read), per file: small to keep and to ship.
  static _runs(list) {
    const runs = [];
    for (const i of list) { const last = runs[runs.length - 1]; if (last && i === last[0] + last[1]) last[1]++; else runs.push([i, 1]); }
    return runs;
  }

  /** The list of blocks read so far while starting, as plain data: JSON.stringify it and ship it as boot.json next to the page. */
  exportBoot() {
    const files = {};
    for (const [path, seen] of this._seen) files[path] = { runs: HeliosCache._runs(seen.list) };
    return { v: 1, blockSize: this.blockSize, files };
  }

  /** Call when the app has reached its first screen: what was read until now is what starting needs, and is written down for next time. */
  async booted() {
    if (!this._starting) return;
    this._starting = false;
    clearTimeout(this._bootTimer);
    try {
      if (this._seen.size === 0 || globalThis.__heliosKeepOff) return;
      const files = {}, blocks = (list) => list.length;
      let count = 0;
      for (const [path, seen] of this._seen) {
        const info = await this._info(path).catch(() => null);
        if (info) { files[path] = { etag: info.etag, runs: HeliosCache._runs(seen.list) }; count += blocks(seen.list); }
      }
      let old = 0;
      try { const was = JSON.parse(localStorage.getItem('helios-boot') || 'null'); if (was?.blockSize === this.blockSize) for (const f of Object.values(was.files || {})) for (const [, n] of f.runs) old += n; } catch { /* none yet */ }
      if (count > 0 && count >= old * 0.8) localStorage.setItem('helios-boot', JSON.stringify({ v: 1, blockSize: this.blockSize, files })); // a run cut short does not replace a fuller list
    } catch { /* only a help */ }
  }

  // Fetches ahead the blocks the last run read (kept in this browser) and the ones the app ships in boot.json, in that order, a few at a time, never more than bootLimit.
  async _replay() {
    try {
      const plans = [];   // [path, etag or null, runs]
      try {
        const kept = JSON.parse(localStorage.getItem('helios-boot') || 'null');
        if (kept?.v === 1 && kept.blockSize === this.blockSize) for (const [path, f] of Object.entries(kept.files || {})) plans.push([path, f.etag, f.runs]);
      } catch { /* none yet, or unreadable */ }
      try {
        // Helios tells the entry page when the build ships no boot.json beside it (__heliosNoBoot), so an app without one is not asked at every launch (a 404 each time).
        const here = new URL('boot.json', document.baseURI).href;
        const known = globalThis.__heliosNoBoot && here === new URL('boot.json', location.href).href;
        const response = known ? { ok: false } : await fetch(here, { cache: 'no-store' });
        if (response.ok) {
          const shipped = await response.json();
          if (shipped?.v === 1 && shipped.blockSize === this.blockSize) for (const [path, f] of Object.entries(shipped.files || {})) plans.push([path, null, f.runs]);
        }
      } catch { /* no boot.json */ }

      let budget = Math.floor(this.bootLimit / this.blockSize);
      const wanted = new Map();   // path -> ordered unique block numbers
      const infos = new Map();
      for (const [path, etag, runs] of plans) {
        if (!Array.isArray(runs) || budget <= 0) continue;
        if (!infos.has(path)) infos.set(path, await this._info(path).catch(() => null));
        const info = infos.get(path);
        if (!info || (etag && etag !== info.etag)) continue;       // the file changed since: that list is out of date
        const blocks = Math.ceil(info.size / this.blockSize);
        const list = wanted.get(path) ?? (wanted.set(path, []), wanted.get(path));
        const have = new Set(list);
        for (const run of runs) {
          if (!Array.isArray(run) || !Number.isInteger(run[0]) || !Number.isInteger(run[1])) continue;
          for (let i = run[0]; i < run[0] + run[1] && i < blocks && budget > 0; i++) if (i >= 0 && !have.has(i)) { have.add(i); list.push(i); budget--; }
        }
      }
      // A few dozen blocks at a time, so the app's own reads are not stuck behind a long queue. The Launch page is told how far it is ("Starting...").
      const sizeOf = (info, i) => Math.min(this.blockSize, info.size - i * this.blockSize);
      let total = 0, totalBytes = 0, done = 0, doneBytes = 0;
      for (const [path, list] of wanted) { const info = infos.get(path); total += list.length; for (const i of list) totalBytes += sizeOf(info, i); }
      if (total > 0) this._tell({ type: 'starting', done, total, bytes: doneBytes, totalBytes });
      for (const [path, list] of wanted) {
        const info = infos.get(path);
        for (let at = 0; at < list.length; at += this.parallel * 4) {
          const chunk = list.slice(at, at + this.parallel * 4);
          await this._warm(path, info, chunk);
          done += chunk.length; for (const i of chunk) doneBytes += sizeOf(info, i);
          this._tell({ type: 'starting', done, total, bytes: doneBytes, totalBytes });
        }
      }
    } catch { /* a help only */ }
    finally { this._tell({ type: 'started' }); }   // fetching ahead is over (or there was nothing to fetch)
  }

  // Makes sure the blocks are kept, by whichever way this helper keeps them.
  async _warm(path, info, indexes) {
    if (await this._tight(indexes.length * this.blockSize)) return;   // no room: fetching ahead would only fill the disk
    const client = this._opfs();
    if (client) {
      try { await this._ensureOpfs(client, path, info, indexes); return; }
      catch (e) { if (!e.fromWorker || this.storage === 'opfs') return; this._opfsBroken = true; this.opfsError = e.message; }
    }
    await this._fetchAll(path, info, indexes);
  }

  // Fetches the blocks a few at a time and returns them in order.
  async _fetchAll(path, info, indexes) {
    const results = new Array(indexes.length);
    let next = 0;
    const worker = async () => {
      while (next < indexes.length) {
        const at = next++;
        results[at] = await this._block(path, info, indexes[at]);
      }
    };
    await Promise.all(Array.from({ length: Math.min(this.parallel, indexes.length) }, worker));
    return results;
  }

  // ---- the OPFS way: make sure the blocks are in the files, then read exactly the bytes wanted from them.

  // The files for one path and ETag are opened (their map read, files of older builds removed) once per page; a worker that let go (Clear) is asked again.
  _openFiles(client, path, info) {
    if (!this._opened.has(path)) {
      const opened = (async () => {
        const prefix = `${await digest(path)}-`, name = `${prefix}${await digest(`${info.etag}|${this.blockSize}|packed`)}`;   // "packed": blocks in arrival order; files of the earlier layout have another name and are removed as stale
        await client.call('open', { name, prefix, size: info.size, blockSize: this.blockSize });
        // Blocks an earlier version of this helper kept with the Cache API for this file are not used any more: they would only take up room.
        try {
          if (typeof caches !== 'undefined' && await caches.has(this.name)) {
            const old = this._prefix(path), cache = await this._store();
            for (const request of await cache.keys()) if (request.url.startsWith(old)) await cache.delete(request);
          }
        } catch { /* only tidying */ }
        return { name };
      })();
      opened.catch(() => this._opened.delete(path));
      this._opened.set(path, opened);
    }
    return this._opened.get(path);
  }

  async _withFiles(client, path, info, use) {
    for (let attempt = 0; ; attempt++) {
      const files = await this._openFiles(client, path, info);
      try { return await use(files.name); }
      catch (e) { if (e.code === 'notopen' && attempt === 0) { this._opened.delete(path); continue; } throw e; }
    }
  }

  async _ensureOpfs(client, path, info, indexes) {
    await this._withFiles(client, path, info, async (name) => {
      const missing = await client.call('missing', { name, indexes });
      if (missing.length > 0 && await this._tight(missing.length * this.blockSize)) { const e = new Error(`${path}: not enough room left to keep ${missing.length} more blocks`); e.lowRoom = true; throw e; }
      let next = 0;
      const fetcher = async () => {
        while (next < missing.length) {
          const index = missing[next++], key = `opfs/${name}/${index}`;
          if (!this._inflight.has(key)) {
            const stored = (async () => { const data = await this._download(path, info, index); await client.call('write', { name, index, buf: data }, [data]); })();
            const done = () => this._inflight.delete(key);
            stored.then(done, done);
            this._inflight.set(key, stored);
          }
          await this._inflight.get(key);
        }
      };
      await Promise.all(Array.from({ length: Math.min(this.parallel, missing.length) }, fetcher));
      if (missing.length > 0) await client.call('flush', { name }); // what was just fetched is on disk and in the map before this returns
    });
  }

  async _readOpfs(client, path, start, length) {
    const { info, indexes } = await this._plan(path, start, length, true);
    await this._ensureOpfs(client, path, info, indexes);
    if (length === 0) return new Uint8Array(0);
    return this._withFiles(client, path, info, async (name) => (await client.call('read', { name, start, length })).bytes);
  }

  /** The size of a file in bytes. */
  async size(path) { return (await this._info(path)).size; }

  /** The bytes [start, start + length) of a file, as a Uint8Array. */
  async read(path, start, length) {
    const client = this._opfs();
    if (client) {
      try { return await this._readOpfs(client, path, start, length); }
      catch (e) {
        if (!e.lowRoom) {                                          // (no room: these blocks are fetched below and not kept)
          if (!e.fromWorker || this.storage === 'opfs') throw e;   // a bad range or a network error is the caller's to see
          this._opfsBroken = true; this.opfsError = e.message;      // another tab holds the files, the disk is full, ...: the Cache API from here on
        }
      }
    }
    const { info, first, indexes } = await this._plan(path, start, length, true);
    const out = new Uint8Array(length);
    const blocks = await this._fetchAll(path, info, indexes);
    blocks.forEach((data, i) => {
      const blockStart = (first + i) * this.blockSize;
      const from = Math.max(start, blockStart);
      const to = Math.min(start + length, blockStart + data.byteLength);
      out.set(new Uint8Array(data, from - blockStart, to - from), from - start);
    });
    return out;
  }

  /** Fetches and keeps the blocks that cover a range, without returning them. Errors are swallowed: it is only a hint. */
  async prefetch(path, start, length) {
    try {
      const { info, indexes } = await this._plan(path, start, length);
      await this._warm(path, info, indexes);
    } catch { /* a hint only */ }
  }

  /** Throws away everything kept for one file. */
  async forget(path) {
    const client = this._opfs();
    if (client) {
      try { await client.call('drop', { prefix: `${await digest(path)}-` }); } catch { /* nothing to drop, or not open */ }
      this._opened.delete(path);
    }
    if (this.storage !== 'opfs' && typeof caches !== 'undefined') {
      const cache = await this._store();
      const prefix = this._prefix(path);
      for (const request of await cache.keys()) if (request.url.startsWith(prefix)) await cache.delete(request);
    }
    this._files.delete(path);
  }
}
