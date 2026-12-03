// Opens the add and remove dialogs and generates starter passwords. The forms post normally; this only drives the dialogs.
(() => {
  const addDialog = document.getElementById('add-dialog');
  const delDialog = document.getElementById('del-dialog');
  const password = document.getElementById('Input_Password');

  // Starter passwords: 16 characters, no look-alikes (0/O, 1/l/I), from the browser's secure random source.
  function generate() {
    const alphabet = 'abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789';
    const bytes = crypto.getRandomValues(new Uint32Array(16));
    password.value = Array.from(bytes, b => alphabet[b % alphabet.length]).join('');
  }

  document.getElementById('add').addEventListener('click', () => { generate(); addDialog.showModal(); });
  document.getElementById('gen').addEventListener('click', generate);
  document.getElementById('add-cancel').addEventListener('click', () => addDialog.close());
  document.getElementById('copy').addEventListener('click', async () => {
    const button = document.getElementById('copy');
    try {
      await navigator.clipboard.writeText(password.value);
      button.textContent = 'Copied';
      setTimeout(() => { button.textContent = 'Copy'; }, 1500);
    } catch { password.select(); }
  });

  for (const button of document.querySelectorAll('[data-remove]')) {
    button.addEventListener('click', () => {
      document.getElementById('del-id').value = button.dataset.remove;
      document.getElementById('del-text').textContent = `${button.dataset.name} will lose access to this host.`;
      delDialog.showModal();
    });
  }
  document.getElementById('del-cancel').addEventListener('click', () => delDialog.close());

  // After a rejected add, show the dialog again with the reason and what was typed.
  if (addDialog.dataset.open === 'true') addDialog.showModal();
})();
