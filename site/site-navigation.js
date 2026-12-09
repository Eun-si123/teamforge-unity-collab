/* Native links/details remain usable if enhancement fails. */
(() => {
  const desktop = matchMedia('(min-width: 961px)');
  const menus = [...document.querySelectorAll('.site-menu')];
  const toc = document.querySelector('.doc-toc');
  const localeMenus = [...document.querySelectorAll('.locale-menu')];
  const syncDisclosure = panel => {
    if (!desktop.matches && panel.open && panel.contains(document.activeElement)) {
      panel.querySelector('summary')?.focus();
    }
    panel.open = desktop.matches;
  };
  const sync = () => {
    menus.forEach(syncDisclosure);
    if (toc) syncDisclosure(toc);
  };
  sync();
  desktop.addEventListener('change', sync);
  document.addEventListener('keydown', event => {
    if (event.key !== 'Escape' || event.defaultPrevented || event.isComposing) return;
    const panel = event.target.closest?.('.site-menu[open], .doc-toc[open], .locale-menu[open]');
    if (!panel || (desktop.matches && panel.classList.contains('site-menu'))) return;
    event.preventDefault();
    panel.querySelector('summary')?.focus();
    panel.open = false;
  });
  document.addEventListener('focusin', event => {
    // Tab may leave the language picker; close it without sending focus back.
    for (const menu of localeMenus) {
      if (menu.open && !menu.contains(event.target)) menu.open = false;
    }
  });
  document.addEventListener('click', event => {
    menus.forEach(menu => {
      if (!desktop.matches && (!menu.contains(event.target) || event.target.closest('a'))) menu.open = false;
    });
  });
  document.querySelectorAll('.site-menu-links a').forEach(link => {
    if (new URL(link.href).pathname === location.pathname && !link.hash) link.setAttribute('aria-current', 'page');
  });
  if (toc) {
    const nav = document.querySelector('.site-nav');
    const syncTocOffset = () => {
      if (desktop.matches || getComputedStyle(toc).position !== 'sticky') {
        toc.style.removeProperty('top');
        return;
      }
      const navHeight = nav?.getBoundingClientRect().height;
      if (navHeight) toc.style.top = `${Math.ceil(navHeight)}px`;
    };
    syncTocOffset();
    desktop.addEventListener('change', syncTocOffset);
    window.addEventListener('resize', syncTocOffset, {passive: true});
    toc.addEventListener('click', event => {
      const link = event.target.closest('a');
      if (desktop.matches || !link) return;
      toc.open = false;
      const target = document.getElementById(decodeURIComponent(link.hash.slice(1)));
      if (target) { target.tabIndex = -1; target.focus({preventScroll: true}); }
    });
  }
})();
