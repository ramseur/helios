// The Catalog tab's toolbar: search, category buttons and the Show list narrow the rows already on the page. Without scripting every row is shown.
(() => {
  const rows = [...document.querySelectorAll('#catalog-rows .cat-row')];
  if (!rows.length) return;
  const search = document.getElementById('catalog-search');
  const show = document.getElementById('catalog-show');
  const tabs = [...document.querySelectorAll('#catalog-bar [data-category]')];
  const foot = document.getElementById('catalog-foot');
  let category = '';

  const apply = () => {
    const text = (search?.value || '').trim().toLowerCase();
    const status = show?.value || 'available';
    let shown = 0;
    for (const row of rows) {
      const visible = (!category || row.dataset.category.toLowerCase() === category.toLowerCase())
        && (status === 'all' || row.dataset.status === status)
        && (!text || row.dataset.text.toLowerCase().includes(text));
      row.hidden = !visible;
      if (visible) shown++;
    }
    if (foot) foot.textContent = `Showing ${shown} of ${rows.length}. A pager (25 to a page, with page numbers) only appears when a list is longer than that.`;
  };

  search?.addEventListener('input', apply);
  show?.addEventListener('change', apply);
  for (const tab of tabs) tab.addEventListener('click', () => {
    category = tab.dataset.category;
    for (const t of tabs) t.setAttribute('aria-pressed', t === tab ? 'true' : 'false');
    apply();
  });
  apply();
})();
