// SPDX-License-Identifier: BUSL-1.1
// One person's choices for each app, kept in this browser's storage for the portal's address (they depend on this screen and this person's taste, so they are not on the
// account): how the app starts (normal, wide or full screen) and the frame limit. The Launch page and the Settings panel in the Library both read and write them here, so
// they cannot disagree. Each choice exists in two places: the one for this app, and a default for apps that have none (set with "Use this for every app").
//
//   Frame limit  helios.fpsLimit.app.<id>   helios.fpsLimit           a whole number from 30 to 120, or 0 for "match my screen"
//   How it starts helios.start.app.<id>     helios.start              "normal", "wide" or "full"
//
// Before per-app choices the Wide button saved one value for every app (helios.launch.wide = "1"); it is still read as the default when nothing else is saved, so nobody's
// choice changes. Nothing here is sent anywhere; storage may be blocked, and then every read is "nothing saved" and every write does nothing.
(function () {
  'use strict';

  var LIMIT_DEFAULT = 'helios.fpsLimit', LIMIT_APP = 'helios.fpsLimit.app.';
  var START_DEFAULT = 'helios.start', START_APP = 'helios.start.app.', LEGACY_WIDE = 'helios.launch.wide';
  var MODES = ['normal', 'wide', 'full'];

  function get(key) { try { return window.localStorage.getItem(key); } catch (e) { return null; } }
  function set(key, value) { try { window.localStorage.setItem(key, value); } catch (e) { /* storage may be blocked */ } }
  function del(key) { try { window.localStorage.removeItem(key); } catch (e) { /* storage may be blocked */ } }
  function safe(app) { return String(app == null ? '' : app).replace(/[^0-9A-Za-z_-]/g, ''); }

  function limit(raw) {
    if (raw === null) return null;
    var v = Number(raw);
    return v === 0 || (v >= 30 && v <= 120 && v === Math.floor(v)) ? v : null;
  }
  function mode(raw) { return MODES.indexOf(raw) >= 0 ? raw : null; }

  window.HeliosPrefs = {
    /** { own, def, value }: this app's limit (null when none), the default (null when none), and what applies (0 = match my screen). */
    limits: function (app) {
      var id = safe(app), own = id ? limit(get(LIMIT_APP + id)) : null, def = limit(get(LIMIT_DEFAULT));
      return { own: own, def: def, value: own !== null ? own : def !== null ? def : 0 };
    },
    setLimit: function (app, value) { var id = safe(app); if (id) set(LIMIT_APP + id, String(value)); },
    forgetLimit: function (app) { var id = safe(app); if (id) del(LIMIT_APP + id); },
    makeLimitDefault: function (value) { set(LIMIT_DEFAULT, String(value)); },

    /** { own, def, value }: this app's start mode (null when none), the default (null when none), and what applies ("normal" when nothing is saved). */
    start: function (app) {
      var id = safe(app), own = id ? mode(get(START_APP + id)) : null, def = mode(get(START_DEFAULT));
      if (def === null && get(LEGACY_WIDE) === '1') def = 'wide';
      return { own: own, def: def, value: own !== null ? own : def !== null ? def : 'normal' };
    },
    setStart: function (app, value) { var id = safe(app); if (id && mode(value)) set(START_APP + id, value); },
    forgetStart: function (app) { var id = safe(app); if (id) del(START_APP + id); },
    makeStartDefault: function (value) { if (mode(value)) set(START_DEFAULT, value); }
  };
})();
