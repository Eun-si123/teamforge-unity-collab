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
  const nav = document.querySelector('.site-nav');
  if (nav || toc) {
    const syncHeaderOffset = () => {
      const navHeight = nav?.getBoundingClientRect().height;
      const css = document.documentElement.style;
      const stickyToc = toc && !desktop.matches && getComputedStyle(toc).position === 'sticky';
      const tocHeight = stickyToc && !toc.open ? toc.getBoundingClientRect().height : 0;
      if (navHeight) css.setProperty('--teamforge-doc-header-height', Math.ceil(navHeight + tocHeight) + 'px');
      else css.removeProperty('--teamforge-doc-header-height');
      if (navHeight && stickyToc) toc.style.top = Math.ceil(navHeight) + 'px';
      else toc?.style.removeProperty('top');
    };
    syncHeaderOffset();
    desktop.addEventListener('change', syncHeaderOffset);
    window.addEventListener('resize', syncHeaderOffset, {passive: true});
    if (nav && typeof ResizeObserver === 'function') {
      const resize = new ResizeObserver(syncHeaderOffset);
      resize.observe(nav, {box: 'border-box'});
      if (toc) resize.observe(toc, {box: 'border-box'});
    }
    toc?.addEventListener('click', event => {
      if (desktop.matches || event.defaultPrevented || event.button !== 0 ||
          event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
      const link = event.target.closest?.('a');
      if (!link?.hash) return;
      let fragment;
      try {
        fragment = decodeURIComponent(link.hash.slice(1));
      } catch {
        return; // Keep native navigation for any fragment we cannot resolve.
      }
      const target = document.getElementById(fragment);
      if (!target) return;
      target.tabIndex = -1;
      target.focus({preventScroll: true});
      toc.open = false;
      syncHeaderOffset();
      // Do not consume the click: the browser still updates history and scrolls.
    });
  }
})();
