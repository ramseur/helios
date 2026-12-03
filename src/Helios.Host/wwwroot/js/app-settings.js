// SPDX-License-Identifier: BUSL-1.1
// The Settings panels in the Library: how an app starts (normal, wide or full screen) and its frame limit. They read and write the same places as the Launch page (prefs.js),
// so the two cannot disagree; the Launch page reads them each time the app's page opens. Nothing here starts, restarts or talks to an app.
(function () {
  'use strict';
  var P = window.HeliosPrefs;
  if (!P) return;

  Array.prototype.forEach.call(document.querySelectorAll('.settings-panel[data-app-id]'), function (panel) {
    var id = panel.getAttribute('data-app-id');
    var q = function (selector) { return panel.querySelector(selector); };
    var radios = Array.prototype.slice.call(panel.querySelectorAll('input[data-role="start"]'));
    var any = q('[data-role="limit-any"]'), range = q('[data-role="limit-range"]'), out = q('[data-role="limit-out"]');

    function drawStart() {
      var s = P.start(id);
      radios.forEach(function (r) { r.checked = r.value === s.value; });
      q('[data-act="start-default"]').disabled = s.own === null || s.own === (s.def === null ? 'normal' : s.def);   // always shown, as in the design; greyed when it would change nothing
      q('[data-act="start-reset"]').disabled = s.own === null;
      q('[data-role="start-scope"]').textContent = s.own !== null ? 'Saved for this app only.' : s.def !== null ? 'This is your default, used for apps you have not chosen for.' : '';
    }
    function drawLimit() {
      var l = P.limits(id);
      any.checked = l.value === 0;
      range.disabled = l.value === 0;
      if (l.value !== 0) range.value = String(l.value);
      out.textContent = range.value;
      q('[data-act="limit-default"]').disabled = l.own === null || l.own === (l.def === null ? 0 : l.def);
      q('[data-act="limit-reset"]').disabled = l.own === null;
      q('[data-role="limit-scope"]').textContent = l.own !== null ? 'Saved for this app only.' : l.def !== null ? 'This is your default, used for apps you have not set a limit for.' : '';
    }

    // Choosing saves it for this app, the way the Launch page does when someone presses Wide or moves the slider.
    radios.forEach(function (r) { r.addEventListener('change', function () { if (r.checked) { P.setStart(id, r.value); drawStart(); } }); });
    q('[data-act="start-default"]').addEventListener('click', function () { P.makeStartDefault(P.start(id).value); drawStart(); });
    q('[data-act="start-reset"]').addEventListener('click', function () { P.forgetStart(id); drawStart(); });

    function chooseLimit(value) { P.setLimit(id, value); drawLimit(); }
    any.addEventListener('change', function () { chooseLimit(any.checked ? 0 : Number(range.value)); });
    range.addEventListener('input', function () { out.textContent = range.value; });
    range.addEventListener('change', function () { chooseLimit(Number(range.value)); });
    q('[data-act="limit-default"]').addEventListener('click', function () { P.makeLimitDefault(P.limits(id).value); drawLimit(); });
    q('[data-act="limit-reset"]').addEventListener('click', function () { P.forgetLimit(id); drawLimit(); });

    drawStart();
    drawLimit();
  });
})();
