/* Only documentation diagrams load Mermaid; original source remains available. */
const blocks = [...document.querySelectorAll('pre > code.language-mermaid')];
if (blocks.length) {
  // Diagram controls only: source diagrams and Mermaid loading stay unchanged.
  // [Show, Source, Failure, Accessible ordinal]. Locale IDs match the published site.
  const diagramLabels = {
    "ar": ["عرض المخطط", "شفرة المخطط", "تعذّر تحميل المخطط. لا تزال الشفرة متاحة أدناه.", "المخطط {n} من {total}"],
    "cs": ["Zobrazit diagram", "Zdrojový kód diagramu", "Diagram se nepodařilo načíst. Jeho zdrojový kód je stále k dispozici níže.", "Diagram {n} z {total}"],
    "de": ["Diagramm anzeigen", "Quelltext des Diagramms", "Das Diagramm konnte nicht geladen werden. Der Quelltext ist unten weiterhin verfügbar.", "Diagramm {n} von {total}"],
    "en": ["Show diagram", "Diagram source", "The diagram could not load. The source below is still available.", "Diagram {n} of {total}"],
    "es": ["Mostrar diagrama", "Código fuente del diagrama", "No se pudo cargar el diagrama. Su código fuente sigue disponible abajo.", "Diagrama {n} de {total}"],
    "et": ["Kuva diagramm", "Diagrammi lähtekood", "Diagrammi laadimine ebaõnnestus. Selle lähtekood on endiselt allpool saadaval.", "Diagramm {n}, kokku {total}"],
    "fr": ["Afficher le diagramme", "Code source du diagramme", "Le diagramme n’a pas pu être chargé. Son code source reste accessible ci-dessous.", "Diagramme {n} sur {total}"],
    "id": ["Tampilkan diagram", "Kode sumber diagram", "Diagram tidak dapat dimuat. Kode sumbernya masih tersedia di bawah.", "Diagram {n} dari {total}"],
    "it": ["Mostra diagramma", "Codice sorgente del diagramma", "Impossibile caricare il diagramma. Il codice sorgente è ancora disponibile qui sotto.", "Diagramma {n} di {total}"],
    "ja": ["図を表示", "図のソース", "図を読み込めませんでした。下のソースは引き続き利用できます。", "図 {n}／{total}"],
    "ko": ["다이어그램 보기", "다이어그램 원문", "다이어그램을 불러오지 못했습니다. 아래 원문을 확인하세요.", "다이어그램 {n} / {total}"],
    "nl": ["Diagram weergeven", "Broncode van het diagram", "Het diagram kon niet worden geladen. De broncode is hieronder nog beschikbaar.", "Diagram {n} van {total}"],
    "pl": ["Pokaż diagram", "Kod źródłowy diagramu", "Nie udało się wczytać diagramu. Jego kod źródłowy nadal jest dostępny poniżej.", "Diagram {n} z {total}"],
    "pt-br": ["Mostrar diagrama", "Código-fonte do diagrama", "Não foi possível carregar o diagrama. O código-fonte continua disponível abaixo.", "Diagrama {n} de {total}"],
    "ru": ["Показать диаграмму", "Исходный код диаграммы", "Не удалось загрузить диаграмму. Исходный код по-прежнему доступен ниже.", "Диаграмма {n} из {total}"],
    "sv": ["Visa diagram", "Diagrammets källkod", "Diagrammet kunde inte läsas in. Källkoden finns fortfarande nedan.", "Diagram {n} av {total}"],
    "tr": ["Diyagramı göster", "Diyagramın kaynak kodu", "Diyagram yüklenemedi. Kaynak kodunu aşağıda bulabilirsiniz.", "Diyagram {n} / {total}"],
    "uk": ["Показати діаграму", "Вихідний код діаграми", "Не вдалося завантажити діаграму. Вихідний код і далі доступний нижче.", "Діаграма {n} з {total}"],
    "vi": ["Hiện sơ đồ", "Mã nguồn sơ đồ", "Không tải được sơ đồ. Bạn vẫn có thể xem mã nguồn bên dưới.", "Sơ đồ {n} trên {total}"],
    "zh-hans": ["查看图表", "图表源代码", "无法加载图表。请查看下方源代码。", "图表 {n}/{total}"],
    "zh-hant": ["顯示圖表", "圖表原始碼", "無法載入圖表。仍可查看下方的原始碼。", "第 {n} 張圖表，共 {total} 張"],
  };
  const locale = document.documentElement.lang.toLowerCase();
  const [show, source, error, ordinal] = Object.hasOwn(diagramLabels, locale)
    ? diagramLabels[locale] : diagramLabels.en;
  const labels = { show, source, error,
    region: n => ordinal.replace('{n}', String(n)).replace('{total}', String(blocks.length)),
  };
  // A failure is announced once through this status line. The rendered region
  // is deliberately not a live region, so a theme refresh does not re-read it.
  const status = document.createElement('p');
  status.className='visually-hidden';status.setAttribute('role','status');
  blocks[0].parentElement.before(status);
  let modulePromise;
  let renderQueue = Promise.resolve();
  const refresh = [];
  let renderId = 0;
  const currentTheme = () => document.documentElement.dataset.theme==='light'?'neutral':'dark';
  // An unreadable focus (the kind of page failure the queue recovers from) must
  // not abort a render task; it only means the focus was not ours to restore.
  const focusIs = element => { try { return document.activeElement===element; } catch { return false; } };
  for (const [index, code] of blocks.entries()) {
    const pre = code.parentElement;
    const source = code.textContent;
    const button = document.createElement('button');
    button.type='button';button.className='btn';button.textContent=labels.show;
    const details = document.createElement('details');
    const summary = document.createElement('summary');summary.textContent=labels.source;
    const result = document.createElement('div');result.className='rendered-diagram';
    result.hidden=true;result.tabIndex=-1;result.setAttribute('role','region');
    result.setAttribute('aria-label',labels.region(index+1));
    pre.before(button,result,details);details.append(summary,pre);
    let scheduled = false, displayedTheme = null, attemptedTheme = null, activated = false;
    let restoreFocus = false;
    const render = async () => {
      let renderIdForBlock, focusWasInResult = false;
      // The whole task, including the focus and theme reads it starts with,
      // runs inside this try: a throw anywhere before or during Mermaid's work
      // must still reach the handler below, whose finally owns the button's
      // disabled/aria-busy state for this diagram alone.
      try {
        const theme = attemptedTheme = currentTheme();
        focusWasInResult = document.activeElement === result;
        modulePromise ||= import('https://cdn.jsdelivr.net/npm/mermaid@11.12.0/dist/mermaid.esm.min.mjs')
          .catch(error => { modulePromise = undefined; throw error; });
        const {default:mermaid}=await modulePromise;
        mermaid.initialize({startOnLoad:false,securityLevel:'strict',theme});
        const presentation = source.replace(/^(flowchart|graph) LR/m, '$1 TB').replace(/\\n/g, '<br/>');
        let id;
        do { id = `teamforge-diagram-${index}-${++renderId}`; }
        while (document.getElementById?.(id));
        renderIdForBlock=id;
        const {svg}=await mermaid.render(id,presentation);
        result.innerHTML=svg;result.hidden=false;result.tabIndex=0;
        displayedTheme=theme;status.textContent='';
        button.hidden=true;
        if (restoreFocus && (focusIs(button) || focusIs(document.body)))
          result.focus();
      } catch {
        // Mermaid appends its own "Syntax error" graphic to a #d<id> container
        // on the page when render() fails; drop it so the documented fallback
        // message is the only error a reader sees. The cleanup is skipped, not
        // retried, when the DOM call it needs is itself what failed.
        try {
          const leftover=renderIdForBlock && document.getElementById?.(`d${renderIdForBlock}`);
          if (leftover && leftover.parentElement===document.body) leftover.remove();
        } catch { /* nothing of ours can be reached to remove */ }
        // A theme refresh is optional. Keep the existing SVG and focus when
        // only that repaint failed. Initial loads still offer source and retry.
        if (displayedTheme===null) {
          activated=false;attemptedTheme=null;
          result.textContent=labels.error;result.hidden=false;result.tabIndex=-1;
          details.open=true;button.hidden=false;status.textContent=labels.error;
          // Restore focus after the button has been enabled in finally below.
          restoreFocus = focusWasInResult || (restoreFocus && (focusIs(button) || focusIs(document.body)));
        }
      } finally {
        scheduled=false;button.disabled=false;button.removeAttribute('aria-busy');
        if (!activated && restoreFocus) button.focus();
        restoreFocus=false;
      }
      // Coalesce theme mutations while queued or rendering. At most one
      // outstanding render per block; all blocks share Mermaid's global config.
      if (activated) schedule();
    };
    const schedule = () => {
      if (scheduled || !activated) return;
      const theme = currentTheme();
      if (displayedTheme===theme) {
        attemptedTheme=null;
        return;
      }
      if (attemptedTheme===theme) return; // Don't loop on the failed repaint.
      scheduled=true;button.disabled=true;button.setAttribute('aria-busy','true');
      // A render that fails outside its own handling must not stall the shared
      // queue for every other diagram on the page.
      renderQueue=renderQueue.then(render).catch(() => {});
    };
    button.addEventListener('click', () => {
      if (scheduled) return;
      // Guarded here too: an unreadable focus must not swallow the activation
      // itself, or the diagram would silently never start rendering.
      restoreFocus=focusIs(button);
      activated=true;
      schedule();
    });
    refresh.push(schedule);
  }
  new MutationObserver(() => {
    for (const schedule of refresh) schedule();
  }).observe(document.documentElement, {attributes:true,attributeFilter:['data-theme']});
}
