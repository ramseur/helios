// SPDX-License-Identifier: BUSL-1.1
// The Launch page: the app fills the window, a slim bar under it says how it is going, and a Details panel (Status, App, Help)
// opens on demand. It opens by itself only when something is wrong. Nothing here can read inside the app (it is on its own address);
// the app may tell this page how it is going with window.postMessage (see doc/bundles.md), and everything it sends is shown as plain text.
(function () {
  'use strict';

  var root = document.getElementById('launch');
  if (!root) return;

  var $ = function (id) { return document.getElementById(id); };
  var frame = $('app-frame');
  var appOrigin = root.getAttribute('data-app-origin');
  var sharedAddress = root.getAttribute('data-app-shared') === 'true';
  // The app may have an address of its own (this computer's IPv6 address) and, as a second choice, the portal's host on its own port. If nothing
  // is heard from the first within a few seconds (the device can't reach it), the frame moves to the second; see useFallback below.
  var fallbackOrigin = root.getAttribute('data-app-fallback') || '', heard = false;
  var appName = root.getAttribute('data-app-name') || 'The app';
  var appKey = String(root.getAttribute('data-app-id') || '').replace(/[^0-9A-Za-z_-]/g, '');
  var started = Date.parse(root.getAttribute('data-started')) || Date.now();
  var insecureHost = root.getAttribute('data-insecure') === 'true';
  var openedAnyway = root.getAttribute('data-anyway') === 'true';

  // ------------------------------------------------------------ small helpers
  function row(table, label, valueNode, tone) {
    var tr = document.createElement('tr');
    var a = document.createElement('td'); a.textContent = label;
    var b = document.createElement('td');
    if (typeof valueNode === 'string') { var span = document.createElement('span'); if (tone) span.className = tone; span.textContent = valueNode; b.appendChild(span); } else b.appendChild(valueNode);
    tr.appendChild(a); tr.appendChild(b); table.appendChild(tr);
  }
  function two(n) { return n < 10 ? '0' + n : '' + n; }
  function elapsed(ms) { var s = Math.max(0, Math.floor(ms / 1000)); return Math.floor(s / 3600) + ':' + two(Math.floor(s / 60) % 60) + ':' + two(s % 60); }

  // ------------------------------------------------------------ Wide (hides the side menu) and Fullscreen (the app alone)
  var prefs = window.HeliosPrefs;
  var wide = $('btn-wide');
  // Pressing Wide or Normal is saved for this app, the same way the frame limit is, so the Settings panel in the Library always shows what will happen next time.
  function setWide(on, save) {
    document.body.classList.toggle('theater', on);
    wide.setAttribute('aria-pressed', on ? 'true' : 'false');
    wide.textContent = on ? 'Normal' : 'Wide';
    if (save && appKey) prefs.setStart(appKey, on ? 'wide' : 'normal');
  }
  wide.addEventListener('click', function () { setWide(!document.body.classList.contains('theater'), true); });

  var full = $('btn-fullscreen');
  if (document.fullscreenEnabled && frame.requestFullscreen) {
    full.hidden = false;
    full.addEventListener('click', function () {
      if (document.fullscreenElement) document.exitFullscreen();
      else frame.requestFullscreen().then(function () { frame.focus(); }).catch(function () { /* the browser said no */ });
    });
    document.addEventListener('fullscreenchange', function () { full.textContent = document.fullscreenElement ? 'Exit fullscreen' : 'Fullscreen'; if (!document.fullscreenElement) frame.focus(); });
  }

  // How this app starts (Settings in the Library, or the Wide button last time): this app's choice, else the default for every app, else normal.
  // Full screen cannot start by itself, because browsers only allow it after a click on this page, so a button is shown over the app; where full screen is not available it starts wide.
  var startMode = appKey ? prefs.start(appKey).value : 'normal';
  if (startMode === 'wide') setWide(true, false);
  else if (startMode === 'full') {
    var press = $('press-full');
    if (full && !full.hidden && press) {
      press.hidden = false;
      press.addEventListener('click', function () {
        press.hidden = true;
        frame.requestFullscreen().then(function () { frame.focus(); }).catch(function () { /* the browser said no */ });
      });
      document.addEventListener('fullscreenchange', function () { if (document.fullscreenElement) press.hidden = true; });
    } else setWide(true, false);
  }

  // ------------------------------------------------------------ the dock: a slim bar that opens into Details
  var toggle = $('dock-toggle'), panel = $('dock-panel'), userClosed = false;
  function openDock(open, byUser) {
    panel.hidden = !open;
    toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
    $('dock-more').textContent = open ? 'Hide' : 'Details';
    if (byUser && !open) userClosed = true;
    // Details sit under the app, below the first screen: bring them into view when asked for (the app keeps its size)
    if (open && byUser) panel.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
  }
  toggle.addEventListener('click', function () { openDock(panel.hidden, true); });
  $('btn-overlay-details').addEventListener('click', function () { openDock(true, true); });

  var tabs = ['app', 'status', 'help']; // App first: it is what the app itself says; Status is measured by this page; Help is last
  function showTab(name) {
    tabs.forEach(function (t) {
      var on = t === name;
      $('tab-' + t).hidden = !on;
      $('tab-btn-' + t).setAttribute('aria-selected', on ? 'true' : 'false');
      $('tab-btn-' + t).tabIndex = on ? 0 : -1;
    });
  }
  tabs.forEach(function (t) { $('tab-btn-' + t).addEventListener('click', function () { showTab(t); }); });

  // ------------------------------------------------------------ restarting asks the host for a fresh token and re-checks the build
  function restart() { window.location.reload(); }
  $('btn-restart').addEventListener('click', restart);
  $('btn-restart-2').addEventListener('click', restart);

  // ------------------------------------------------------------ how it is going: one state, shown in the bar
  var state = { eraseStep: 0, eraseAnswer: null, phase: 'starting', issue: null, appFps: null, measuredFps: null, measuredAt: 0, summary: null, lowSamples: 0, storage: null, keepAnswer: null, memory: null, clearAnswer: null, ahead: null, lowRoom: false, lowRoomLeft: 0 };
  var frameStartedAt = null, loadMs = null, readyMs = null; // how long the app took to start, from giving the frame its address
  var dot = $('dock-dot'), dockText = $('dock-text'), overlay = $('overlay'), issueBox = $('issue');

  // Frames, always in the bar, whether or not the app says anything. In order of preference: what the app reports itself,
  // then the frames the app is actually drawing, counted by the small script Helios puts at the top of the app's entry page (see FrameProbe), and last, if that
  // can't run, how often this page refreshes, labelled "screen" so it isn't mistaken for the app's own frame rate.
  function measuredFresh() { return state.measuredFps !== null && Date.now() - state.measuredAt < 4000; }
  function framesText() {
    if (state.appFps !== null) return Math.round(state.appFps) + ' fps';
    if (measuredFresh()) return Math.round(state.measuredFps) + ' fps';
    return browserFps === null ? '' : 'screen ' + Math.round(browserFps) + ' fps';
  }
  // Memory the whole app uses on this device, measured inside its page by the script Helios added (Chrome and Edge only; see FrameProbe).
  // Not shown for now: the browser's estimate did not match Task Manager (259 MB, then 2.4 GB, while Chrome grew by 0.3 GB), so it is not reported until it is understood (doc/large-apps.md, section 9, A11).
  function memoryText() { return ''; }
  // What this app's address keeps in the browser in all (its saves and settings and the downloads kept for faster starts), next to the frames, so a person who just wants to play can see it without opening Details. Nothing is said until it has been measured; then it is always there ("nothing stored" for an app that keeps nothing).
  // How far the helper (helios-cache.js) has got fetching ahead what this app read last time while starting, so a long first start says so: "getting ready 40% (350 MB of 880 MB)".
  function aheadText() {
    var a = state.ahead;
    if (!a || !(a.totalBytes > 0)) return '';
    return 'getting ready ' + Math.min(99, Math.floor(100 * a.bytes / a.totalBytes)) + '% (' + size(a.bytes) + ' of ' + size(a.totalBytes) + ')';
  }
  function storedText() { if (!state.storage) return ''; return state.storage.usage > 0 ? size(state.storage.usage) + ' stored' : 'nothing stored'; }

  function render() {
    var tone = 'warn', message;
    if (state.issue) { tone = 'bad'; message = 'Problem: ' + state.issue; }
    else if (state.phase === 'blocked') message = 'Not started: this browser lacks ' + verdict.missing.join(', ');
    else if (state.phase === 'starting') message = 'Starting...' + (state.ahead ? ' ' + aheadText() : '');
    else if (state.phase === 'slow') message = 'Taking longer than usual to start';
    else if (state.phase === 'loaded') {
      // The frame finished loading, but a browser's own error page loads too, so only the app saying so (or its numbers) proves it is running.
      tone = openedAnyway ? 'warn' : '';
      message = openedAnyway
        ? 'Opened anyway: nothing was listening on this app\'s port when Helios checked. An error page or blank frame means the port is not set up.'
        : 'Loaded' + [aheadText(), framesText(), storedText(), memoryText()].filter(Boolean).map(function (part) { return ' · ' + part; }).join('');
    }
    else {
      tone = 'ok';
      message = 'Running' + [aheadText(), framesText(), storedText(), memoryText()].filter(Boolean).map(function (part) { return ' · ' + part; }).join('');
      if (state.lowSamples >= 3) { tone = 'warn'; message += ' · low frame rate'; }
      else if (insecureHost) { tone = 'warn'; message += ' · not a secure connection: some features are off'; }
    }
    dot.className = 'dot ' + tone;
    dockText.textContent = message;
    issueBox.hidden = !state.issue;
    if (state.issue) issueBox.textContent = state.issue + ' Try Restart. If it keeps happening, End the session and open it again.';
  }

  // the app page finished loading (this alone does not prove the app is running)
  frame.addEventListener('load', function () {
    sendLimit(); // the page's own script may already be running and asked (probe), or may not have yet: either way it is told
    if (frameStartedAt !== null && loadMs === null) loadMs = Date.now() - frameStartedAt;
    if (state.phase !== 'starting' && state.phase !== 'slow') return;
    state.phase = 'loaded';
    overlay.hidden = true;
    frame.focus(); // the keyboard goes to the app without a click
    render();
  });

  // the app said it is ready, or sent its numbers
  function running() {
    if (frameStartedAt !== null && readyMs === null) readyMs = Date.now() - frameStartedAt;
    if (state.phase === 'running') return;
    state.phase = 'running';
    overlay.hidden = true;
    frame.focus();
    render();
  }
  // a page that never finishes loading: say so after a while, in plain words, instead of a blank frame
  function armSlowTimer() { window.setTimeout(function () {
    if (state.phase !== 'starting') return;
    if (state.ahead && Date.now() - state.ahead.at < 10000) { armSlowTimer(); return; }   // still getting ready, and moving: not slow
    state.phase = 'slow';
    $('overlay-text').textContent = appName + ' is taking longer than usual to start. Wait a little longer, or restart it.';
    $('overlay-actions').hidden = false;
    render();
    if (!userClosed) { openDock(true, false); showTab('help'); }
  }, 15000); }
  armSlowTimer();

  // ------------------------------------------------------------ what the app tells us (only from its own frame, as plain text)
  var lastMessageAt = 0, liveRows = $('live-rows'), liveNone = $('live-none');
  window.addEventListener('message', function (event) {
    if (event.origin !== appOrigin || event.source !== frame.contentWindow) return;
    var data = event.data;
    if (!data || typeof data !== 'object' || data.helios !== 1) return;
    heard = true;

    if (data.type === 'ready') { running(); return; }

    // The script Helios added to the app's page says it is in place: give it the frame limit the person chose (it starts without one).
    if (data.type === 'probe') { sendLimit(); return; }

    // Frames counted inside the app's page by the script Helios added to its entry page: a plain number, nothing else is read.
    if (data.type === 'frames') {
      var drawn = Number(data.fps);
      if (!isFinite(drawn) || drawn < 0 || drawn > 1000) return;
      state.measuredFps = drawn;
      state.measuredAt = Date.now();
      if (state.appFps === null) state.lowSamples = drawn < 20 ? state.lowSamples + 1 : 0;
      render();
      return;
    }

    // Browser storage used by the app's address, measured inside the app's page by the same script: plain numbers, nothing else is read.
    if (data.type === 'storage') {
      var used = Number(data.usage), allowed = Number(data.quota);
      if (!isFinite(used) || !isFinite(allowed) || used < 0 || allowed < 0) return;
      var kept = Number(data.kept);
      state.storage = { usage: used, quota: allowed, persisted: data.persisted === true ? true : data.persisted === false ? false : null, kept: isFinite(kept) && kept > 0 && kept <= 1e14 ? kept : 0 };
      render();
      return;
    }
    // The helper (helios-cache.js) fetching ahead what starting needs: how far it is, as plain numbers; "started" when it is over.
    if (data.type === 'starting') {
      var done = Number(data.done), total = Number(data.total), got = Number(data.bytes), all = Number(data.totalBytes);
      if (![done, total, got, all].every(isFinite) || total <= 0 || done < 0 || done > total || got < 0 || all < got || all > 1e14) return;
      state.ahead = done >= total ? null : { done: done, total: total, bytes: got, totalBytes: all, at: Date.now() };
      render();
      return;
    }
    if (data.type === 'started') { state.ahead = null; render(); return; }
    // The helper found the browser has little room left for this address and stopped keeping downloads.
    if (data.type === 'low-room') {
      var left = Number(data.room);
      state.lowRoom = true;
      state.lowRoomLeft = isFinite(left) && left >= 0 && left < 1e15 ? left : 0;
      render();
      return;
    }
    // Memory the whole app uses on this device, measured by the same script: one plain number.
    if (data.type === 'memory') {
      var bytes = Number(data.bytes);
      if (!isFinite(bytes) || bytes < 0 || bytes > 1e13) return;
      state.memory = bytes;
      render();
      return;
    }
    if (data.type === 'persist') { state.keepAnswer = data.granted === true ? 'granted' : 'refused'; return; }
    // The answer to the Clear button below: what Helios kept in this app's browser storage has been removed (or could not be).
    if (data.type === 'cleared') { state.clearAnswer = data.failed === true ? 'failed' : 'cleared'; render(); return; }
    // The answer to Erase everything: the app's whole browser storage was removed (or most of it). The app still holds the old data in memory, so it restarts at once.
    if (data.type === 'cleared-all') {
      state.eraseStep = 0;
      state.eraseAnswer = (Number(data.failed) || 0) + (Number(data.blocked) || 0) > 0 ? 'partial' : 'done';
      render();
      setTimeout(restart, 2500);
      return;
    }

    if (data.type === 'error') {
      state.issue = String(data.message || 'The app reported a problem.').slice(0, 200);
      render();
      if (!userClosed) { openDock(true, false); showTab('app'); }
      return;
    }

    if (data.type === 'stats') {
      var now = Date.now();
      if (now - lastMessageAt < 250) return; // at most four updates a second
      lastMessageAt = now;
      running();
      state.summary = typeof data.summary === 'string' ? data.summary.slice(0, 60) : null;
      if (Array.isArray(data.values)) {
        liveRows.textContent = '';
        if (state.summary) row(liveRows, 'Summary from the app', state.summary);   // the bar is for the hot stats Helios measures (frames, storage); what the app says about itself is here
        data.values.slice(0, 24).forEach(function (v) {
          if (!v || (typeof v.value !== 'string' && typeof v.value !== 'number')) return;
          row(liveRows, String(v.label).slice(0, 40), String(v.value).slice(0, 80));
          if (String(v.label) === 'Frames per second') {
            var fps = parseFloat(v.value);
            if (isFinite(fps)) { state.appFps = fps; state.lowSamples = fps < 20 ? state.lowSamples + 1 : 0; }
          }
        });
        liveNone.hidden = liveRows.rows.length > 0;
      }
      render();
    }
  });

  // ------------------------------------------------------------ the Status tab: what this browser and host can do, measured here
  var status = $('status-rows');
  var features = window.HeliosFeatures.detect();
  var browserFps = null;

  function yesNo(table, label, yes, note) { row(table, label, (yes ? 'Yes' : 'No') + (note ? ' · ' + note : ''), yes ? 'ok' : 'warn'); }

  function size(bytes) {
    if (bytes >= 1073741824) return (bytes / 1073741824).toFixed(bytes >= 10737418240 ? 0 : 1) + ' GB';
    if (bytes >= 1048576) return Math.round(bytes / 1048576) + ' MB';
    return Math.max(0, Math.round(bytes / 1024)) + ' KB';
  }

  // What is kept in this browser's cache for this app so opening it again downloads less (its program file, and the blocks of a big data file), and a button to remove it.
  // Only what Helios and helios-cache.js keep is removed (stores whose names start with "helios-"), never an app's saved games. The number is the whole cache for this address,
  // so an app that keeps a cache of its own shows it here too.
  function drawKept(s) {
    var label = 'Downloads kept for faster starts';
    if (state.clearAnswer === 'failed') { row(status, label, 'The browser would not clear it. You can clear this site\'s data in the browser settings.', 'warn'); return; }
    if (!(s.kept > 0)) { row(status, label, state.clearAnswer === 'cleared' ? 'Cleared. The app downloads what it needs again next time.' : 'Nothing kept yet', state.clearAnswer === 'cleared' ? 'ok' : ''); return; }
    var holder = document.createElement('span');
    holder.appendChild(document.createTextNode(size(s.kept) + ' in the cache, part of the storage above, so opening this app again downloads less. '));
    var clear = document.createElement('button');
    clear.type = 'button'; clear.className = 'btn'; clear.textContent = 'Clear';
    clear.addEventListener('click', function () { state.clearAnswer = null; frame.contentWindow.postMessage({ helios: 1, type: 'clear-kept' }, appOrigin); });
    holder.appendChild(clear);
    row(status, label, holder);
  }

  // The whole of what this app has stored in this browser (its saved games and settings and what was kept for faster starts), and a button to erase all of it.
  // It asks twice, in the row itself, because saved games go too. It is only offered when the app has an address of its own, never on the portal's.
  function drawErase(s, share) {
    var label = 'Browser storage used by this app';
    var text = size(s.usage) + (s.quota > 0 ? ' of about ' + size(s.quota) + ' the browser allows' : '');
    var tone = share > 0.8 ? 'warn' : '';
    if (state.eraseAnswer) { row(status, label, state.eraseAnswer === 'done' ? 'Erased. Restarting the app so it starts fresh...' : 'Erased what the browser allowed, and the rest goes when the app closes. Restarting the app...', 'ok'); return; }
    if (state.eraseStep === 2) { row(status, label, 'Erasing...'); return; }
    var holder = document.createElement('span');
    if (state.eraseStep === 1) {
      var warn = document.createElement('span');
      warn.className = 'warn';
      warn.textContent = 'This erases everything this app has stored in this browser, its saved games and settings as well as what was kept for faster starts. It cannot be undone.' + (sharedAddress ? ' Every app on this address shares this storage, so the others lose theirs too.' : '') + ' ';
      holder.appendChild(warn);
      var yes = document.createElement('button');
      yes.type = 'button'; yes.className = 'btn danger'; yes.textContent = 'Yes, erase everything';
      yes.addEventListener('click', function () { state.eraseStep = 2; render(); frame.contentWindow.postMessage({ helios: 1, type: 'clear-all' }, appOrigin); });
      var no = document.createElement('button');
      no.type = 'button'; no.className = 'btn'; no.textContent = 'Cancel';
      no.addEventListener('click', function () { state.eraseStep = 0; render(); });
      holder.appendChild(yes); holder.appendChild(document.createTextNode(' ')); holder.appendChild(no);
      row(status, label, holder);
      return;
    }
    holder.appendChild(document.createTextNode(text + '. It is kept in your browser\'s own site data for this app\'s address, not in a folder you can open. '));
    if (appOrigin && appOrigin !== window.location.origin) {
      var erase = document.createElement('button');
      erase.type = 'button'; erase.className = 'btn'; erase.textContent = 'Erase everything';
      erase.addEventListener('click', function () { state.eraseStep = 1; render(); });
      holder.appendChild(erase);
    }
    row(status, label, holder, tone);
  }

  // Browser storage for this app (its saves and any big files it keeps): how much, how much the browser allows, and whether the browser has promised to keep it.
  function drawStorage() {
    var s = state.storage;
    if (!s) { row(status, 'Browser storage used by this app', 'not measured yet (the page of the app may not allow it)'); return; }
    var share = s.quota > 0 ? s.usage / s.quota : 0;
    drawErase(s, share);
    drawKept(s);
    // Room left on the device for this address (the browser's own estimate, which shrinks as the disk fills): said when it is low, with what that means for an app that keeps downloads.
    var room = s.quota > 0 ? Math.max(0, s.quota - s.usage) : (state.lowRoom ? state.lowRoomLeft : null);
    if (state.lowRoom || (room !== null && room < 1073741824)) {
      row(status, 'Room left on this device', 'About ' + size(room || 0) + ' left for this app. ' + (state.lowRoom ? 'It has stopped keeping downloads for faster starts, so it may start slower. ' : 'An app that keeps downloads for faster starts may stop doing so. ')
        + 'Free some space on this device to give it room.', 'warn');
    }
    if (s.persisted === true) { row(status, 'Browser will keep it', 'Yes, it will not be cleared to make room', 'ok'); return; }
    var note = document.createElement('span');
    note.textContent = s.persisted === false ? 'No, the browser may clear it when the disk is short. ' : 'Unknown. ';
    note.className = 'warn';
    var holder = document.createElement('span');
    holder.appendChild(note);
    if (state.keepAnswer === 'refused') holder.appendChild(document.createTextNode('The browser said no (it often wants the app to be used for a while first).'));
    else {
      var keep = document.createElement('button');
      keep.type = 'button'; keep.className = 'btn'; keep.textContent = 'Ask the browser to keep it';
      keep.addEventListener('click', function () { frame.contentWindow.postMessage({ helios: 1, type: 'persist' }, appOrigin); });
      holder.appendChild(keep);
    }
    row(status, 'Browser will keep it', holder);
  }

  // ------------------------------------------------------------ frame limit: 0 means "match my screen", otherwise a whole number from 30 to 120, remembered in this browser
  // (it depends on this screen, so it is not a setting on the account). The script Helios adds to the app's page does the limiting; see FrameProbe.
  var fpsAny = $('fps-any'), fpsRange = $('fps-range'), fpsOut = $('fps-out'), fpsNote = $('fps-note');
  // Two places in this browser's storage, kept by prefs.js (the Settings panel in the Library uses the same): the limit chosen for this app, and the default for apps without one.
  // null means nothing saved there; 0 means "match my screen".
  var savedLimits = prefs.limits(appKey);
  var ownLimit = appKey ? savedLimits.own : null, defaultLimit = savedLimits.def;
  var fpsLimit = ownLimit !== null ? ownLimit : defaultLimit !== null ? defaultLimit : 0;
  function sendLimit() { try { frame.contentWindow.postMessage({ helios: 1, type: 'fps-limit', value: fpsLimit }, appOrigin); } catch (e) { /* the frame may not be there yet */ } }
  function drawLimitControls() {
    fpsAny.checked = fpsLimit === 0;
    fpsRange.disabled = fpsLimit === 0;
    if (fpsLimit !== 0 && document.activeElement !== fpsRange) fpsRange.value = String(fpsLimit);
    fpsOut.textContent = fpsRange.value;
    drawLimitNote();
    drawLimitScope();
  }
  // Says where the limit comes from, and offers the two moves between "this app" and "every app".
  function drawLimitScope() {
    var own = ownLimit !== null;
    $('fps-default').hidden = !own || ownLimit === (defaultLimit === null ? 0 : defaultLimit);
    $('fps-reset').hidden = !own;
    $('fps-scope').textContent = own ? 'Saved for this app only.' : defaultLimit !== null ? 'This is your default, used for apps you have not set a limit for.' : '';
  }
  function drawLimitNote() {
    var screenFps = browserFps === null ? null : Math.round(browserFps);
    var note;
    if (fpsLimit === 0) note = 'The app draws as often as your screen refreshes' + (screenFps ? ' (about ' + screenFps + ' times a second).' : '.');
    else if (screenFps && fpsLimit >= screenFps - 2) note = 'Your screen shows about ' + screenFps + ' frames a second, so this limit changes nothing.';
    else note = 'The app is held to about ' + fpsLimit + ' frames a second. It looks smoothest when that divides the rate of your screen (30 on a 60 Hz screen, 60 on a 120 Hz one). Apps that time their own drawing without the browser frame timer are not limited.';
    fpsNote.textContent = note;
  }
  function chooseLimit(value) {
    fpsLimit = value;
    if (appKey) { ownLimit = value; prefs.setLimit(appKey, value); } else { defaultLimit = value; prefs.makeLimitDefault(value); }
    drawLimitControls(); sendLimit();
  }
  $('fps-default').addEventListener('click', function () { defaultLimit = fpsLimit; prefs.makeLimitDefault(fpsLimit); drawLimitScope(); });
  $('fps-reset').addEventListener('click', function () {
    prefs.forgetLimit(appKey); ownLimit = null;
    fpsLimit = defaultLimit !== null ? defaultLimit : 0;
    drawLimitControls(); sendLimit();
  });
  fpsAny.addEventListener('change', function () { chooseLimit(fpsAny.checked ? 0 : Number(fpsRange.value)); });
  fpsRange.addEventListener('input', function () { fpsOut.textContent = fpsRange.value; });
  fpsRange.addEventListener('change', function () { chooseLimit(Number(fpsRange.value)); });
  drawLimitControls();

  function drawStatus() {
    status.textContent = '';
    row(status, 'Running for', elapsed(Date.now() - started));
    row(status, 'App page loaded after', loadMs === null ? 'not yet' : (loadMs / 1000).toFixed(1) + ' s');
    row(status, 'App said it was running after', readyMs === null ? 'not yet (or it does not say)' : (readyMs / 1000).toFixed(1) + ' s');
    row(status, 'Frames the app is drawing', measuredFresh() ? state.measuredFps.toFixed(0) + ' per second' : 'not measured (the app may draw some other way)', measuredFresh() && state.measuredFps < 20 ? 'warn' : '');
    row(status, 'Frame rate of this page', browserFps === null ? 'measuring...' : browserFps.toFixed(0) + ' per second', browserFps !== null && browserFps < 20 ? 'warn' : '');
    drawStorage();
    yesNo(status, 'WebAssembly', features.wasm);
    yesNo(status, 'Secure context', window.isSecureContext, window.isSecureContext && location.protocol !== 'https:' ? 'localhost counts even without HTTPS' : '');
    row(status, 'Connection', location.protocol === 'https:' ? 'https: (encrypted)' : 'http: (not encrypted)', location.protocol === 'https:' ? 'ok' : 'warn');
    yesNo(status, 'Cross-origin isolated', features.isolated, 'needed for threads');
    yesNo(status, 'Threads (shared memory)', features.threads);
    yesNo(status, 'SIMD', features.simd);
    yesNo(status, 'Large memory (Memory64)', features.memory64);
    yesNo(status, 'WebGL 2', features.webgl2);
    yesNo(status, 'WebGPU', features.webgpu);
    var pads = navigator.getGamepads ? Array.prototype.filter.call(navigator.getGamepads(), Boolean).length : 0;
    row(status, 'Controllers', navigator.getGamepads ? pads + ' connected' : 'not supported', navigator.getGamepads ? '' : 'warn');
    row(status, 'Processor threads', navigator.hardwareConcurrency ? String(navigator.hardwareConcurrency) : 'unknown');
    if (navigator.deviceMemory) row(status, 'Memory (rounded down)', 'at least ' + navigator.deviceMemory + ' GB');
  }
  drawStatus();
  window.setInterval(function () { if (!panel.hidden && !status.querySelector('button:hover')) drawStatus(); }, 1000); // not under a button the person is pressing

  // frame rate of this page: counts screen refreshes for a second at a time (a hidden tab or a busy computer shows as low)
  var frames = 0, windowStart = performance.now();
  (function tick(now) {
    frames++;
    if (now - windowStart >= 1000) {
      browserFps = frames * 1000 / (now - windowStart);
      frames = 0; windowStart = now;
      drawLimitNote();
      if (state.appFps === null && !measuredFresh()) state.lowSamples = document.hidden || browserFps >= 20 ? 0 : state.lowSamples + 1;
      render();
    }
    window.requestAnimationFrame(tick);
  })(performance.now());

  // ------------------------------------------------------------ Help: copy what an admin needs to look into a problem
  $('btn-copy').addEventListener('click', function () {
    var lines = ['Helios details for ' + appName, 'Time: ' + new Date().toISOString(), 'Page: ' + location.protocol + '//' + location.host, 'Browser: ' + navigator.userAgent, ''];
    [status, liveRows].forEach(function (table, i) {
      lines.push(i === 0 ? 'Status' : 'Reported by the app');
      Array.prototype.forEach.call(table.rows, function (r) { lines.push('  ' + r.cells[0].textContent + ': ' + r.cells[1].textContent); });
    });
    if (state.issue) lines.push('', 'Problem: ' + state.issue);
    var report = lines.join('\n');
    var note = $('copy-note'), box = $('copy-box');
    var shown = function () { box.hidden = false; box.value = report; box.focus(); box.select(); note.textContent = 'Select and copy the text below.'; };
    if (navigator.clipboard && window.isSecureContext) navigator.clipboard.writeText(report).then(function () { note.textContent = 'Copied.'; }, shown);
    else shown();
  });

  render();

  // Only now give the frame its address, so its load event and any message it sends can't arrive before the listeners above exist
  // (a refused connection or a cached app finishes loading faster than this script runs). The sandbox and permissions are already on the element.
  // Before that, compare what the app's builds need with what this browser measured. If no build can run here, say so in plain words
  // instead of showing a blank or broken frame; the person can still open it anyway.
  var builds = [];
  try { builds = JSON.parse(root.getAttribute('data-builds') || '[]'); } catch (e) { builds = []; }
  var verdict = window.HeliosFeatures.check(features, builds);
  function startFrame() {
    frameStartedAt = Date.now();
    frame.src = frame.getAttribute('data-src');
    if (fallbackOrigin) window.setTimeout(useFallback, 6000);
  }
  // The script Helios adds to the app's page speaks up as soon as the page loads, so silence means the page never arrived from that address.
  function useFallback() {
    if (heard || !fallbackOrigin) return;
    appOrigin = fallbackOrigin;
    fallbackOrigin = '';
    frameStartedAt = Date.now();
    frame.src = frame.getAttribute('data-src-fallback');
  }
  if (verdict.ok) { startFrame(); return; }

  state.phase = 'blocked';
  var lacking = verdict.missing.join(', ');
  $('overlay-text').textContent = appName + ' needs ' + lacking + ', and this browser does not have it. Try a newer Chrome, Edge or Firefox' +
    (verdict.missing.indexOf(window.HeliosFeatures.names.threads) >= 0 && !features.secure ? ', or open Helios over HTTPS (or on the Helios PC at localhost) so threads can work' : '') + '.';
  $('overlay').querySelector('.spinner').hidden = true;
  $('btn-open-anyway').hidden = false;
  $('btn-open-anyway').addEventListener('click', function () {
    $('btn-open-anyway').hidden = true;
    $('overlay').querySelector('.spinner').hidden = false;
    $('overlay-text').textContent = 'Starting ' + appName + '...';
    state.phase = 'starting';
    render();
    armSlowTimer();
    startFrame();
  });
  render();
})();
