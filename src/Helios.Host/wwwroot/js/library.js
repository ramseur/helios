// Filters the library grid by system and by the search box. Runs in the browser only; the page works without it.
(() => {
  const cards = [...document.querySelectorAll('.card')];
  const tabs = [...document.querySelectorAll('.tab')];
  const search = document.getElementById('q');
  const empty = document.getElementById('empty');
  let system = 'all';

  function apply() {
    const term = search.value.trim().toLowerCase();
    let shown = 0;
    for (const card of cards) {
      const visible = (system === 'all' || card.dataset.sys === system) && card.dataset.name.toLowerCase().includes(term);
      card.hidden = !visible;
      if (visible) shown++;
    }
    empty.hidden = shown > 0;
  }

  for (const tab of tabs) {
    tab.addEventListener('click', () => {
      system = tab.dataset.f;
      tabs.forEach(t => t.setAttribute('aria-pressed', String(t === tab)));
      apply();
    });
  }
  search.addEventListener('input', apply);
})();
