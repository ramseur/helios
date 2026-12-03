// Shows how far the check of an app folder has got and, when it finishes, sends the Add form again (the result is then ready, so the next page comes straight back).
// Without scripting the page still works: press Add app again once the check has finished.
(() => {
  const box = document.getElementById('checking');
  const form = document.getElementById('add-form');
  if (!box || !form) return;
  const bar = document.getElementById('check-bar');
  const text = document.getElementById('check-text');
  const gb = n => (n / 1073741824).toFixed(n >= 10737418240 ? 0 : 1);

  async function poll() {
    let reply;
    try {
      const response = await fetch(box.dataset.url, { headers: { Accept: 'application/json' }, credentials: 'same-origin' });
      reply = await response.json();
    } catch {
      text.textContent = 'Lost touch with Helios. Reload the page to see where the check stands.';
      return;
    }
    if (reply.phase === 'running') {
      bar.value = reply.total > 0 ? Math.round(1000 * reply.done / reply.total) : 0;
      text.textContent = reply.total > 0 ? `${gb(reply.done)} GB of ${gb(reply.total)} GB` : 'Starting...';
      setTimeout(poll, 700);
    } else if (reply.phase === 'done') {
      bar.value = 1000;
      text.textContent = 'Done. Showing the build...';
      form.requestSubmit();
    } else {
      text.textContent = reply.message || 'The check is no longer running. Press Add app to start it again.';
    }
  }
  poll();
})();
