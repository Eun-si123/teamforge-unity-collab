/* TeamForge homepage — playback for the recorded Unity capture in the hero.
 *
 * The capture is genuine Unity footage and the page's only demonstration. Keep
 * its native controls, use the same recording reframed for narrow screens, and
 * play it only while it is on screen: never when the reader paused it, when the
 * tab is hidden, or when reduced motion is requested. With JavaScript off the
 * video keeps its native landscape sources and controls.
 */
(() => {
  'use strict';

  const proof = document.querySelector('[data-teamforge-proof-video]');
  const scriptUrl = document.currentScript?.src;
  if (!proof || !scriptUrl) return;

  const REDUCED = window.matchMedia('(prefers-reduced-motion: reduce)');
  const NARROW = window.matchMedia('(max-width:760px)');
  const sources = [...proof.querySelectorAll('source')];
  const hasLandscape = sources.some(source => proof.canPlayType(source.type));
  const originalPoster = proof.poster;
  const webm = proof.canPlayType('video/webm; codecs="vp9"');
  const stacked = new URL('assets/teamforge-demo-stacked.' + (webm ? 'webm' : 'mp4'), scriptUrl).href;
  const squarePoster = new URL('assets/teamforge-demo-stacked-poster.jpg', scriptUrl).href;
  let inView = false;
  let optedOut = false;
  let automaticPause = false;
  let scriptPlayback = false;
  let cutGeneration = 0;
  let pendingCut;

  function updatePlayback() {
    if (!inView || document.hidden || REDUCED.matches) {
      if (!proof.paused && scriptPlayback) {
        automaticPause = true;
        proof.pause();
      }
    } else if (!optedOut && proof.paused) {
      scriptPlayback = true;
      proof.play().catch(() => { scriptPlayback = false; }); // Native controls remain usable.
    }
  }

  function restoreLandscape() {
    // A direct src bypasses the native list and its WebM → MP4 fallback.
    proof.removeAttribute('src');
    proof.load();
  }

  function setCut(compact) {
    const generation = ++cutGeneration;
    // A superseded load has already cleared currentTime and paused the
    // media. Keep the last available playback state until a cut is ready.
    const state = pendingCut ?? {
      time: proof.currentTime,
      wasPlaying: !proof.paused,
      wasAutomatic: scriptPlayback,
    };
    pendingCut = state;
    proof.dataset.cut = compact ? 'stacked' : 'wide';
    proof.poster = compact ? squarePoster : originalPoster;
    proof.addEventListener('loadedmetadata', () => {
      if (generation !== cutGeneration) return;
      pendingCut = undefined;
      if (state.time > 0) proof.currentTime = Math.min(state.time, proof.duration);
      // An explicit play can survive reframing. Automatic play must
      // re-check current visibility, motion preference and manual pause.
      if (state.wasPlaying && !state.wasAutomatic && !optedOut && !document.hidden) {
        proof.play().catch(() => {});
      } else {
        updatePlayback();
      }
    }, { once: true });
    if (compact) proof.src = stacked;
    else restoreLandscape();
  }

  function selectCut() {
    const compact = NARROW.matches;
    if (hasLandscape && compact !== (proof.dataset.cut === 'stacked')) setCut(compact);
  }

  proof.loop = true;
  proof.addEventListener('pause', () => {
    if (!automaticPause && !proof.ended && proof.readyState > 0) {
      optedOut = true;
      scriptPlayback = false;
    }
    automaticPause = false;
  });
  proof.addEventListener('play', () => { optedOut = false; });
  proof.addEventListener('error', () => {
    if (proof.dataset.cut !== 'stacked' || !hasLandscape) return;
    setCut(false);
  });
  selectCut();
  NARROW.addEventListener?.('change', selectCut);
  REDUCED.addEventListener?.('change', updatePlayback);
  document.addEventListener('visibilitychange', updatePlayback);
  if ('IntersectionObserver' in window) {
    new IntersectionObserver(([entry]) => {
      inView = entry.isIntersecting && entry.intersectionRatio >= 0.5;
      updatePlayback();
    }, { threshold: 0.5 }).observe(proof);
  }
})();
