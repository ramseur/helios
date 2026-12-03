// SPDX-License-Identifier: BUSL-1.1
// What this browser can do, measured (never guessed from its name), and whether an app's builds can run here.
// Used by the Launch page before the app is given its address, and by its Status tab.
(function () {
  'use strict';

  function validates(bytes) { try { return WebAssembly.validate(new Uint8Array(bytes)); } catch (e) { return false; } }

  function detect() {
    var wasm = typeof WebAssembly === 'object' && typeof WebAssembly.validate === 'function';
    return {
      wasm: wasm,
      secure: !!window.isSecureContext,
      isolated: !!window.crossOriginIsolated,
      threads: typeof SharedArrayBuffer !== 'undefined' && !!window.crossOriginIsolated,
      simd: wasm && validates([0,97,115,109,1,0,0,0,1,5,1,96,0,1,123,3,2,1,0,10,10,1,8,0,65,0,253,15,253,98,11]),
      memory64: wasm && validates([0,97,115,109,1,0,0,0,5,3,1,4,1]),
      webgl2: (function () { try { return !!document.createElement('canvas').getContext('webgl2'); } catch (e) { return false; } })(),
      webgpu: !!navigator.gpu
    };
  }

  // The words shown to a person for each feature an app can ask for in its build description.
  var names = { threads: 'threads (shared memory)', simd: 'SIMD', memory64: 'large memory (Memory64)', webgl2: 'WebGL 2', webgpu: 'WebGPU' };

  // What one build needs: every feature it lists, and large memory for a wasm64 build. A feature this page does not know is not held against the build.
  function needs(build) {
    var list = (build.requires || []).filter(function (f) { return Object.prototype.hasOwnProperty.call(names, f); });
    if (build.target === 'wasm64' && list.indexOf('memory64') < 0) list.push('memory64');
    return list;
  }

  // builds: [{ target, requires }]. Result: { ok, runnable: [targets], missing: [feature names for the closest build] }.
  // With no builds listed (an app that has no build description) there is nothing to compare, so it is allowed.
  function check(features, builds) {
    if (!features.wasm) return { ok: false, runnable: [], missing: ['WebAssembly'] };
    if (!builds || builds.length === 0) return { ok: true, runnable: [], missing: [] };
    var runnable = [], best = null;
    builds.forEach(function (b) {
      var lacking = needs(b).filter(function (f) { return !features[f]; });
      if (lacking.length === 0) runnable.push(b.target);
      else if (best === null || lacking.length < best.length) best = lacking;
    });
    return { ok: runnable.length > 0, runnable: runnable, missing: (best || []).map(function (f) { return names[f]; }) };
  }

  window.HeliosFeatures = { detect: detect, check: check, names: names };
})();
