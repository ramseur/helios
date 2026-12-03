// SPDX-License-Identifier: BUSL-1.1
// What each app keeps in this browser, in its Settings panel in the Library, without starting the app (plan W14). The storage belongs to the app's own address, so only a page on
// that address can measure or remove it. When a panel is opened (its link, #settings-<id>) this script asks the portal for a short-lived settings token and the address of the
// app's storage page (the Library page's ?handler=Storage), puts that page in a hidden frame, and talks to it with the same messages the Launch page uses (report, clear-kept,
// clear-all, persist) and one more, clear-data (everything the app stored for itself, leaving the cache). It listens only to that frame and only from that address, and the frame is removed when the panel is closed. Text is only ever set as text.
(function () {
  'use strict';

  function size(bytes) {
    if (bytes >= 1073741824) return (bytes / 1073741824).toFixed(bytes >= 10737418240 ? 0 : 1) + ' GB';
    if (bytes >= 1048576) return Math.round(bytes / 1048576) + ' MB';
    return Math.max(0, Math.round(bytes / 1024)) + ' KB';
  }

  Array.prototype.forEach.call(document.querySelectorAll('.settings-panel[data-app-id]'), function (panel) {
    var id = panel.getAttribute('data-app-id'), name = panel.getAttribute('data-app-name') || 'the app';
    var table = panel.querySelector('[data-role="store-table"]'), note = panel.querySelector('[data-role="store-status"]');
    if (!table) return;
    var cells = { total: panel.querySelector('[data-role="store-total"]'), kept: panel.querySelector('[data-role="store-kept"]'), data: panel.querySelector('[data-role="store-data"]'), persist: panel.querySelector('[data-role="store-persist"]') };
    var s = { frame: null, origin: null, shared: false, data: null, empty: false, failed: false, confirm: null, done: null, persistAnswer: null, timer: null, loading: false, before: 0 };

    function el(tag, text, cls) { var e = document.createElement(tag); if (text) e.textContent = text; if (cls) e.className = cls; return e; }
    function button(label, onClick, cls) { var b = el('button', label, 'btn' + (cls ? ' ' + cls : '')); b.type = 'button'; b.addEventListener('click', onClick); return b; }
    function actions() { return el('div', '', 'row-actions'); }
    function post(type) { if (s.frame && s.frame.contentWindow && s.origin) s.frame.contentWindow.postMessage({ helios: 1, type: type }, s.origin); }
    function set(cell, nodes) { cell.textContent = ''; nodes.forEach(function (n) { cell.appendChild(n); }); }

    function draw() {
      note.textContent = '';
      if (s.failed) {
        table.hidden = true;
        note.appendChild(document.createTextNode('Could not read this just now. '));
        note.appendChild(button('Try again', function () { s.failed = false; load(); }, 'small'));
        return;
      }
      if (s.empty) {
        table.hidden = false;
        set(cells.total, [el('span', 'Nothing stored yet.')]); set(cells.kept, [el('span', 'Nothing kept yet.')]);
        set(cells.data, [el('span', 'Nothing stored yet.')]); set(cells.persist, [el('span', 'Nothing to keep yet.')]);
        return;
      }
      if (!s.data) { table.hidden = true; return; }
      table.hidden = false;
      var d = s.data;
      var own = Math.max(0, d.usage - d.kept);   // what the app stored for itself: the total less what Helios kept

      // Total, and Erase everything (asks first: saved games and settings go too)
      var a = actions(), parts = [];
      if (s.confirm === 'erase') {
        parts.push(el('span', 'This erases everything ' + name + ' has stored in this browser, its saved games and settings as well as what was kept for faster starts. It cannot be undone.' + (s.shared ? ' Every app on this address shares this storage, so the others lose theirs too.' : '') + ' If ' + name + ' is open in another tab it restarts there, and anything it has not saved is lost. ', 'warn'));
        a.appendChild(button('Yes, erase everything', function () { s.confirm = 'working'; draw(); post('clear-all'); }, 'danger'));
        a.appendChild(button('Cancel', function () { s.confirm = null; draw(); }));
      } else if (s.confirm === 'working') { parts.push(el('span', 'Erasing...', 'hint')); }
      else if (s.done === 'erased' || s.done === 'erased-partly') {
        if (s.done === 'erased') parts.push(el('span', 'Erased. Nothing is stored now. ' + name + ' has restarted if it was open, so it starts fresh.'));   // the browser\'s own figure lags behind a delete, so it is not shown
        else {
          parts.push(el('span', 'Erased, except something the browser would not let go of (an open connection). Close ' + name + '\'s other tabs and press Erase everything again, or remove this site\'s data in your browser\'s settings (the path is above). ', 'warn'));
          parts.push(el('span', size(d.usage) + (d.quota > 0 ? ' of ' + size(d.quota) + '.' : '.'), 'hint'));
        }
      } else if (!(d.usage > 0)) parts.push(el('span', 'Nothing stored yet.'));
      else {
        parts.push(el('span', size(d.usage) + (d.quota > 0 ? ' of ' + size(d.quota) + '. The ' + size(d.quota) + ' is what the browser allows right now; it changes as the disk fills or empties. ' : '. ') + 'It is Cache and App data added together.' + (s.shared ? ' The size shown is shared with every app on this address, so it is not ' + name + '\'s alone. ' : ' ')));
        a.appendChild(button('Erase everything', function () { s.confirm = 'erase'; s.done = null; draw(); }, 'danger'));
      }
      if (a.childNodes.length) parts.push(a);
      set(cells.total, parts);

      // Cache (what Helios kept for faster starts) and Clear: it loses nothing the person made, so it does not ask
      a = actions(); parts = [];
      if (s.confirm === 'clearing') parts.push(el('span', 'Clearing...', 'hint'));
      else if (s.done === 'clear-failed') parts.push(el('span', 'The browser would not clear it. You can clear this site\'s data in the browser settings.', 'warn'));
      else if (s.done === 'erased') parts.push(el('span', 'Erased with everything else.'));
      else if (!(d.kept > 0)) {
        parts.push(el('span', s.done === 'cleared' ? 'Cleared ' + (s.before > 0 ? size(s.before) : '') + '. The next start downloads the app again.' + (own > 0 ? ' Total is now ' + size(d.usage) + ': the rest is App data, which Clear does not touch.' : '') : 'Nothing kept yet.'));
      } else {
        parts.push(el('span', size(d.kept) + '. The app\'s program and big files that Helios saved, so the next start downloads less. Nothing you made is in it, so it is safe to clear. '));
        a.appendChild(button('Clear ' + size(d.kept), function () { s.before = d.kept; s.confirm = 'clearing'; s.done = null; draw(); post('clear-kept'); }));
      }
      if (a.childNodes.length) parts.push(a);
      set(cells.kept, parts);

      // App data (what the app stored for itself) and its own Erase, which asks first because progress goes with it
      a = actions(); parts = [];
      if (s.confirm === 'erase-data') {
        parts.push(el('span', 'This erases ' + name + '\'s saved games and settings and anything else it stored for itself. The cache stays. It cannot be undone.' + (s.shared ? ' Every app on this address shares this storage, so the others lose theirs too.' : '') + ' If ' + name + ' is open in another tab it restarts there, and anything it has not saved is lost. ', 'warn'));
        a.appendChild(button('Yes, erase it', function () { s.confirm = 'erasing-data'; draw(); post('clear-data'); }, 'danger'));
        a.appendChild(button('Cancel', function () { s.confirm = null; draw(); }));
      } else if (s.confirm === 'erasing-data') parts.push(el('span', 'Erasing...', 'hint'));
      else if (s.done === 'data-erased' || s.done === 'data-erased-partly') {
        parts.push(el('span', s.done === 'data-erased' ? 'Erased. ' : 'Erased, except something the browser would not let go of (an open connection). Close ' + name + '\'s other tabs and press Erase again, or remove this site\'s data in your browser\'s settings (the path is above). ', s.done === 'data-erased' ? '' : 'warn'));
        if (own > 0) parts.push(el('span', size(own) + ' left.', 'hint'));
      } else if (s.done === 'erased') parts.push(el('span', 'Erased with everything else.'));
      else if (!(own > 0)) parts.push(el('span', 'Nothing stored by ' + name + ' itself.'));
      else {
        parts.push(el('span', size(own) + '. Saved games, settings, and anything the app downloaded or made for itself. Only ' + name + ' knows what is inside, and erasing it removes your progress. It cannot be undone. '));
        a.appendChild(button('Erase ' + size(own), function () { s.confirm = 'erase-data'; s.done = null; draw(); }));
      }
      if (a.childNodes.length) parts.push(a);
      set(cells.data, parts);

      // Keep it
      a = actions(); parts = [];
      if (d.persisted === true) parts.push(el('span', 'Yes, the browser will not clear it when the disk is short.'));
      else if (d.persisted === false) {
        parts.push(el('span', 'No, the browser may clear it when the disk is short. ', 'warn'));
        if (s.persistAnswer === false) parts.push(el('span', 'Your browser did not agree; some only do after you have used the app a while. ', 'hint'));
        a.appendChild(button('Ask the browser to keep it', function () { post('persist'); }));
      } else parts.push(el('span', 'This browser does not say.'));
      if (a.childNodes.length) parts.push(a);
      set(cells.persist, parts);
    }

    function stop() {
      if (s.timer) { clearTimeout(s.timer); s.timer = null; }
      if (s.frame && s.frame.parentNode) s.frame.parentNode.removeChild(s.frame);
      s.frame = null; s.origin = null; s.data = null; s.empty = false; s.failed = false; s.confirm = null; s.done = null; s.persistAnswer = null; s.loading = false;
      table.hidden = true; note.textContent = '';
    }

    function fail() { if (s.frame && s.frame.parentNode) s.frame.parentNode.removeChild(s.frame); s.frame = null; s.loading = false; s.failed = true; draw(); }

    function load() {
      if (s.frame || s.loading) return;
      s.loading = true;
      fetch('/?handler=Storage&appId=' + encodeURIComponent(id), { credentials: 'same-origin', headers: { Accept: 'application/json' } })
        .then(function (r) { return r.ok ? r.json() : null; })
        .then(function (j) {
          s.loading = false;
          if (!j || j.unavailable) { s.failed = true; draw(); return; }
          if (j.empty) { s.empty = true; draw(); return; }
          if (typeof j.url !== 'string' || typeof j.origin !== 'string' || j.url.indexOf(j.origin + '/t/') !== 0) { s.failed = true; draw(); return; }
          s.origin = j.origin; s.shared = j.shared === true;
          var f = document.createElement('iframe');
          f.setAttribute('sandbox', 'allow-scripts allow-same-origin');
          f.referrerPolicy = 'no-referrer';
          f.setAttribute('aria-hidden', 'true'); f.tabIndex = -1; f.hidden = true;
          f.src = j.url;
          s.frame = f;
          panel.appendChild(f);
          s.timer = setTimeout(function () { if (!s.data) fail(); }, 8000);
        })
        .catch(function () { s.loading = false; s.failed = true; draw(); });
    }

    window.addEventListener('message', function (e) {
      if (!s.frame || e.source !== s.frame.contentWindow || e.origin !== s.origin) return;
      var d = e.data;
      if (!d || d.helios !== 1) return;
      if (d.type === 'storage') {
        var used = Number(d.usage), allowed = Number(d.quota), kept = Number(d.kept);
        if (!isFinite(used) || !isFinite(allowed) || used < 0 || allowed < 0) return;
        s.data = { usage: used, quota: allowed, kept: isFinite(kept) && kept > 0 && kept <= 1e14 ? kept : 0, persisted: d.persisted === true ? true : d.persisted === false ? false : null };
        if (s.timer) { clearTimeout(s.timer); s.timer = null; }
        draw();
      } else if (d.type === 'cleared') { s.confirm = null; s.done = d.failed ? 'clear-failed' : 'cleared'; draw(); }
      else if (d.type === 'cleared-all') { s.confirm = null; s.done = (Number(d.failed) || 0) + (Number(d.blocked) || 0) > 0 ? 'erased-partly' : 'erased'; draw(); }
      else if (d.type === 'cleared-data') { s.confirm = null; s.done = (Number(d.failed) || 0) + (Number(d.blocked) || 0) > 0 ? 'data-erased-partly' : 'data-erased'; draw(); }
      else if (d.type === 'persist') { s.persistAnswer = d.granted === true; draw(); }
    });

    // The panel is shown by CSS when it is the target of the address; the frame exists only while it is.
    function sync() { if (location.hash === '#settings-' + id) load(); else if (s.frame || s.empty || s.failed || s.data) stop(); }
    window.addEventListener('hashchange', sync);
    sync();
  });
})();
