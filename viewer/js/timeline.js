// The timeline: thread tracks with a flame chart each, an instruction lane, a ruler and markers.
// Every animation frame rebuilds the visible rectangle list from the loaded blocks (culling by level, block,
// time and row), uploads it to the GPU in one buffer and draws it with one instanced call; text goes on a
// 2D overlay. Work is proportional to what is on screen, not to the trace size.

import { RectRenderer } from './gl.js';
import { FLAG_JIT, FLAG_KERNEL, REASONS } from './data.js';
import { colorFor, formatDuration, formatTime, INSTRUCTION_COLORS, labelVariants, niceStep } from './format.js';

const RULER = 26;
const HEADER = 22;
const LANE = 18;
const ROW = 18;
const TRACK_GAP = 6;
const LABEL_MIN_PX = 28;
const MIN_RECT_PX = 0.35;
const LANE_MAX_NS_PER_PX = 400;        // show the instruction lane below this zoom level
const BACKGROUND = [0.075, 0.08, 0.09];
const COLORS = {
  header: pack(34, 37, 43), headerHover: pack(44, 48, 56), lane: pack(24, 26, 30), laneBranch: pack(80, 86, 98),
  error: pack(240, 70, 70), loss: pack(255, 160, 40), annotation: pack(90, 200, 255), cursor: pack(255, 255, 255, 120),
  range: pack(90, 160, 255, 50),
};

function pack(r, g, b, a = 255) { return ((a << 24) | (b << 16) | (g << 8) | r) >>> 0; }

export class Timeline {
  constructor(root, data, callbacks) {
    this.root = root;
    this.data = data;
    this.callbacks = callbacks;
    this.glCanvas = root.querySelector('canvas.gl');
    this.overlay = root.querySelector('canvas.overlay');
    this.ctx = this.overlay.getContext('2d');
    this.renderer = new RectRenderer(this.glCanvas);

    this.t0 = data.start;
    this.t1 = data.end;
    this.scrollY = 0;
    this.tracks = data.threads.map(thread => ({ thread, collapsed: thread.frames < 50 && data.threads.length > 1, y: 0, height: 0 }));
    this.selection = null;
    this.highlight = null;        // Uint8Array by name id, or null
    this.highlightLabel = '';
    this.annotations = [];        // {tid, start, end, text, color}
    this.colors = new Uint32Array(data.names.length);
    this.labelCache = new Map();
    this.visible = [];            // hit-test entries
    this.hover = null;
    this.mouse = null;
    this.dirty = true;
    this.keys = new Set();
    this.stats = { rects: 0, buildMs: 0, frameMs: 0, fps: 0 };
    this.frameTimes = [];

    data.onLoaded = () => this.invalidate();
    this.resizeObserver = new ResizeObserver(() => this.resize());
    this.resizeObserver.observe(root);
    this.resize();
    this.layout();
    this.bindInput();
    this.loop = this.loop.bind(this);
    requestAnimationFrame(this.loop);
  }

  // ----- view -----

  invalidate() { this.dirty = true; }

  setView(t0, t1, animate = false) {
    const minSpan = 0.05; // 50 ps: deeper than one instruction
    if (t1 - t0 < minSpan) { const c = (t0 + t1) / 2; t0 = c - minSpan / 2; t1 = c + minSpan / 2; }
    if (animate) { this.animation = { from: [this.t0, this.t1], to: [t0, t1], start: performance.now() }; }
    else { this.t0 = t0; this.t1 = t1; this.animation = null; }
    this.invalidate();
    this.callbacks.onViewChanged?.();
  }

  zoomAt(px, factor) {
    const t = this.t0 + px * this.nsPerPx();
    this.setView(t - (t - this.t0) * factor, t + (this.t1 - t) * factor);
  }

  panPx(dx) {
    const d = dx * this.nsPerPx();
    this.setView(this.t0 + d, this.t1 + d);
  }

  fitAll() {
    const pad = (this.data.end - this.data.start) * 0.01;
    this.setView(this.data.start - pad, this.data.end + pad, true);
  }

  zoomTo(start, end, tid) {
    const pad = Math.max((end - start) * 0.08, 0.5);
    this.setView(start - pad, end + pad, true);
    if (tid !== undefined) this.scrollToTrack(tid);
  }

  scrollToTrack(tid, depth = 0) {
    const track = this.tracks.find(t => t.thread.tid === tid);
    if (!track) return;
    if (track.collapsed) { track.collapsed = false; this.layout(); }
    const y = track.y + HEADER + LANE + depth * ROW;
    if (y < this.scrollY + RULER || y > this.scrollY + this.height - 60) this.scrollY = Math.max(0, y - this.height / 3);
    this.clampScroll();
    this.invalidate();
  }

  nsPerPx() { return (this.t1 - this.t0) / this.width; }

  setHighlight(nameIds, label) {
    if (!nameIds) { this.highlight = null; this.highlightLabel = ''; }
    else {
      const h = new Uint8Array(this.data.names.length);
      for (const id of nameIds) h[id] = 1;
      this.highlight = h;
      this.highlightLabel = label ?? '';
    }
    this.invalidate();
  }

  select(entry) {
    this.selection = entry;
    this.invalidate();
    this.callbacks.onSelect?.(entry);
  }

  // ----- layout -----

  resize() {
    const rect = this.root.getBoundingClientRect();
    this.width = Math.max(1, rect.width);
    this.height = Math.max(1, rect.height);
    this.dpr = window.devicePixelRatio || 1;
    for (const canvas of [this.glCanvas, this.overlay]) {
      canvas.width = Math.round(this.width * this.dpr);
      canvas.height = Math.round(this.height * this.dpr);
      canvas.style.width = `${this.width}px`;
      canvas.style.height = `${this.height}px`;
    }
    this.ctx.font = '11px ui-sans-serif, system-ui, -apple-system, Segoe UI, sans-serif';
    this.charWidth = this.ctx.measureText('abcdefghijklmnopqrstuvwxyzABCDEFGH::()').width / 38;
    this.invalidate();
  }

  layout() {
    let y = RULER;
    for (const track of this.tracks) {
      track.y = y;
      track.height = HEADER + (track.collapsed ? 0 : LANE + (track.thread.maxDepth + 1) * ROW);
      y += track.height + TRACK_GAP;
    }
    this.contentHeight = y;
    this.clampScroll();
    this.invalidate();
  }

  clampScroll() {
    this.scrollY = Math.max(0, Math.min(this.scrollY, Math.max(0, this.contentHeight - this.height + 40)));
  }

  // ----- frame loop -----

  loop(now) {
    requestAnimationFrame(this.loop);
    this.applyKeys(now);
    if (this.animation) {
      const k = Math.min(1, (now - this.animation.start) / 220);
      const e = 1 - (1 - k) ** 3;
      // Interpolate in log space for the span so zooms feel uniform.
      const [a0, a1] = this.animation.from, [b0, b1] = this.animation.to;
      const sa = a1 - a0, sb = b1 - b0;
      const span = Math.exp(Math.log(sa) + (Math.log(sb) - Math.log(sa)) * e);
      const ca = (a0 + a1) / 2, cb = (b0 + b1) / 2;
      const center = ca + (cb - ca) * e;
      this.t0 = center - span / 2; this.t1 = center + span / 2;
      if (k >= 1) this.animation = null;
      this.dirty = true;
      this.callbacks.onViewChanged?.();
    }
    if (!this.dirty) return;
    this.dirty = false;
    const start = performance.now();
    this.render();
    const end = performance.now();
    this.stats.buildMs = end - start;
    this.frameTimes.push(end);
    while (this.frameTimes.length && this.frameTimes[0] < end - 1000) this.frameTimes.shift();
    this.stats.fps = this.frameTimes.length;
    this.callbacks.onStats?.(this.stats);
  }

  applyKeys(now) {
    if (this.keys.size === 0) { this.lastKeyTime = undefined; return; }
    const dt = Math.min(50, now - (this.lastKeyTime ?? now));
    this.lastKeyTime = now;
    if (dt <= 0) return;
    const speed = dt / 16;
    const center = this.mouse ? this.mouse.x : this.width / 2;
    if (this.keys.has('w')) this.zoomAt(center, Math.pow(0.92, speed));
    if (this.keys.has('s')) this.zoomAt(center, Math.pow(1 / 0.92, speed));
    if (this.keys.has('a')) this.panPx(-12 * speed);
    if (this.keys.has('d')) this.panPx(12 * speed);
  }

  render() {
    const r = this.renderer;
    const ctx = this.ctx;
    const W = this.width, H = this.height;
    const nsPerPx = this.nsPerPx();
    const t0 = this.t0, t1 = this.t1;
    r.begin();
    this.visible = [];
    const labels = [];
    ctx.setTransform(this.dpr, 0, 0, this.dpr, 0, 0);
    ctx.clearRect(0, 0, W, H);
    let rects = 0;

    for (const track of this.tracks) {
      const top = track.y - this.scrollY;
      if (top > H || top + track.height < RULER) continue;
      const thread = track.thread;
      const hovered = this.hover?.header === track;
      r.push(0, top, W, HEADER, hovered ? COLORS.headerHover : COLORS.header);
      labels.push({ header: track, y: top });

      if (track.collapsed) continue;
      const laneTop = top + HEADER;
      r.push(0, laneTop, W, LANE, COLORS.lane);
      if (thread.branchFile && nsPerPx < LANE_MAX_NS_PER_PX) this.drawInstructionLane(track, laneTop, labels);

      const rowsTop = laneTop + LANE;
      const firstRow = Math.max(0, Math.floor((RULER - rowsTop) / ROW));
      const lastRow = Math.min(thread.maxDepth, Math.floor((H - rowsTop) / ROW));
      if (lastRow < firstRow) continue;

      // Levels whose frames can be >= MIN_RECT_PX wide at this zoom.
      const maxLevel = Math.floor(1 + Math.log2(thread.levelZeroSpan / (this.data.manifest.pixelsPerSpan * MIN_RECT_PX * nsPerPx)));
      for (let level = 0; level < thread.levels.length && level <= maxLevel; level++) {
        const blocks = thread.levels[level];
        if (!blocks) continue;
        const reach = thread.maxDuration[level];
        for (const block of blocks) {
          if (block.start > t1 || block.maxEnd < t0) continue;
          const frames = this.data.frameBlock(thread, block);
          if (!frames) continue;
          let i = level === 0 ? 0 : frames.lowerBound(t0 - reach);
          const f64 = frames.f64;
          for (; i < frames.count; i++) {
            const start = f64[i * 4];
            if (start > t1) break;
            const duration = f64[i * 4 + 1];
            if (start + duration < t0) continue;
            const depth = frames.u16[i * 16 + 14];
            if (depth < firstRow || depth > lastRow) continue;
            let w = duration / nsPerPx;
            if (w < MIN_RECT_PX) continue;
            let x = (start - t0) / nsPerPx;
            if (x < -2) { w += x + 2; x = -2; }
            if (w > W + 4) w = W + 4;
            if (w < 1) w = 1;
            const y = rowsTop + depth * ROW;
            const name = frames.u32[i * 8 + 4];
            let color = this.colors[name];
            if (color === 0) color = this.colors[name] = colorFor(this.data.names[name], (frames.u8[i * 32 + 30] & FLAG_JIT) !== 0);
            const frameId = frames.u32[i * 8 + 5];
            const selected = this.selection && this.selection.tid === thread.tid && this.selection.frameId === frameId;
            const style = selected ? 1 : (this.highlight && !this.highlight[name] ? 2 : 0);
            r.push(x, y, w, ROW - 1, color, style);
            rects++;
            this.visible.push(frames, i, track);
            if (w >= LABEL_MIN_PX) labels.push({ x, y, w, name, dim: style === 2 });
          }
        }
      }
    }

    this.drawMarkers(r);
    this.drawAnnotations(r, labels);
    if (this.mouse && this.mouse.y > RULER) r.push(this.mouse.x, RULER, 1, H - RULER, COLORS.cursor);
    if (this.rangeSelect) {
      const a = (this.rangeSelect.a - t0) / nsPerPx, b = (this.rangeSelect.b - t0) / nsPerPx;
      r.push(Math.min(a, b), RULER, Math.abs(b - a), H - RULER, COLORS.range);
    }
    r.push(0, 0, W, RULER, COLORS.header);
    r.draw(W, H, this.dpr, BACKGROUND);
    this.drawLabels(labels);
    this.drawRuler();
    this.stats.rects = rects;
  }

  /** Executed code, from branch records: one rect per straight-line block, or per instruction when zoomed in. */
  drawInstructionLane(track, laneTop, labels) {
    const thread = track.thread;
    const nsPerPx = this.nsPerPx();
    const chunks = thread.branchChunks;
    if (!chunks.length) return;
    let c = upperBound(chunks, this.t0, e => e[0 + 1]) - 1;
    if (c < 0) c = 0;
    const code = this.data.loadCode();
    let lastPixel = -Infinity;
    for (; c < chunks.length && chunks[c][1] <= this.t1; c++) {
      const chunk = this.data.branchChunk(thread, c);
      if (!chunk) continue;
      const next = c + 1 < chunks.length ? this.data.branchChunk(thread, c + 1) : null;
      let i = Math.max(0, chunk.lowerBound(this.t0) - 1);
      for (; i < chunk.count; i++) {
        const a = chunk.f64[i * 2];
        if (a > this.t1) break;
        const b = i + 1 < chunk.count ? chunk.f64[(i + 1) * 2] : next ? next.f64[0] : a + nsPerPx;
        if (b < this.t0) continue;
        const x0 = (a - this.t0) / nsPerPx;
        const x1 = (b - this.t0) / nsPerPx;
        const block = chunk.u32[i * 4 + 2];
        const count = code && block ? code.count(block) : 0;
        if (code && count && (x1 - x0) / count >= 3) {
          // Individual instructions, spread evenly over the block's time.
          const first = code.first(block);
          const step = (x1 - x0) / count;
          for (let k = 0; k < count; k++) {
            const j = first + k;
            const kind = code.insnU8[j * 8 + 3];
            const x = x0 + k * step;
            if (x + step < 0 || x > this.width) continue;
            this.renderer.push(x, laneTop + 1, Math.max(1, step - 1), LANE - 2, INSTRUCTION_COLORS[kind] ?? INSTRUCTION_COLORS[0]);
            if (step >= 46) labels.push({ x, y: laneTop + 1, w: step - 1, text: code.text[code.insnU32[j * 2 + 1]], mono: true });
          }
          lastPixel = x1;
          continue;
        }
        // Merge sub-pixel blocks: draw at most one rect per pixel column.
        if (Math.floor(x1) <= lastPixel) continue;
        const x = Math.max(x0, lastPixel);
        lastPixel = Math.floor(x1);
        let color = COLORS.laneBranch;
        if (code && block) {
          const name = code.name(block);
          color = this.colors[name] || (this.colors[name] = colorFor(this.data.names[name], false));
        }
        this.renderer.push(x, laneTop + 1, Math.max(1, x1 - x), LANE - 2, color);
        if (x1 - x >= 60 && code && block) labels.push({ x, y: laneTop + 1, w: x1 - x, name: code.name(block) });
      }
    }
  }

  drawMarkers(r) {
    const markers = this.data.markers;
    const nsPerPx = this.nsPerPx();
    for (const track of this.tracks) {
      const top = track.y - this.scrollY;
      if (top > this.height || top + HEADER < RULER) continue;
      for (const [tid, time] of markers.decodeErrors) {
        if (tid !== track.thread.tid || time < this.t0 || time > this.t1) continue;
        r.push((time - this.t0) / nsPerPx - 1, top + 2, 3, HEADER - 4, COLORS.error);
      }
      for (const [tid, time] of markers.auxLoss) {
        if (tid !== track.thread.tid || time < this.t0 || time > this.t1) continue;
        r.push((time - this.t0) / nsPerPx - 1, top + 2, 3, HEADER - 4, COLORS.loss);
      }
    }
  }

  drawAnnotations(r, labels) {
    const nsPerPx = this.nsPerPx();
    for (const a of this.annotations) {
      const track = this.tracks.find(t => t.thread.tid === a.tid);
      const top = track ? track.y - this.scrollY : RULER;
      const height = track ? track.height : this.height;
      const x0 = (a.start - this.t0) / nsPerPx, x1 = (a.end - this.t0) / nsPerPx;
      if (x1 < 0 || x0 > this.width) continue;
      r.push(x0, top, Math.max(2, x1 - x0), height, (COLORS.annotation & 0x00ffffff) | (40 << 24));
      r.push(x0, top, 2, height, COLORS.annotation);
      labels.push({ x: x0 + 4, y: top + (track ? HEADER + LANE + 1 : 3), w: Math.max(400, x1 - x0), text: `✎ ${a.text}`, annotation: true });
    }
  }

  drawLabels(labels) {
    const ctx = this.ctx;
    ctx.textBaseline = 'middle';
    const cw = this.charWidth;
    for (const label of labels) {
      if (label.header) { this.drawHeader(label.header, label.y); continue; }
      const maxChars = Math.floor((label.w - 6) / cw);
      if (maxChars < 2) continue;
      let text = label.text;
      if (text === undefined) {
        let variants = this.labelCache.get(label.name);
        if (!variants) { variants = labelVariants(this.data.names[label.name]); this.labelCache.set(label.name, variants); }
        text = variants.find(v => v.length <= maxChars) ?? variants[2];
      }
      if (label.mono && text.length > maxChars) {
        // Instruction: fall back to the mnemonic ('mov'), the full text is in the tooltip.
        const space = text.indexOf(' ');
        if (space > 0 && space <= maxChars) text = text.slice(0, space);
      }
      if (text.length > maxChars) text = text.slice(0, Math.max(1, maxChars - 1)) + '…';
      ctx.fillStyle = label.annotation ? '#9fe3ff' : label.dim ? 'rgba(255,255,255,0.35)' : label.mono ? '#e8ecf2' : '#101214';
      ctx.font = label.mono ? '10.5px ui-monospace, SFMono-Regular, Menlo, Consolas, monospace' : '11px ui-sans-serif, system-ui, -apple-system, Segoe UI, sans-serif';
      ctx.fillText(text, label.x + 3, label.y + (ROW - 1) / 2);
    }
  }

  drawHeader(track, y) {
    const ctx = this.ctx;
    const t = track.thread;
    ctx.font = '600 11.5px ui-sans-serif, system-ui, -apple-system, Segoe UI, sans-serif';
    ctx.fillStyle = '#d7dce4';
    const arrow = track.collapsed ? '▸' : '▾';
    ctx.fillText(`${arrow} ${t.name || 'thread'}  ${t.tid}`, 8, y + HEADER / 2);
    ctx.font = '11px ui-sans-serif, system-ui, -apple-system, Segoe UI, sans-serif';
    ctx.fillStyle = '#7d8696';
    const info = `${t.frames.toLocaleString()} frames · ${t.branches.toLocaleString()} branches · depth ${t.maxDepth}`;
    ctx.fillText(info, this.width - ctx.measureText(info).width - 10, y + HEADER / 2);
  }

  drawRuler() {
    const ctx = this.ctx;
    const nsPerPx = this.nsPerPx();
    ctx.font = '10.5px ui-sans-serif, system-ui, -apple-system, Segoe UI, sans-serif';
    ctx.textBaseline = 'middle';
    // Space ticks by the width of their labels so they never overlap.
    let step = niceStep(nsPerPx * 90);
    for (let i = 0; i < 4; i++) {
      const width = ctx.measureText(formatTime(this.t1, step)).width + 18;
      const needed = niceStep(nsPerPx * width);
      if (needed <= step) break;
      step = needed;
    }
    ctx.strokeStyle = 'rgba(255,255,255,0.18)';
    ctx.fillStyle = '#9aa3b2';
    ctx.beginPath();
    for (let t = Math.ceil(this.t0 / step) * step; t <= this.t1; t += step) {
      const x = Math.round((t - this.t0) / nsPerPx) + 0.5;
      ctx.moveTo(x, RULER - 7); ctx.lineTo(x, RULER);
      ctx.fillText(formatTime(t, step), x + 3, RULER / 2 - 2);
    }
    ctx.stroke();
  }

  // ----- hit testing -----

  hitTest(x, y) {
    for (const track of this.tracks) {
      const top = track.y - this.scrollY;
      if (y >= top && y < top + HEADER) return { header: track };
      if (track.collapsed || y < top || y >= top + track.height) continue;
      const t = this.t0 + x * this.nsPerPx();
      if (y < top + HEADER + LANE) return this.hitLane(track, x);
      const depth = Math.floor((y - top - HEADER - LANE) / ROW);
      let best = null, bestDistance = Infinity;
      const v = this.visible;
      for (let k = 0; k < v.length; k += 3) {
        if (v[k + 2] !== track) continue;
        const frames = v[k], i = v[k + 1];
        if (frames.depth(i) !== depth) continue;
        const start = frames.start(i), end = start + frames.duration(i);
        const distance = t < start ? start - t : t > end ? t - end : 0;
        if (distance < bestDistance) { best = { frames, i }; bestDistance = distance; }
      }
      if (best && bestDistance <= 3 * this.nsPerPx()) return this.frameEntry(track.thread, best.frames, best.i);
      return { track, time: t };
    }
    return null;
  }

  hitLane(track, x) {
    const t = this.t0 + x * this.nsPerPx();
    const thread = track.thread;
    const chunks = thread.branchChunks;
    let c = upperBound(chunks, t, e => e[1]) - 1;
    if (c < 0) return { track, time: t };
    const chunk = this.data.branchChunk(thread, c);
    if (!chunk) return { track, time: t };
    const i = Math.max(0, chunk.lowerBound(t) - (chunk.lowerBound(t) < chunk.count && chunk.time(chunk.lowerBound(t)) === t ? 0 : 1));
    const next = i + 1 < chunk.count ? chunk.time(i + 1) : (c + 1 < chunks.length ? chunks[c + 1][1] : chunk.time(i));
    const block = chunk.block(i);
    const entry = { lane: true, track, branchIndex: chunk.firstIndex + i, start: chunk.time(i), end: next, block, flags: chunk.flags(i) };
    const code = this.data.code;
    if (code && block) {
      const count = code.count(block);
      const k = Math.min(count - 1, Math.max(0, Math.floor((t - entry.start) / Math.max(1e-9, entry.end - entry.start) * count)));
      const first = code.first(block);
      entry.name = code.name(block);
      entry.instruction = {
        index: k, count,
        address: code.address(block) + code.insnU16[(first + k) * 4],
        text: code.text[code.insnU32[(first + k) * 2 + 1]],
        block: Array.from({ length: Math.min(count, 64) }, (_, n) => ({
          address: code.address(block) + code.insnU16[(first + n) * 4],
          text: code.text[code.insnU32[(first + n) * 2 + 1]],
          current: n === k,
        })),
      };
    }
    return entry;
  }

  frameEntry(thread, frames, i) {
    const reasons = frames.reasons(i);
    return {
      tid: thread.tid, thread, frameId: frames.frameId(i), name: frames.name(i), location: frames.location(i),
      start: frames.start(i), duration: frames.duration(i), depth: frames.depth(i), flags: frames.flags(i),
      startReason: REASONS[reasons & 15], endReason: REASONS[reasons >> 4],
      kernel: (frames.flags(i) & FLAG_KERNEL) !== 0,
    };
  }

  /** Loaded frames of a thread overlapping [start, end] at a depth range (for call paths and children). */
  framesIn(thread, start, end, minDepth, maxDepth) {
    const out = [];
    for (let level = 0; level < thread.levels.length; level++) {
      for (const block of thread.levels[level] ?? []) {
        if (block.start > end || block.maxEnd < start) continue;
        const entry = this.data.cache.map.get(block.key);
        const frames = entry?.value;
        if (!frames) continue;
        for (let i = level === 0 ? 0 : frames.lowerBound(start - thread.maxDuration[level]); i < frames.count; i++) {
          const s = frames.start(i);
          if (s > end) break;
          if (s + frames.duration(i) < start) continue;
          const d = frames.depth(i);
          if (d >= minDepth && d <= maxDepth) out.push(this.frameEntry(thread, frames, i));
        }
      }
    }
    return out;
  }

  // ----- input -----

  bindInput() {
    const el = this.root;
    el.tabIndex = 0;
    el.addEventListener('wheel', e => {
      e.preventDefault();
      const x = e.offsetX;
      if (e.shiftKey) { this.scrollY += e.deltaY; this.clampScroll(); this.invalidate(); return; }
      if (Math.abs(e.deltaX) > Math.abs(e.deltaY)) { this.panPx(e.deltaX); return; }
      const delta = e.deltaMode === 1 ? e.deltaY * 16 : e.deltaY;
      this.zoomAt(x, Math.exp(delta * (e.ctrlKey ? 0.01 : 0.0022)));
    }, { passive: false });

    let drag = null;
    el.addEventListener('pointerdown', e => {
      el.focus();
      el.setPointerCapture(e.pointerId);
      drag = { x: e.offsetX, y: e.offsetY, t0: this.t0, t1: this.t1, scrollY: this.scrollY, moved: false, range: e.shiftKey };
      if (drag.range) this.rangeSelect = { a: this.t0 + e.offsetX * this.nsPerPx(), b: this.t0 + e.offsetX * this.nsPerPx() };
    });
    el.addEventListener('pointermove', e => {
      this.mouse = { x: e.offsetX, y: e.offsetY };
      if (drag) {
        const dx = e.offsetX - drag.x, dy = e.offsetY - drag.y;
        if (Math.abs(dx) + Math.abs(dy) > 3) drag.moved = true;
        if (drag.range) { this.rangeSelect.b = this.t0 + e.offsetX * this.nsPerPx(); this.invalidate(); return; }
        if (drag.moved) {
          const ns = (drag.t1 - drag.t0) / this.width;
          this.setView(drag.t0 - dx * ns, drag.t1 - dx * ns);
          this.scrollY = drag.scrollY - dy;
          this.clampScroll();
        }
        return;
      }
      this.hover = this.hitTest(e.offsetX, e.offsetY);
      this.callbacks.onHover?.(this.hover, e.clientX, e.clientY);
      this.invalidate();
    });
    el.addEventListener('pointerup', e => {
      if (!drag) return;
      const d = drag;
      drag = null;
      if (d.range) {
        const a = Math.min(this.rangeSelect.a, this.rangeSelect.b), b = Math.max(this.rangeSelect.a, this.rangeSelect.b);
        this.rangeSelect = null;
        if (b - a > 2 * this.nsPerPx()) this.setView(a, b, true);
        this.invalidate();
        return;
      }
      if (d.moved) return;
      const hit = this.hitTest(e.offsetX, e.offsetY);
      if (hit?.header) { hit.header.collapsed = !hit.header.collapsed; this.layout(); return; }
      this.select(hit && (hit.frameId !== undefined || hit.lane) ? hit : null);
    });
    el.addEventListener('pointerleave', () => { this.mouse = null; this.hover = null; this.callbacks.onHover?.(null); this.invalidate(); });
    el.addEventListener('dblclick', e => {
      const hit = this.hitTest(e.offsetX, e.offsetY);
      if (hit && hit.frameId !== undefined) this.zoomTo(hit.start, hit.start + hit.duration);
      else if (hit?.lane) this.zoomTo(hit.start, hit.end);
    });
    window.addEventListener('keydown', e => {
      if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement) return;
      const k = e.key.toLowerCase();
      if ('wasd'.includes(k) && k.length === 1) { this.keys.add(k); e.preventDefault(); }
      else if (k === 'f' && this.selection) {
        const s = this.selection;
        this.zoomTo(s.start, s.start + (s.duration ?? (s.end - s.start)));
      }
      else if (k === '0' || k === 'home') this.fitAll();
      else if (k === 'escape') { this.select(null); this.setHighlight(null); this.callbacks.onEscape?.(); }
      else if (k === 'arrowup' && this.selection?.frameId !== undefined) this.navigateSelection('parent');
      else if (k === 'arrowdown' && this.selection?.frameId !== undefined) this.navigateSelection('child');
      else if (k === 'arrowleft' && this.selection?.frameId !== undefined) this.navigateSelection('previous');
      else if (k === 'arrowright' && this.selection?.frameId !== undefined) this.navigateSelection('next');
    });
    window.addEventListener('keyup', e => this.keys.delete(e.key.toLowerCase()));
    window.addEventListener('blur', () => this.keys.clear());
  }

  /** Arrow-key navigation in the call tree of the selected frame. */
  navigateSelection(direction) {
    const s = this.selection;
    const end = s.start + s.duration;
    let candidates = [];
    if (direction === 'parent') candidates = this.framesIn(s.thread, s.start, end, s.depth - 1, s.depth - 1).filter(f => f.start <= s.start && f.start + f.duration >= end);
    else if (direction === 'child') candidates = this.framesIn(s.thread, s.start, end, s.depth + 1, s.depth + 1).filter(f => f.start >= s.start && f.start <= end).sort((a, b) => a.start - b.start);
    else {
      const span = Math.max(s.duration * 50, this.t1 - this.t0);
      const siblings = this.framesIn(s.thread, s.start - span, end + span, s.depth, s.depth).sort((a, b) => a.start - b.start);
      const index = siblings.findIndex(f => f.frameId === s.frameId);
      candidates = direction === 'next' ? siblings.slice(index + 1) : siblings.slice(0, Math.max(0, index)).reverse();
    }
    const target = candidates[0];
    if (!target) return;
    this.select(target);
    if (target.start < this.t0 || target.start + target.duration > this.t1) this.zoomTo(target.start, target.start + target.duration);
    this.scrollToTrack(target.tid, target.depth);
  }
}

function upperBound(array, value, key) {
  let lo = 0, hi = array.length;
  while (lo < hi) { const mid = (lo + hi) >> 1; if (key(array[mid]) <= value) lo = mid + 1; else hi = mid; }
  return lo;
}
