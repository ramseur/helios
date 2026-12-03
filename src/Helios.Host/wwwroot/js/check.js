// SPDX-License-Identifier: BUSL-1.1
// "Is this device ready?" (Pages/Check): measures, in this browser, what apps need, and says in one line what to do about the first thing missing.
(function () {
  'use strict';

  var root = document.getElementById('check');
  if (!root) return;
  var rows = document.getElementById('check-rows');
  var verdict = document.getElementById('check-verdict');
  var features = window.HeliosFeatures.detect();
  var https = location.protocol === 'https:';
  var local = /^(localhost|127\.0\.0\.1|\[::1\])$/.test(location.hostname);
  var secureUrl = root.getAttribute('data-secure-url');
  var problems = []; // [advice], in the order of the rows

  function line(label, tone, chip, note) {
    var dt = document.createElement('dt'); dt.textContent = label;
    var dd = document.createElement('dd');
    var c = document.createElement('span'); c.className = 'chip';
    var dot = document.createElement('span'); dot.className = 'dot ' + tone;
    c.appendChild(dot); c.appendChild(document.createTextNode(chip));
    dd.appendChild(c);
    if (note) dd.appendChild(document.createTextNode(note));
    rows.appendChild(dt); rows.appendChild(dd);
    return dd;
  }

  // Answers only if the address is reachable from here and, over https, its certificate is trusted by this browser.
  function answers(origin) {
    if (!origin || !window.fetch) return Promise.resolve(false);
    var gone = new Promise(function (resolve) { window.setTimeout(function () { resolve(false); }, 6000); });
    var asked = fetch(origin + '/t/ping', { mode: 'cors', cache: 'no-store', credentials: 'omit' })
      .then(function (r) { return r.ok; }, function () { return false; });
    return Promise.race([asked, gone]);
  }

  function storage() {
    if (!navigator.storage || !navigator.storage.estimate) return Promise.resolve(null);
    return navigator.storage.estimate().then(function (e) { return e.quota || 0; }, function () { return null; });
  }

  function size(bytes) { return bytes >= 1073741824 ? Math.round(bytes / 1073741824) + ' GB' : Math.round(bytes / 1048576) + ' MB'; }

  var apps = root.getAttribute('data-apps'), fallback = root.getAttribute('data-apps-fallback');
  var secure = features.secure;
  var appsCheck = secure && apps
    ? answers(apps).then(function (ok) { return ok ? { ok: true, at: apps } : answers(fallback).then(function (second) { return { ok: second, at: second ? fallback : apps, second: second }; }); })
    : Promise.resolve(null);

  Promise.all([appsCheck, storage()]).then(function (results) {
    rows.textContent = '';
    var reach = results[0], quota = results[1];

    if (https) line('Secure connection', 'ok', 'Yes', ' https, and this browser accepted the certificate');
    else if (secure && local) line('Secure connection', 'ok', 'Yes', ' on the Helios PC, localhost counts as secure');
    else {
      line('Secure connection', 'bad', 'No', ' opened over plain http');
      problems.push(secureUrl ? 'Open Helios at ' + secureUrl + ' instead. Over plain http, apps here cannot use threads, WebGPU or saved downloads, and the sign-in travels unprotected.'
        : 'Helios has no secure address yet: ask the admin to set one up (Admin > Security). Over plain http, apps here cannot use threads, WebGPU or saved downloads.');
    }

    if (!secure) line("Apps' address", 'warn', 'Not checked', ' needs a secure connection first');
    else if (!apps) { line("Apps' address", 'bad', 'None', ' app ports are off'); problems.push('Apps have no address of their own here: ask the admin to turn on app ports (Admin > Security > App ports).'); }
    else if (reach && reach.ok && !reach.second) line("Apps' address", 'ok', 'Reachable', ' ' + reach.at);
    else if (reach && reach.ok) line("Apps' address", 'warn', 'Reachable', ' ' + reach.at + ' (the first choice, ' + apps + ', did not answer; apps will use this one)');
    else {
      line("Apps' address", 'bad', 'Not reachable', ' ' + apps);
      problems.push(root.getAttribute('data-home') === 'true'
        ? "This device does not trust Helios's certificate yet, or cannot reach the app ports: ask the admin for the authority certificate (Admin > Security)."
        : 'The app ports are not forwarded on the router, or this network cannot reach them (for an IPv6 address: this network may have no IPv6). Ask the admin to check Admin > Security.');
    }

    var newer = 'This browser does not have it: try a newer Chrome, Edge or Firefox.';
    function feature(label, yes, needsSecure) {
      if (yes) { line(label, 'ok', 'Yes'); return; }
      line(label, 'bad', 'No');
      if (!(needsSecure && !secure)) problems.push(label + ': ' + newer);
    }
    feature('WebAssembly', features.wasm, false);
    feature('Threads (shared memory)', features.threads, true);
    feature('Large memory (Memory64)', features.memory64, false);
    feature('WebGPU', features.webgpu, true);

    if (quota === null) line('Keeping big downloads', 'warn', 'Unknown');
    else line('Keeping big downloads', quota >= 1073741824 ? 'ok' : 'warn', quota >= 1073741824 ? 'Yes' : 'Little room', ' about ' + size(quota) + ' allowed');

    if (navigator.getGamepads) {
      var pads = line('Controllers', 'ok', 'Supported', ' press a button on one to see it here');
      window.addEventListener('gamepadconnected', function (e) { pads.lastChild.textContent = ' ' + String(e.gamepad.id).slice(0, 60) + ' is connected'; });
    } else line('Controllers', 'warn', 'Not supported');

    var ok = problems.length === 0;
    verdict.hidden = false;
    verdict.className = 'test-result ' + (ok ? 'ok' : 'bad');
    verdict.firstChild.className = 'dot ' + (ok ? 'ok' : 'bad');
    var b = document.createElement('b'); b.textContent = ok ? 'This device is ready.' : problems[0];
    var text = verdict.lastChild; text.textContent = ''; text.appendChild(b);
    text.appendChild(document.createTextNode(ok ? ' Sign in to open your apps.' : problems.length > 1 ? ' (and ' + (problems.length - 1) + ' more above)' : ''));
    document.getElementById('check-signin').hidden = !ok;
  });
})();
