// "Choose folder" is a link to the folder picker page. Before it is followed, the name and category typed so far are added to the link so the Add page comes back as it was left.
// Without scripting the link still works; the name and category are then filled in again.
(() => {
  for (const link of document.querySelectorAll('a[data-choose-folder]')) {
    link.addEventListener('click', () => {
      const url = new URL(link.href, location.href);
      for (const field of ['Name', 'Category']) {
        const input = document.getElementById(field);
        if (input && input.value) url.searchParams.set(field.toLowerCase(), input.value);
      }
      link.href = url.pathname + url.search;
    });
  }
})();
