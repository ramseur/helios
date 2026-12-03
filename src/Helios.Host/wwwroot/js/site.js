// Small behaviours shared by every page. They live in a file, not in the page, so the Content-Security-Policy can forbid inline scripts.
(() => {
  // A form with data-confirm asks first; Cancel stops the submit.
  document.addEventListener('submit', e => {
    const message = e.target instanceof HTMLFormElement ? e.target.dataset.confirm : null;
    if (message && !window.confirm(message)) e.preventDefault();
  });

  // A button with data-copy="id" copies that element's text, and says so on the button for a moment.
  document.addEventListener('click', e => {
    const button = e.target instanceof Element ? e.target.closest('button[data-copy]') : null;
    const source = button ? document.getElementById(button.dataset.copy) : null;
    if (!source) return;
    const label = button.textContent;
    const done = text => { button.textContent = text; window.setTimeout(() => { button.textContent = label; }, 1500); };
    if (navigator.clipboard && window.isSecureContext) navigator.clipboard.writeText(source.textContent.trim()).then(() => done('Copied'), () => done('Select it and copy'));
    else { window.getSelection()?.selectAllChildren(source); done('Selected: press Ctrl+C'); }
  });
})();
