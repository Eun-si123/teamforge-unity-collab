/* Only documentation diagrams load Mermaid; original source remains available. */
const blocks = [...document.querySelectorAll('pre > code.language-mermaid')];
if (blocks.length) {
  const locale = document.documentElement.lang;
  const ko = locale === 'ko', zh = locale === 'zh-Hans';
  const labels = {
    show: ko ? '다이어그램 보기' : zh ? '查看图表' : 'Show diagram',
    source: ko ? '다이어그램 원문' : zh ? '图表源代码' : 'Diagram source',
    error: ko ? '다이어그램을 불러오지 못했습니다. 아래 원문을 확인하세요.'
      : zh ? '无法加载图表。请查看下方源代码。'
      : 'The diagram could not load. The source below is still available.',
    region: n => ko ? `다이어그램 ${n} / ${blocks.length}`
      : zh ? `图表 ${n}/${blocks.length}`
      : `Diagram ${n} of ${blocks.length}`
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
    let scheduled = false, displayedTheme = null, activated = false;
    let restoreFocus = false, renderIdForBlock = '';
    const render = async () => {
      const theme = currentTheme();
      const focusWasInResult = document.activeElement === result;
      try {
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
        if (restoreFocus && (document.activeElement===button || document.activeElement===document.body))
          result.focus();
      } catch {
        // Mermaid appends its own "Syntax error" graphic to a #d<id> container
        // on the page when render() fails; drop it so the documented fallback
        // message is the only error a reader sees.
        const leftover=document.getElementById?.(`d${renderIdForBlock}`);
        if (leftover && leftover.parentElement===document.body) leftover.remove();
        activated=false;displayedTheme=null;
        result.textContent=labels.error;result.hidden=false;result.tabIndex=-1;
        details.open=true;button.hidden=false;status.textContent=labels.error;
        if (focusWasInResult || (restoreFocus && (document.activeElement===button || document.activeElement===document.body))) {
          // Restore after the button has been enabled below.
          restoreFocus=true;
        } else restoreFocus=false;
      } finally {
        scheduled=false;button.disabled=false;button.removeAttribute('aria-busy');
        if (!activated && restoreFocus) button.focus();
        restoreFocus=false;
      }
      // Coalesce theme mutations while queued or rendering. At most one
      // outstanding render per block; all blocks share Mermaid's global config.
      if (activated && displayedTheme!==currentTheme()) schedule();
    };
    const schedule = () => {
      if (scheduled || !activated || displayedTheme===currentTheme()) return;
      scheduled=true;button.disabled=true;button.setAttribute('aria-busy','true');
      // A render that fails outside its own handling must not stall the shared
      // queue for every other diagram on the page.
      renderQueue=renderQueue.then(render).catch(() => {});
    };
    button.addEventListener('click', () => {
      if (scheduled) return;
      restoreFocus=document.activeElement===button;
      activated=true;
      schedule();
    });
    refresh.push(schedule);
  }
  new MutationObserver(() => {
    for (const schedule of refresh) schedule();
  }).observe(document.documentElement, {attributes:true,attributeFilter:['data-theme']});
}
