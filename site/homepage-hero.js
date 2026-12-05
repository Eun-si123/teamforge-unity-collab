/* TeamForge homepage — the live two-Editor collaboration scene.
 *
 * Two Unity Editor windows share one Scene: Editor A selects and drags the
 * Cube, the Transform packet travels to Editor B, Editor B is blocked by the
 * ownership lock, then the peer drags the Cube back and rotates it. Everything
 * is drawn on canvas, so the hero needs no WebGL, no web fonts and no
 * third-party runtime.
 *
 * The choreography is a pure function of the loop time, so the first paint, a
 * paused frame, the reduced-motion still and a replay all use one code path.
 * With JavaScript off the stage keeps its chrome and its label still says it is
 * an illustration, so nothing is claimed that is not drawn.
 */
(() => {
  'use strict';

  const stage = document.querySelector('[data-hero-stage]');
  if (!stage) return;

  const rig = stage.querySelector('[data-hero-rig]');
  const beamCanvas = stage.querySelector('[data-hero-beam]');
  const toggle = stage.querySelector('[data-hero-toggle]');
  const controls = stage.querySelector('[data-hero-controls]');
  const position = stage.querySelector('[data-hero-position]');
  const scriptUrl = document.currentScript?.src;
  const canvases = {
    a: stage.querySelector('[data-hero-canvas="a"]'),
    b: stage.querySelector('[data-hero-canvas="b"]'),
  };
  const trees = [...stage.querySelectorAll('[data-tree-item="cube"]')];
  const readouts = {
    a: stage.querySelector('[data-hero-readout="a"]'),
    b: stage.querySelector('[data-hero-readout="b"]'),
  };
  if (!rig || !canvases.a || !canvases.b) return;

  const REDUCED = window.matchMedia('(prefers-reduced-motion: reduce)');
  const NARROW = window.matchMedia('(max-width:760px)');
  const LOOP = 18000;
  const STILL = 14000;
  const LAG = 130;             // illustrative one-way Transform delay, not a measurement
  const TRAVEL = LAG;
  const HOST = '#79b7ff';
  const PEER = '#ffb780';

  /* ---------------------------------------------------------------- timing */

  const clamp01 = value => (value < 0 ? 0 : value > 1 ? 1 : value);
  const seg = (t, from, to) => clamp01((t - from) / (to - from));
  const easeInOut = p => (p < 0.5 ? 2 * p * p : 1 - ((-2 * p + 2) ** 2) / 2);
  const easeOut = p => 1 - (1 - p) ** 3;
  const smooth = p => p * p * (3 - 2 * p);
  const mix = (a, b, p) => a + (b - a) * p;

  const BEAT = {
    aSelect: 1500,
    aDrag: [2300, 5600],
    aLeave: 6400,
    lock: [5900, 9400],
    bTry: [6900, 9000],
    bLeave: 9800,
    bSelect: 10400,
    bDrag: [10900, 13400],
    rest: 15400,
    reset: [16300, 17850],
  };

  const cubeX = (t) => {
    if (t < BEAT.aDrag[0]) return 0;
    if (t < BEAT.aDrag[1]) return mix(0, 2.4, easeInOut(seg(t, BEAT.aDrag[0], BEAT.aDrag[1])));
    if (t < BEAT.bDrag[0]) return 2.4;
    if (t < BEAT.bDrag[1]) return mix(2.4, 1.2, easeInOut(seg(t, BEAT.bDrag[0], BEAT.bDrag[1])));
    if (t < BEAT.reset[0]) return 1.2;
    return mix(1.2, 0, easeInOut(seg(t, BEAT.reset[0], BEAT.reset[1])));
  };

  const cubeYaw = (t) => {
    if (t <= BEAT.bDrag[0]) return 0;
    if (t <= BEAT.bDrag[1]) return mix(0, 0.34, easeInOut(seg(t, BEAT.bDrag[0], BEAT.bDrag[1])));
    if (t <= BEAT.reset[0]) return 0.34;
    return mix(0.34, 0, easeInOut(seg(t, BEAT.reset[0], BEAT.reset[1])));
  };

  const owner = (t) => {
    if (t < BEAT.aSelect || t >= BEAT.rest) return null;
    return t < BEAT.bSelect ? 'a' : 'b';
  };

  const locked = (t) => t >= BEAT.lock[0] && t < BEAT.lock[1];

  function packetsAt(t) {
    const out = [];
    const add = (from, to, start, end) => {
      for (let born = start; born < end; born += 300) {
        const age = t - born;
        if (age < 0 || age >= TRAVEL) continue;
        out.push({ from, to, born, p: age / TRAVEL });
      }
    };
    add('a', 'b', BEAT.aDrag[0], BEAT.aDrag[1]);
    add('b', 'a', BEAT.bDrag[0], BEAT.bDrag[1]);
    return out;
  }

  function pingsAt(t) {
    const out = [];
    const add = (to, start, end) => {
      for (let born = start; born < end; born += 300) {
        const age = t - (born + TRAVEL);
        if (age < 0 || age > 760) continue;
        out.push({ to, p: age / 760 });
      }
    };
    add('b', BEAT.aDrag[0], BEAT.aDrag[1]);
    add('a', BEAT.bDrag[0], BEAT.bDrag[1]);
    return out;
  }

  /* A cursor track is a list of keyframes in view-relative coordinates. The
     values are relative to the Cube's live position, so a pointer keyed to it
     rides the drag instead of drifting. */
  const cursorTrack = (t, keys) => {
    if (t < keys[0][0] || t > keys[keys.length - 1][0]) return null;
    for (let i = 0; i < keys.length - 1; i += 1) {
      const [t0, u0, v0] = keys[i];
      const [t1, u1, v1] = keys[i + 1];
      if (t < t0 || t > t1) continue;
      const p = smooth(seg(t, t0, t1));
      return { u: mix(u0, u1, p), v: mix(v0, v1, p) };
    }
    return null;
  };

  function cursorsAt(t, anchor) {
    const out = { a: null, b: null };
    const host = cursorTrack(t, [
      [1350, 0.96, 0.08],
      [2150, anchor.u + 0.01, anchor.v - 0.035],
      [BEAT.aLeave - 650, anchor.u + 0.01, anchor.v - 0.035],
      [BEAT.aLeave + 800, 0.02, 0.06],
    ]);
    if (host) out.a = host;
    const peer = cursorTrack(t, [
      [6150, 1.03, 0.56],
      [6850, anchor.u + 0.035, anchor.v + 0.06],
      [BEAT.bLeave - 500, anchor.u + 0.035, anchor.v + 0.06],
      [BEAT.bLeave + 320, 0.6, 1.03],
    ]);
    const peerDrag = cursorTrack(t, [
      [10100, 0.96, 0.08],
      [BEAT.bDrag[0], anchor.u + 0.035, anchor.v + 0.06],
      [BEAT.bDrag[1], anchor.u + 0.035, anchor.v + 0.06],
      [14500, 0.98, 0.08],
    ]);
    if (peer || peerDrag) out.b = peer || peerDrag;
    return out;
  }

  function stateAt(t) {
    return {
      t,
      x: cubeX(t),
      yaw: cubeYaw(t),
      owner: owner(t),
      locked: locked(t),
      packets: packetsAt(t),
      pings: pingsAt(t),
    };
  }

  /* ------------------------------------------------------------- geometry */

  const objectUnit = w => w * 0.114;
  const objectFloor = h => h * 0.755;
  const objectSize = (w, h) => Math.max(8, Math.min(h * 0.125, w * 0.058));

  function cubeFaces(cx, baseY, size, yaw) {
    const cos = Math.cos(yaw);
    const sin = Math.sin(yaw);
    const point = (x, y, z) => {
      const X = x * cos - z * sin;
      const Z = x * sin + z * cos;
      return [cx + (X - Z) * 0.866 * size, baseY - (y + 1) * size - (X + Z) * 0.5 * size];
    };
    return {
      top: [point(1, 1, 1), point(1, 1, -1), point(-1, 1, -1), point(-1, 1, 1)],
      right: [point(1, 1, 1), point(1, -1, 1), point(1, -1, -1), point(1, 1, -1)],
      left: [point(-1, 1, 1), point(-1, -1, 1), point(1, -1, 1), point(1, 1, 1)],
      centre: point(0, 0, 0),
    };
  }

  const poly = (ctx, points) => {
    ctx.beginPath();
    ctx.moveTo(points[0][0], points[0][1]);
    for (let i = 1; i < points.length; i += 1) ctx.lineTo(points[i][0], points[i][1]);
    ctx.closePath();
  };

  const line = (ctx, a, b) => {
    ctx.beginPath();
    ctx.moveTo(a[0], a[1]);
    ctx.lineTo(b[0], b[1]);
    ctx.stroke();
  };

  /* --------------------------------------------------------------- drawing */

  const backdrops = new Map();

  function backdrop(w, h, dpr) {
    const key = `${Math.round(w)}x${Math.round(h)}x${dpr}`;
    const cached = backdrops.get(key);
    if (cached) return cached;
    const canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.round(w * dpr));
    canvas.height = Math.max(1, Math.round(h * dpr));
    const ctx = canvas.getContext('2d');
    if (!ctx) return null;
    ctx.scale(dpr, dpr);

    const sky = ctx.createLinearGradient(0, 0, 0, h);
    sky.addColorStop(0, '#1b2025');
    sky.addColorStop(0.55, '#151a1e');
    sky.addColorStop(1, '#0e1216');
    ctx.fillStyle = sky;
    ctx.fillRect(0, 0, w, h);

    const light = ctx.createRadialGradient(w * 0.38, -h * 0.18, 0, w * 0.38, -h * 0.18, w * 0.82);
    light.addColorStop(0, 'rgba(156,192,226,.20)');
    light.addColorStop(0.45, 'rgba(156,192,226,.06)');
    light.addColorStop(1, 'rgba(156,192,226,0)');
    ctx.fillStyle = light;
    ctx.fillRect(0, 0, w, h);

    const horizon = h * 0.40;
    const band = ctx.createLinearGradient(0, horizon - h * 0.05, 0, horizon + h * 0.06);
    band.addColorStop(0, 'rgba(126,176,226,0)');
    band.addColorStop(0.5, 'rgba(126,176,226,.10)');
    band.addColorStop(1, 'rgba(126,176,226,0)');
    ctx.fillStyle = band;
    ctx.fillRect(0, horizon - h * 0.05, w, h * 0.11);

    const floor = ctx.createLinearGradient(0, horizon, 0, h);
    floor.addColorStop(0, 'rgba(120,150,180,.05)');
    floor.addColorStop(1, 'rgba(8,11,14,.55)');
    ctx.fillStyle = floor;
    ctx.fillRect(0, horizon, w, h - horizon);

    ctx.lineWidth = 1;
    const vanishX = w * 0.5;
    ctx.strokeStyle = 'rgba(150,180,210,.10)';
    for (let i = -7; i <= 7; i += 1) {
      line(ctx, [vanishX, horizon], [vanishX + i * (w * 0.22), h * 1.25]);
    }
    for (let i = 1; i <= 8; i += 1) {
      const y = horizon + (h - horizon) * (i / 8) ** 2.1;
      ctx.strokeStyle = `rgba(150,180,210,${(0.03 + i * 0.011).toFixed(3)})`;
      line(ctx, [0, y], [w, y]);
    }

    const vignette = ctx.createRadialGradient(w * 0.5, h * 0.52, w * 0.18, w * 0.5, h * 0.52, w * 0.8);
    vignette.addColorStop(0, 'rgba(0,0,0,0)');
    vignette.addColorStop(1, 'rgba(0,0,0,.42)');
    ctx.fillStyle = vignette;
    ctx.fillRect(0, 0, w, h);

    backdrops.set(key, canvas);
    if (backdrops.size > 8) backdrops.delete(backdrops.keys().next().value);
    return canvas;
  }

  /* The Scene view's own camera icon, parked in the corner of the viewport. */
  function drawCameraGizmo(ctx, w, h, size) {
    const x = w * 0.8;
    const y = h * 0.26;
    const s = size * 0.8;
    ctx.save();
    ctx.strokeStyle = 'rgba(150,180,210,.30)';
    ctx.lineWidth = 1;
    ctx.strokeRect(x - s, y - s * 0.5, s * 1.0, s);
    ctx.beginPath();
    ctx.moveTo(x + s * 0.05, y - s * 0.5);
    ctx.lineTo(x + s * 1.35, y - s * 0.85);
    ctx.lineTo(x + s * 1.35, y + s * 0.85);
    ctx.lineTo(x + s * 0.05, y + s * 0.5);
    ctx.closePath();
    ctx.stroke();
    ctx.beginPath();
    ctx.moveTo(x - s * 0.5, y + s * 0.5);
    ctx.lineTo(x - s * 0.5, y + s * 0.85);
    ctx.moveTo(x - s * 0.85, y + s * 0.85);
    ctx.lineTo(x - s * 0.15, y + s * 0.85);
    ctx.stroke();
    ctx.restore();
  }

  function drawSphere(ctx, cx, cy, r) {
    ctx.save();
    ctx.translate(cx, cy + r);
    ctx.scale(1, 0.3);
    const shadow = ctx.createRadialGradient(0, 0, 0, 0, 0, r * 2.3);
    shadow.addColorStop(0, 'rgba(0,0,0,.5)');
    shadow.addColorStop(1, 'rgba(0,0,0,0)');
    ctx.fillStyle = shadow;
    ctx.beginPath();
    ctx.arc(0, 0, r * 2.2, 0, Math.PI * 2);
    ctx.fill();
    ctx.restore();

    const body = ctx.createRadialGradient(cx - r * 0.36, cy - r * 0.46, r * 0.12, cx, cy, r * 1.05);
    body.addColorStop(0, '#94a3b0');
    body.addColorStop(0.55, '#5f6c78');
    body.addColorStop(1, '#2b333a');
    ctx.fillStyle = body;
    ctx.beginPath();
    ctx.arc(cx, cy, r, 0, Math.PI * 2);
    ctx.fill();

    ctx.strokeStyle = 'rgba(190,214,236,.22)';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.arc(cx, cy, r - 0.5, Math.PI * 0.86, Math.PI * 1.62);
    ctx.stroke();
  }

  function drawCube(ctx, faces, selected) {
    const surfaces = [
      ['left', ['#6d7a86', '#4c5863']],
      ['right', ['#4a555f', '#323b44']],
      ['top', ['#aab6c1', '#7f8c98']],
    ];
    for (const [name, [from, to]] of surfaces) {
      const points = faces[name];
      const xs = points.map(p => p[0]);
      const ys = points.map(p => p[1]);
      const gradient = ctx.createLinearGradient(Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys));
      gradient.addColorStop(0, from);
      gradient.addColorStop(1, to);
      ctx.fillStyle = gradient;
      poly(ctx, points);
      ctx.fill();
      ctx.strokeStyle = 'rgba(9,12,15,.55)';
      ctx.lineWidth = 1;
      ctx.stroke();
    }
    if (selected) {
      ctx.strokeStyle = 'rgba(156,192,226,.5)';
      ctx.lineWidth = 1.2;
      poly(ctx, faces.top);
      ctx.stroke();
    }
  }

  function drawBrackets(ctx, faces, colour) {
    const all = [...faces.top, ...faces.left, ...faces.right];
    const minX = Math.min(...all.map(p => p[0])) - 7;
    const maxX = Math.max(...all.map(p => p[0])) + 7;
    const minY = Math.min(...all.map(p => p[1])) - 7;
    const maxY = Math.max(...all.map(p => p[1])) + 7;
    const arm = Math.min(11, (maxX - minX) / 3);
    ctx.save();
    ctx.strokeStyle = colour;
    ctx.lineWidth = 1.6;
    ctx.lineCap = 'round';
    ctx.shadowColor = colour;
    ctx.shadowBlur = 8;
    const corners = [
      [minX, minY, 1, 1],
      [maxX, minY, -1, 1],
      [minX, maxY, 1, -1],
      [maxX, maxY, -1, -1],
    ];
    for (const [x, y, dx, dy] of corners) {
      line(ctx, [x, y], [x + arm * dx, y]);
      line(ctx, [x, y], [x, y + arm * dy]);
    }
    ctx.restore();
  }

  function drawGizmo(ctx, centre, size) {
    const length = size * 2.15;
    const axes = [
      [0, -1, '#86b48a'],
      [0.866, 0.5, '#cf7a74'],
      [-0.866, 0.5, '#7d9cc8'],
    ];
    ctx.save();
    ctx.lineCap = 'round';
    ctx.lineWidth = 1.5;
    for (const [dx, dy, colour] of axes) {
      const tip = [centre[0] + dx * length, centre[1] + dy * length];
      ctx.strokeStyle = colour;
      line(ctx, centre, tip);
      const head = 4.4;
      ctx.beginPath();
      ctx.moveTo(tip[0], tip[1]);
      ctx.lineTo(tip[0] - dx * head - dy * head * 0.5, tip[1] - dy * head + dx * head * 0.5);
      ctx.lineTo(tip[0] - dx * head + dy * head * 0.5, tip[1] - dy * head - dx * head * 0.5);
      ctx.closePath();
      ctx.fillStyle = colour;
      ctx.fill();
    }
    ctx.restore();
  }

  function drawLock(ctx, at, colour) {
    ctx.save();
    ctx.translate(at[0], at[1]);
    ctx.fillStyle = 'rgba(12,16,20,.86)';
    ctx.strokeStyle = colour;
    ctx.lineWidth = 1.2;
    ctx.beginPath();
    ctx.roundRect(-7, -2, 14, 11, 3);
    ctx.fill();
    ctx.stroke();
    ctx.beginPath();
    ctx.arc(0, -2, 3.4, Math.PI, 0);
    ctx.stroke();
    ctx.restore();
  }

  function drawCursor(ctx, at, colour, letter, blocked) {
    ctx.save();
    ctx.translate(at[0], at[1]);
    ctx.shadowColor = 'rgba(0,0,0,.55)';
    ctx.shadowBlur = 6;
    ctx.beginPath();
    ctx.moveTo(0, 0);
    ctx.lineTo(0, 13.4);
    ctx.lineTo(3.7, 9.9);
    ctx.lineTo(6.5, 15.4);
    ctx.lineTo(9, 14.2);
    ctx.lineTo(6.1, 8.7);
    ctx.lineTo(10.9, 8.5);
    ctx.closePath();
    ctx.fillStyle = colour;
    ctx.fill();
    ctx.shadowBlur = 0;
    ctx.strokeStyle = 'rgba(8,11,14,.5)';
    ctx.lineWidth = 1;
    ctx.stroke();

    const label = blocked ? '\u2298' : letter;
    ctx.font = '600 9px ui-sans-serif,system-ui,sans-serif';
    ctx.textBaseline = 'middle';
    const width = Math.max(14, ctx.measureText(label).width + 8);
    ctx.beginPath();
    ctx.roundRect(11, 12, width, 14, 7);
    ctx.fillStyle = colour;
    ctx.fill();
    ctx.fillStyle = '#10151a';
    ctx.fillText(label, 11 + (width - ctx.measureText(label).width) / 2, 19.4);
    ctx.restore();
  }

  function drawPing(ctx, at, p, colour) {
    ctx.save();
    ctx.globalAlpha = (1 - p) * 0.6;
    ctx.strokeStyle = colour;
    ctx.lineWidth = 1.4;
    ctx.beginPath();
    ctx.arc(at[0], at[1], 9 + 30 * easeOut(p), 0, Math.PI * 2);
    ctx.stroke();
    ctx.restore();
  }

  /* Draws one Editor view and returns where its Cube landed, in view pixels,
     so the sync beam can be anchored to the real thing. */
  function paintView(canvas, state, which, xValue) {
    const w = canvas.clientWidth;
    const h = canvas.clientHeight;
    if (!w || !h) return null;
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const width = Math.round(w * dpr);
    const height = Math.round(h * dpr);
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
    }
    const ctx = canvas.getContext('2d');
    if (!ctx) return null;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const base = backdrop(w, h, dpr);
    if (base) ctx.drawImage(base, 0, 0, w, h);

    const size = objectSize(w, h);
    const floorY = objectFloor(h);
    const unit = objectUnit(w);
    const cubeCx = w * 0.5 + (xValue - 1.05) * unit;
    const sphereCx = w * 0.5 - 2.6 * unit;
    const sphereR = size * 0.86;

    const pool = ctx.createRadialGradient(cubeCx, floorY, 0, cubeCx, floorY, size * 3.4);
    pool.addColorStop(0, 'rgba(126,176,226,.13)');
    pool.addColorStop(1, 'rgba(126,176,226,0)');
    ctx.save();
    ctx.translate(cubeCx, floorY * 0.92);
    ctx.scale(1, 0.42);
    ctx.fillStyle = pool;
    ctx.beginPath();
    ctx.arc(0, 0, size * 3.4, 0, Math.PI * 2);
    ctx.fill();
    ctx.restore();

    drawCameraGizmo(ctx, w, h, size);
    drawSphere(ctx, sphereCx, floorY - sphereR, sphereR);

    ctx.save();
    ctx.translate(cubeCx, floorY);
    ctx.scale(1, 0.3);
    const shadow = ctx.createRadialGradient(0, 0, 0, 0, 0, size * 2.4);
    shadow.addColorStop(0, 'rgba(0,0,0,.5)');
    shadow.addColorStop(1, 'rgba(0,0,0,0)');
    ctx.fillStyle = shadow;
    ctx.beginPath();
    ctx.arc(0, 0, size * 2.2, 0, Math.PI * 2);
    ctx.fill();
    ctx.restore();

    const faces = cubeFaces(cubeCx, floorY, size, state.yaw);
    const selected = state.owner !== null;
    drawCube(ctx, faces, selected);
    if (selected) drawBrackets(ctx, faces, state.owner === which ? HOST : 'rgba(156,192,226,.5)');
    if (state.owner === which) drawGizmo(ctx, faces.centre, size);
    if (state.locked && which === 'b') {
      drawLock(ctx, [faces.centre[0] + size * 1.5, faces.centre[1] - size * 0.1], PEER);
    }

    for (const ping of state.pings) {
      if (ping.to !== which) continue;
      drawPing(ctx, faces.centre, ping.p, which === 'a' ? HOST : PEER);
    }

    const cursors = state.manual ? {} : cursorsAt(state.t, { u: cubeCx / w, v: (floorY - size) / h });
    const cursor = cursors[which];
    if (cursor) {
      drawCursor(ctx, [cursor.u * w, cursor.v * h], which === 'a' ? HOST : PEER, which.toUpperCase(), which === 'b' && state.locked && state.t >= BEAT.bTry[0] && state.t < BEAT.bTry[1]);
    }

    return { cx: cubeCx, cy: faces.centre[1], w, h };
  }

  /* ---------------------------------------------------------------- the rig */

  const boxes = { a: null, b: null };

  function measure() {
    if (!beamCanvas) return;
    const rigRect = rig.getBoundingClientRect();
    if (!rigRect.width || !rigRect.height) return;
    for (const key of ['a', 'b']) {
      const rect = canvases[key].getBoundingClientRect();
      boxes[key] = {
        left: rect.left - rigRect.left,
        top: rect.top - rigRect.top,
        w: rect.width,
        h: rect.height,
      };
    }
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const width = Math.round(rigRect.width);
    const height = Math.round(rigRect.height);
    if (beamCanvas.width !== Math.round(width * dpr) || beamCanvas.height !== Math.round(height * dpr)) {
      beamCanvas.width = Math.round(width * dpr);
      beamCanvas.height = Math.round(height * dpr);
      beamCanvas.style.width = `${width}px`;
      beamCanvas.style.height = `${height}px`;
    }
  }

  function paintBeam(state, anchors) {
    if (!beamCanvas || NARROW.matches || !anchors.a || !anchors.b) return;
    const ctx = beamCanvas.getContext('2d');
    if (!ctx) return;
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const w = beamCanvas.width / dpr;
    const h = beamCanvas.height / dpr;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const from = { x: anchors.a.left + anchors.a.point.cx, y: anchors.a.top + anchors.a.point.cy };
    const to = { x: anchors.b.left + anchors.b.point.cx, y: anchors.b.top + anchors.b.point.cy };
    const ctrl = { x: (from.x + to.x) / 2, y: Math.min(from.y, to.y) - 62 };
    const pointAt = (p) => {
      const q = 1 - p;
      return {
        x: q * q * from.x + 2 * q * p * ctrl.x + p * p * to.x,
        y: q * q * from.y + 2 * q * p * ctrl.y + p * p * to.y,
      };
    };

    ctx.save();
    const path = ctx.createLinearGradient(from.x, from.y, to.x, to.y);
    path.addColorStop(0, 'rgba(156,192,226,.05)');
    path.addColorStop(0.5, 'rgba(156,192,226,.34)');
    path.addColorStop(1, 'rgba(156,192,226,.05)');
    ctx.strokeStyle = path;
    ctx.lineWidth = 1.2;
    ctx.setLineDash([2, 8]);
    ctx.beginPath();
    ctx.moveTo(from.x, from.y);
    ctx.quadraticCurveTo(ctrl.x, ctrl.y, to.x, to.y);
    ctx.stroke();
    ctx.restore();

    for (const packet of state.packets) {
      const p = packet.from === 'a' ? packet.p : 1 - packet.p;
      const point = pointAt(p);
      const colour = packet.from === 'a' ? HOST : PEER;
      const glow = ctx.createRadialGradient(point.x, point.y, 0, point.x, point.y, 14);
      glow.addColorStop(0, `${colour}cc`);
      glow.addColorStop(1, `${colour}00`);
      ctx.fillStyle = glow;
      ctx.beginPath();
      ctx.arc(point.x, point.y, 14, 0, Math.PI * 2);
      ctx.fill();
      ctx.fillStyle = '#f2f7fb';
      ctx.beginPath();
      ctx.arc(point.x, point.y, 1.9, 0, Math.PI * 2);
      ctx.fill();
    }
  }

  /* -------------------------------------------------------------- the page */

  let frame = 0;
  let paused = false;
  let visible = true;
  let started = false;
  let last = 0;
  let elapsed = 0;
  let manual = null;
  let drag = null;
  const cubePoints = { a: null, b: null };

  function setReadout(key, value, blocked) {
    const node = readouts[key];
    if (!node) return;
    const field = node.querySelector('[data-axis="x"]');
    const text = value.toFixed(2);
    if (field && field.textContent !== text) {
      field.textContent = text;
      node.dataset.tick = 'true';
      window.clearTimeout(node.tickTimer);
      node.tickTimer = window.setTimeout(() => { node.dataset.tick = 'false'; }, 220);
    }
    if (key === 'b') node.dataset.blocked = blocked ? 'true' : 'false';
  }

  function setTree(state) {
    for (const row of trees) {
      row.dataset.selected = state.owner ? 'true' : 'false';
      row.dataset.locked = state.locked ? 'true' : 'false';
    }
  }

  function render(t) {
    const state = stateAt(t);
    // Keep the receiver delayed until the final update has arrived, including rotation.
    const aReceiving = t >= BEAT.bDrag[0] && t < BEAT.bDrag[1] + LAG;
    const bReceiving = t >= BEAT.aDrag[0] && t < BEAT.aDrag[1] + LAG;
    const aTime = aReceiving ? t - LAG : t;
    const bTime = bReceiving ? t - LAG : t;
    if (manual) Object.assign(state, {
      manual: true, owner: manual.owner, locked: false, packets: [], pings: [],
    });
    const aX = manual?.x ?? cubeX(aTime);
    const bX = manual?.x ?? cubeX(bTime);
    const host = paintView(canvases.a, { ...state, yaw: manual ? 0 : cubeYaw(aTime) }, 'a', aX);
    const peer = paintView(canvases.b, { ...state, yaw: manual ? 0 : cubeYaw(bTime) }, 'b', bX);
    cubePoints.a = host;
    cubePoints.b = peer;
    if (position) position.value = String(Math.round(aX * 10) / 10);
    setReadout('a', aX, false);
    setReadout('b', bX, state.locked);
    setTree(state);
    paintBeam(state, {
      a: host && boxes.a ? { ...boxes.a, point: host } : null,
      b: peer && boxes.b ? { ...boxes.b, point: peer } : null,
    });
  }

  function loop(now) {
    frame = 0;
    if (!last) last = now;
    const delta = Math.min(64, now - last);
    last = now;
    if (canAnimate()) {
      elapsed = (elapsed + delta) % LOOP;
      render(elapsed);
      frame = window.requestAnimationFrame(loop);
    }
  }

  const canAnimate = () => !paused && visible && !document.hidden && !REDUCED.matches;

  function play() {
    if (frame || !canAnimate()) return;
    last = 0;
    frame = window.requestAnimationFrame(loop);
  }

  function stop() {
    if (frame) window.cancelAnimationFrame(frame);
    frame = 0;
  }

  const pauseLabel = toggle?.getAttribute('aria-label') || 'Pause the scene';
  const playLabel = toggle?.dataset.playLabel || 'Play the scene';
  function setPaused(value) {
    paused = value;
    if (toggle) {
      toggle.setAttribute('aria-pressed', String(paused));
      toggle.setAttribute('aria-label', paused ? playLabel : pauseLabel);
    }
    if (paused) stop();
    else play();
  }
  function resumeScene() {
    manual = null;
    render(elapsed);
    setPaused(false);
  }
  if (toggle) toggle.addEventListener('click', () => paused ? resumeScene() : setPaused(true));

  function moveCube(value, ownerId) {
    manual = { x: Math.min(2.4, Math.max(0, value)), owner: ownerId };
    setPaused(true);
    render(elapsed);
  }

  if (position && controls) {
    controls.hidden = false;
    position.addEventListener('focus', () => setPaused(true));
    position.addEventListener('input', () => moveCube(position.valueAsNumber, manual?.owner ?? 'a'));
    // Delegate from the stage so the decorative overlays never take the grab.
    stage.addEventListener('pointerdown', event => {
      if (event.button !== 0 || !event.isPrimary || drag) return;
      const source = event.target.closest?.('[data-hero-window]');
      const key = source?.dataset.heroWindow;
      const point = cubePoints[key];
      if (!point) return;
      const bounds = canvases[key].getBoundingClientRect();
      const u = bounds.width / point.w;
      const v = bounds.height / point.h;
      const x = event.clientX - bounds.left - point.cx * u;
      const y = event.clientY - bounds.top - point.cy * v;
      const radius = Math.max(event.pointerType === 'touch' ? 24 : 14, objectSize(point.w, point.h) * 1.65);
      if (!u || !v || Math.abs(x) > radius * u || Math.abs(y) > radius * v) return;
      const start = Number(readouts[key]?.querySelector('[data-axis="x"]')?.textContent);
      if (!Number.isFinite(start)) return;
      drag = { id: event.pointerId, owner: key, origin: event.clientX, start, unit: objectUnit(bounds.width) };
      stage.setPointerCapture(event.pointerId);
      stage.dataset.dragging = 'true';
      moveCube(start, key);
    });
    stage.addEventListener('pointermove', event => {
      if (drag?.id !== event.pointerId) return;
      moveCube(drag.start + (event.clientX - drag.origin) / drag.unit, drag.owner);
    });
    const endDrag = event => {
      if (drag?.id !== event.pointerId) return;
      drag = null;
      delete stage.dataset.dragging;
    };
    for (const event of ['pointerup', 'pointercancel', 'lostpointercapture']) {
      stage.addEventListener(event, endDrag);
    }
  }

  /* Pointer parallax: a few tenths of a degree, damped, fine pointers only. */
  if (window.matchMedia('(hover:hover) and (pointer:fine)').matches) {
    let targetX = 0;
    let targetY = 0;
    let currentX = 0;
    let currentY = 0;
    let settling = false;
    const settle = () => {
      if (!canAnimate()) { settling = false; return; }
      currentX += (targetX - currentX) * 0.12;
      currentY += (targetY - currentY) * 0.12;
      rig.style.setProperty('--stage-ry', `${currentX.toFixed(2)}deg`);
      rig.style.setProperty('--stage-rx', `${currentY.toFixed(2)}deg`);
      if (Math.abs(targetX - currentX) > 0.02 || Math.abs(targetY - currentY) > 0.02) {
        window.requestAnimationFrame(settle);
      } else {
        settling = false;
      }
    };
    const push = () => {
      if (!canAnimate() || settling) return;
      settling = true;
      window.requestAnimationFrame(settle);
    };
    stage.addEventListener('pointermove', (event) => {
      const box = rig.getBoundingClientRect();
      if (!box.width || drag) return;
      targetX = ((event.clientX - box.left) / box.width - 0.5) * 3.2;
      targetY = -((event.clientY - box.top) / box.height - 0.5) * 2.2;
      push();
    });
    stage.addEventListener('pointerleave', () => {
      targetX = 0;
      targetY = 0;
      push();
    });
  }

  if ('IntersectionObserver' in window) {
    new IntersectionObserver((entries) => {
      visible = entries.some(entry => entry.isIntersecting);
      if (visible) play();
      else stop();
    }, { threshold: 0.05 }).observe(stage);
  }

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) stop();
    else if (visible) play();
  });

  window.addEventListener('resize', () => {
    window.clearTimeout(stage.resizeTimer);
    stage.resizeTimer = window.setTimeout(() => {
      backdrops.clear();
      measure();
      render(elapsed);
    }, 120);
  });

  REDUCED.addEventListener?.('change', () => {
    if (REDUCED.matches) {
      stop();
      elapsed = STILL;
      render(elapsed);
    } else {
      play();
    }
  });

  // The capture is genuine Unity footage. Keep its native controls, use the
  // same recording reframed for narrow screens, and never autoplay if paused
  // by the reader or if reduced motion is enabled.
  const proof = document.querySelector('[data-teamforge-proof-video]');
  if (proof && scriptUrl) {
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
  }

  const firstPaint = () => {
    measure();
    elapsed = REDUCED.matches ? STILL : 0;
    render(elapsed);
    started = true;
    play();
  };

  if (document.readyState === 'complete') firstPaint();
  else window.addEventListener('load', firstPaint, { once: true });
  document.fonts?.ready?.then(() => { measure(); render(elapsed); }).catch(() => {});

  /* Exposed for the design tests and for hand-checking one frame. */
  window.__teamforgeStage = {
    seek(seconds) {
      manual = null;
      elapsed = Math.max(0, Math.min(LOOP - 1, seconds * 1000));
      setPaused(true);
      render(elapsed);
    },
    play() {
      resumeScene();
    },
    started: () => started,
    frames: () => stateAt(elapsed),
  };
})();
