// The timeline: thread tracks with a flame chart each, an instruction lane, a ruler and markers.
// Every animation frame rebuilds the visible rectangle list from the loaded blocks (culling by level, block,
// time and row), uploads it to the GPU in one buffer and draws it with one instanced call; text goes on a
// 2D overlay. Work is proportional to what is on screen, not to the trace size.

import { RectRenderer } from './gl.js';
import { FLAG_JIT, FLAG_KERNEL, REASONS } from './data.js';
import { colorFor, formatCount, formatDuration, formatTime, INSTRUCTION_COLORS, labelVariants, niceStep } from './format.js';

const RULER = 26;
const HEADER = 22;
const STATE = 8;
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
  range: pack(90, 160, 255, 50), offCpu: pack(10, 12, 14, 150),
};
// CPU lane: why the thread was not running its own user code.
export const STATE_COLORS = {
  interrupt: pack(230, 80, 230), syscall: pack(232, 172, 60), kernel: pack(190, 130, 80),
  preempted: pack(150, 156, 168), blocked: pack(78, 98, 140), lost: pack(255, 40, 40),
  // Causes, when the kernel was traced (record --kernel).
  'page fault': pack(255, 120, 200), 'timer interrupt': pack(200, 90, 255), 'device interrupt': pack(160, 110, 255),
  IPI: pack(120, 140, 255), exception: pack(255, 90, 140),
  'return to user': pack(150, 110, 90), 'context switch': pack(120, 125, 135),
};
const LOST_SHADE = pack(255, 40, 40, 46);
const KERNEL_GAP = pack(52, 36, 62);       // time in the kernel that was not recorded: no stack is known
const OFF_CPU = new Set(['preempted', 'blocked']);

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

    this.axis = 'time';           // 'time' (ns since trace start) or 'instructions' (executed by each thread)
    this.showInstructionCounts = true;
    this.t0 = data.start;
    this.t1 = data.end;
    this.scrollY = 0;
    this.tracks = data.threads.map(thread => ({ thread, collapsed: thread.frames < 50 && data.threads.length > 1, y: 0, height: 0 }));
    this.selection = null;
    this.highlight = null;        // Uint8Array by name id, or null
    this.highlightLabel = '';
    this.annotations = [];        // {tid, start, end, text, color}
    this.colors = new Uint32Array(data.names.length);
    // Frames standing for kernel time that was not traced: drawn as a hole in the stack, not as a frame.
    this.gapNames = new Uint8Array(data.names.length);
    const interruptName = data.names.indexOf('[interrupt]');
    if (interruptName >= 0) this.gapNames[interruptName] = 1;
    const kernelName = data.names.indexOf('[kernel]');
    if (kernelName >= 0 && !data.kernelTraced) this.gapNames[kernelName] = 2;
    this.trackGaps = new Map();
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
    const [a, b] = this.domain();
    const pad = (b - a) * 0.01;
    this.setView(a - pad, b + pad, true);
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
    const y = track.y + HEADER + STATE + LANE + depth * ROW;
    if (y < this.scrollY + RULER || y > this.scrollY + this.height - 60) this.scrollY = Math.max(0, y - this.height / 3);
    this.clampScroll();
    this.invalidate();
  }

  nsPerPx() { return (this.t1 - this.t0) / this.width; }

  /** Extent of the current axis. */
  domain() {
    return this.axis === 'time' ? [this.data.start, this.data.end] : [0, this.data.maxInstructions];
  }

  /** Switch between the time axis and the instruction axis, keeping the same region in view. */
  setAxis(axis) {
    if (axis === this.axis || (axis === 'instructions' && !this.data.maxInstructions)) return;
    const thread = this.focusThread();
    const [a, b] = axis === 'instructions'
      ? [this.timeToInstruction(thread, this.t0), this.timeToInstruction(thread, this.t1)]
      : [this.instructionToTime(thread, this.t0), this.instructionToTime(thread, this.t1)];
    this.axis = axis;
    this.setView(a, Math.max(b, a + 1));
    this.callbacks.onAxisChanged?.(axis);
  }

  focusThread() {
    return this.selection?.thread ?? this.selection?.track?.thread ?? this.data.threads[0];
  }

  /** Approximate instruction index of a time on a thread (piecewise linear over branch chunks); exact at chunk starts. */
  timeToInstruction(thread, t) {
    const c = thread.branchChunks;
    if (!c?.length || c[0][2] === undefined) return 0;
    const i = Math.min(c.length - 1, Math.max(0, upperBound(c, t, e => e[1]) - 1));
    const t0 = c[i][1], x0 = c[i][2];
    const t1 = i + 1 < c.length ? c[i + 1][1] : thread.end, x1 = i + 1 < c.length ? c[i + 1][2] : thread.instructions;
    return t1 > t0 ? x0 + (x1 - x0) * Math.min(1, Math.max(0, (t - t0) / (t1 - t0))) : x0;
  }

  instructionToTime(thread, x) {
    const c = thread.branchChunks;
    if (!c?.length || c[0][2] === undefined) return thread.start;
    const i = Math.min(c.length - 1, Math.max(0, upperBound(c, x, e => e[2]) - 1));
    const x0 = c[i][2], t0 = c[i][1];
    const x1 = i + 1 < c.length ? c[i + 1][2] : thread.instructions, t1 = i + 1 < c.length ? c[i + 1][1] : thread.end;
    return x1 > x0 ? t0 + (t1 - t0) * Math.min(1, Math.max(0, (x - x0) / (x1 - x0))) : t0;
  }

  /** A time range on the current axis (for navigation from times: function table, agent, markers). */
  axisRange(start, end, tid) {
    if (this.axis === 'time') return [start, end];
    const thread = this.data.threads.find(t => t.tid === tid) ?? this.focusThread();
    return [this.timeToInstruction(thread, start), this.timeToInstruction(thread, end)];
  }

  /** [start, end] of a selected frame or code block on the current axis. */
  entryRange(entry) {
    if (entry.cpuState) return this.axisRange(entry.start, entry.end, entry.track.thread.tid);
    if (entry.lane) return this.axis === 'time' ? [entry.start, entry.end] : [entry.instructionStart, entry.instructionEnd];
    return this.axis === 'time' ? [entry.start, entry.start + entry.duration] : [entry.instructionStart, entry.instructionStart + entry.instructions];
  }

  zoomToEntry(entry) {
    const [a, b] = this.entryRange(entry);
    this.zoomTo(a, b, entry.tid ?? entry.track?.thread.tid);
  }

  zoomToTime(start, end, tid) {
    const [a, b] = this.axisRange(start, end, tid);
    this.zoomTo(a, b, tid);
  }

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
      track.height = HEADER + (track.collapsed ? 0 : STATE + LANE + (track.thread.maxDepth + 1) * ROW);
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
      const instructionsAxis = this.axis === 'instructions';
      // Time-equivalent zoom for this thread (level selection and lane thresholds are in ns).
      const nsEq = instructionsAxis ? nsPerPx * (thread.end - thread.start) / Math.max(1, thread.instructions) : nsPerPx;
      const stateTop = top + HEADER;
      const laneTop = stateTop + STATE;
      const rowsTop = laneTop + LANE;
      r.push(0, stateTop, W, STATE + LANE, COLORS.lane);
      this.drawCpuStates(track, stateTop, rowsTop, labels);
      if (thread.branchFile && nsEq < LANE_MAX_NS_PER_PX) this.drawInstructionLane(track, laneTop, labels);
      else if (thread.branchFile) labels.push({ x: 4, y: laneTop + 1, w: 600, text: 'executed code: zoom in (wheel / W) to see blocks, then every instruction · Instructions tab lists them', hint: true });

      const firstRow = Math.max(0, Math.floor((RULER - rowsTop) / ROW));
      const lastRow = Math.min(thread.maxDepth, Math.floor((H - rowsTop) / ROW));
      if (lastRow < firstRow) continue;
      const gaps = [];
      const labelStart = labels.length;

      // Levels whose frames can be >= MIN_RECT_PX wide at this zoom.
      const maxLevel = Math.floor(1 + Math.log2(thread.levelZeroSpan / (this.data.manifest.pixelsPerSpan * MIN_RECT_PX * nsEq)));
      for (let level = 0; level < thread.levels.length && level <= maxLevel; level++) {
        const blocks = thread.levels[level];
        if (!blocks) continue;
        for (const block of blocks) {
          if (instructionsAxis ? (block.instructionStart > t1 || block.instructionMaxEnd < t0) : (block.start > t1 || block.maxEnd < t0)) continue;
          const frames = this.data.frameBlock(thread, block);
          if (!frames || (instructionsAxis && !frames.s64)) continue;
          // Positions on the current axis: time (f64 start/duration) or instructions (stats).
          const f64 = instructionsAxis ? frames.s64 : frames.f64;
          let i = instructionsAxis ? frames.lowerBoundInstruction(t0 - frames.maxDuration[1]) : frames.lowerBound(t0 - frames.maxDuration[0]);
          for (; i < frames.count; i++) {
            const start = f64[i * 4];
            if (start > t1) break;
            const duration = f64[i * 4 + 1];
            if (start + duration < t0) continue;
            const depth = frames.u16[i * 16 + 14];
            const gapKind = this.gapNames[frames.u32[i * 8 + 4]];
            if (gapKind) {
              // Untraced kernel time (interrupt, fault, syscall): no stack is known there.
              const gw = duration / nsPerPx;
              if (gw >= MIN_RECT_PX) gaps.push({ x: (start - t0) / nsPerPx, w: Math.max(1, gw), kind: gapKind === 1 ? 'interrupt' : 'syscall', start: frames.f64[i * 4], end: frames.f64[i * 4] + frames.f64[i * 4 + 1] });
              continue;
            }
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
            if (color === 0) color = this.colors[name] = colorFor(this.data.names[name], (frames.u8[i * 32 + 30] & FLAG_JIT) !== 0, (frames.u8[i * 32 + 30] & FLAG_KERNEL) !== 0);
            const frameId = frames.u32[i * 8 + 5];
            const selected = this.selection && this.selection.tid === thread.tid && this.selection.frameId === frameId;
            const style = selected ? 1 : (this.highlight && !this.highlight[name] ? 2 : 0);
            r.push(x, y, w, ROW - 1, color, style);
            rects++;
            this.visible.push(frames, i, track);
            if (w >= LABEL_MIN_PX) labels.push({ x, y, w, name, dim: style === 2, time: frames.f64[i * 4 + 1], count: this.showInstructionCounts && frames.s64 ? frames.s64[i * 4 + 1] : 0 });
          }
        }
      }
      this.drawKernelGaps(track, gaps, rowsTop, labels, labelStart);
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
    const instructionsAxis = this.axis === 'instructions';
    const key = instructionsAxis ? 2 : 1;
    if (instructionsAxis && chunks[0][2] === undefined) return;
    let c = upperBound(chunks, this.t0, e => e[key]) - 1;
    if (c < 0) c = 0;
    const code = this.data.loadCode();
    if (instructionsAxis && !code) return;
    let lastPixel = -Infinity;
    for (; c < chunks.length && chunks[c][key] <= this.t1; c++) {
      const chunk = this.data.branchChunk(thread, c);
      if (!chunk) continue;
      const next = c + 1 < chunks.length ? this.data.branchChunk(thread, c + 1) : null;
      // Exact instruction positions on the instruction axis; virtual times otherwise.
      const positions = instructionsAxis ? this.data.chunkInstructions(thread, c, chunk) : null;
      const at = instructionsAxis ? (k => positions[k]) : (k => chunk.f64[k * 2]);
      let i = instructionsAxis ? Math.max(0, upperBound(positions, this.t0, v => v) - 2) : Math.max(0, chunk.lowerBound(this.t0) - 1);
      for (; i < chunk.count; i++) {
        const a = at(i);
        if (a > this.t1) break;
        const b = instructionsAxis ? positions[i + 1] : (i + 1 < chunk.count ? chunk.f64[(i + 1) * 2] : next ? next.f64[0] : a + nsPerPx);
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

  /** Holes in the stack where the thread was in the untraced kernel: covers the frames and clips their labels. */
  drawKernelGaps(track, gaps, rowsTop, labels, labelStart) {
    this.trackGaps.set(track, gaps);
    if (!gaps.length) return;
    const height = (track.thread.maxDepth + 1) * ROW;
    let lastPixel = -Infinity;
    for (const g of gaps) {
      if (g.x + g.w < 0 || g.x > this.width) continue;
      if (g.w < 2 && Math.floor(g.x) <= lastPixel) continue;
      lastPixel = Math.floor(g.x + g.w);
      this.renderer.push(g.x, rowsTop, g.w, height, KERNEL_GAP);
      if (g.w > 150) labels.push({ x: g.x, y: Math.max(rowsTop, RULER + 4), w: g.w, text: `${g.kind === 'interrupt' ? 'interrupt' : 'syscall'} · kernel not recorded (record --kernel)`, hint: true });
    }
    // Frame labels must not show through a hole.
    for (let k = labelStart; k < labels.length; k++) {
      const label = labels[k];
      if (label.hint || label.text) continue;
      for (const g of gaps) {
        if (g.x + g.w <= label.x || g.x >= label.x + label.w) continue;
        if (g.x <= label.x + 4) { label.w = 0; break; }
        label.w = Math.min(label.w, g.x - label.x);
      }
    }
  }

  drawMarkers(r) {
    const markers = this.data.markers;
    const nsPerPx = this.nsPerPx();
    for (const track of this.tracks) {
      const top = track.y - this.scrollY;
      if (top > this.height || top + HEADER < RULER) continue;
      const position = this.axis === 'time' ? (t => t) : (t => this.timeToInstruction(track.thread, t));
      for (const [tid, time] of markers.decodeErrors) {
        if (tid !== track.thread.tid) continue;
        const x = position(time);
        if (x < this.t0 || x > this.t1) continue;
        r.push((x - this.t0) / nsPerPx - 1, top + 2, 3, HEADER - 4, COLORS.error);
      }
      for (const [tid, time] of markers.auxLoss) {
        if (tid !== track.thread.tid) continue;
        const x = position(time);
        if (x < this.t0 || x > this.t1) continue;
        r.push((x - this.t0) / nsPerPx - 1, top + 2, 3, HEADER - 4, COLORS.loss);
      }
    }
  }

  drawAnnotations(r, labels) {
    const nsPerPx = this.nsPerPx();
    for (const a of this.annotations) {
      const track = this.tracks.find(t => t.thread.tid === a.tid);
      const top = track ? track.y - this.scrollY : RULER;
      const height = track ? track.height : this.height;
      const [start, end] = this.axisRange(a.start, a.end, a.tid);
      const x0 = (start - this.t0) / nsPerPx, x1 = (end - this.t0) / nsPerPx;
      if (x1 < 0 || x0 > this.width) continue;
      r.push(x0, top, Math.max(2, x1 - x0), height, (COLORS.annotation & 0x00ffffff) | (40 << 24));
      r.push(x0, top, 2, height, COLORS.annotation);
      labels.push({ x: x0 + 4, y: top + (track ? HEADER + STATE + LANE + 1 : 3), w: Math.max(400, x1 - x0), text: `✎ ${a.text}`, annotation: true });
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
        // Name, then duration, then instruction count; drop the count first, then the duration, when space runs out.
        text = undefined;
        const suffixes = [];
        if (label.time !== undefined) {
          const time = ` · ${formatDuration(label.time)}`;
          if (label.count) suffixes.push(`${time} · ${formatCount(label.count)} insn`);
          suffixes.push(time);
        }
        for (const suffix of suffixes) {
          const fit = variants.find(v => v.length + suffix.length <= maxChars);
          if (fit) { text = fit + suffix; break; }
        }
        text ??= variants.find(v => v.length <= maxChars) ?? variants[2];
      }
      if (label.mono && text.length > maxChars) {
        // Instruction: fall back to the mnemonic ('mov'), the full text is in the tooltip.
        const space = text.indexOf(' ');
        if (space > 0 && space <= maxChars) text = text.slice(0, space);
      }
      if (text.length > maxChars) text = text.slice(0, Math.max(1, maxChars - 1)) + '…';
      ctx.fillStyle = label.annotation ? '#9fe3ff' : label.hint ? 'rgba(160,170,185,0.55)' : label.dim ? 'rgba(255,255,255,0.35)' : label.mono ? '#e8ecf2' : '#101214';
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
    // Space ticks by the width of their labels so they never overlap (round the step up, never down).
    const ceilStep = rough => { const p = 10 ** Math.floor(Math.log10(rough)); return [1, 2, 5, 10].map(m => m * p).find(v => v >= rough); };
    let step = ceilStep(nsPerPx * 90);
    for (let i = 0; i < 4; i++) {
      const needed = ceilStep(nsPerPx * (ctx.measureText(this.formatAxis(this.t1, step)).width + 24));
      if (needed <= step) break;
      step = needed;
    }
    ctx.strokeStyle = 'rgba(255,255,255,0.18)';
    ctx.fillStyle = '#9aa3b2';
    ctx.beginPath();
    for (let t = Math.ceil(this.t0 / step) * step; t <= this.t1; t += step) {
      const x = Math.round((t - this.t0) / nsPerPx) + 0.5;
      ctx.moveTo(x, RULER - 7); ctx.lineTo(x, RULER);
      ctx.fillText(this.formatAxis(t, step), x + 3, RULER / 2 - 2);
    }
    ctx.stroke();
  }

  formatAxis(t, step) {
    if (this.axis === 'time') return formatTime(t, step);
    // Exact instruction indexes when zoomed in ('147,237,410'), compact otherwise ('147.2M').
    if (step < 1) return t.toFixed(1);
    return step < 1000 ? Math.round(t).toLocaleString('en-US') : formatCount(Math.round(t), step);
  }

  /** The CPU lane (interrupts, syscalls, off-CPU) and a shade over the frames while the thread was off the CPU. */
  drawCpuStates(track, stateTop, rowsTop, labels) {
    const nsPerPx = this.nsPerPx();
    const instructionsAxis = this.axis === 'instructions';
    const rowsHeight = (track.thread.maxDepth + 1) * ROW;
    // Decode errors: the window where the trace is missing (last branch before the error .. first branch after).
    for (const e of this.data.decodeErrors.get(track.thread.tid) ?? []) {
      const a = instructionsAxis ? (e[7] ?? 0) : e[1], b = instructionsAxis ? (e[7] ?? 0) : (e[5] ?? e[1]);
      if (b < this.t0 || a > this.t1) continue;
      let x = (a - this.t0) / nsPerPx, w = (b - a) / nsPerPx;
      if (w < 3) { x -= 1.5; w = 3; }
      this.renderer.push(x, stateTop, w, STATE, STATE_COLORS.lost);
      this.renderer.push(x, rowsTop, w, rowsHeight, LOST_SHADE);
      if (w > 110) labels.push({ x, y: stateTop - 5, w, text: `trace lost ${formatDuration(e[6] ?? (b - a))}`, mono: true });
    }
    const states = this.data.cpuStates.get(track.thread.tid);
    if (!states) return;
    let lastPixel = -Infinity;
    // States are sorted by start time; on the instruction axis their position is the instruction they interrupt.
    let i = instructionsAxis ? 0 : Math.max(0, upperBound(states, this.t0 - 1e7, s => s[1]) - 1);
    for (; i < states.length; i++) {
      const s = states[i];
      let a, b;
      if (instructionsAxis) { a = b = s[5] ?? 0; }
      else { a = s[1]; b = s[2]; if (a > this.t1) break; }
      if (b < this.t0 || a > this.t1) continue;
      let x = (a - this.t0) / nsPerPx, w = (b - a) / nsPerPx;
      if (w < 2) {
        if (Math.floor(x) <= lastPixel) continue; // one marker per pixel column
        w = 2; x -= 1;
      }
      lastPixel = Math.floor(x + w);
      const color = STATE_COLORS[s[3]] ?? STATE_COLORS.kernel;
      this.renderer.push(x, stateTop + 1, w, STATE - 2, color);
      if (OFF_CPU.has(s[3]) && w > 2) this.renderer.push(x, rowsTop, w, rowsHeight, COLORS.offCpu);
      if (w > 90) labels.push({ x, y: stateTop - 5, w, text: `${s[3]}${s[6] ? ` (${s[6]})` : ''} ${formatDuration(b - a)}`, mono: true });
    }
  }

  // ----- hit testing -----

  hitTest(x, y) {
    for (const track of this.tracks) {
      const top = track.y - this.scrollY;
      if (y >= top && y < top + HEADER) return { header: track };
      if (track.collapsed || y < top || y >= top + track.height) continue;
      const t = this.t0 + x * this.nsPerPx();
      if (y < top + HEADER + STATE) return this.hitCpuState(track, x);
      if (y < top + HEADER + STATE + LANE) return this.hitLane(track, x);
      const depth = Math.floor((y - top - HEADER - STATE - LANE) / ROW);
      for (const g of this.trackGaps.get(track) ?? []) {
        if (x >= g.x - 1 && x <= g.x + g.w + 1) {
          return { cpuState: true, track, tid: track.thread.tid, kind: g.kind, start: g.start, end: g.end, notRecorded: true };
        }
      }
      const instructionsAxis = this.axis === 'instructions';
      let best = null, bestDistance = Infinity;
      const v = this.visible;
      for (let k = 0; k < v.length; k += 3) {
        if (v[k + 2] !== track) continue;
        const frames = v[k], i = v[k + 1];
        if (frames.depth(i) !== depth) continue;
        const start = instructionsAxis ? frames.instructionStart(i) : frames.start(i);
        const end = start + (instructionsAxis ? frames.instructions(i) : frames.duration(i));
        const distance = t < start ? start - t : t > end ? t - end : 0;
        if (distance < bestDistance) { best = { frames, i }; bestDistance = distance; }
      }
      if (best && bestDistance <= 3 * this.nsPerPx()) return this.frameEntry(track.thread, best.frames, best.i);
      return { track, time: t };
    }
    return null;
  }

  hitCpuState(track, x) {
    const states = this.data.cpuStates.get(track.thread.tid);
    const t = this.t0 + x * this.nsPerPx();
    const slack = 3 * this.nsPerPx();
    const instructionsAxis = this.axis === 'instructions';
    for (const e of this.data.decodeErrors.get(track.thread.tid) ?? []) {
      const a = instructionsAxis ? e[7] : e[1], b = instructionsAxis ? e[7] : (e[5] ?? e[1]);
      if (t >= a - slack && t <= b + slack) {
        return { cpuState: true, track, tid: track.thread.tid, kind: 'lost', start: e[1], end: e[5] ?? e[1], lostNs: e[6], code: e[2], message: e[3], ip: e[4], instruction: e[7] };
      }
    }
    if (!states) return { track, time: t };
    let best = null, bestDistance = Infinity;
    for (const s of states) {
      const a = instructionsAxis ? s[5] : s[1], b = instructionsAxis ? s[5] : s[2];
      const d = t < a ? a - t : t > b ? t - b : 0;
      if (d < bestDistance) { best = s; bestDistance = d; }
    }
    if (!best || bestDistance > slack) return { track, time: t };
    return { cpuState: true, track, tid: track.thread.tid, kind: best[3], start: best[1], end: best[2], cpu: best[4], instruction: best[5], handler: best[6] };
  }

  hitLane(track, x) {
    const t = this.t0 + x * this.nsPerPx();
    const thread = track.thread;
    const chunks = thread.branchChunks;
    const instructionsAxis = this.axis === 'instructions';
    let c = upperBound(chunks, t, e => e[instructionsAxis ? 2 : 1]) - 1;
    if (c < 0) return { track, time: t };
    const chunk = this.data.branchChunk(thread, c);
    if (!chunk) return { track, time: t };
    const positions = this.data.chunkInstructions(thread, c, chunk);
    let i;
    if (instructionsAxis && positions) i = Math.min(chunk.count - 1, Math.max(0, upperBound(positions, t, v => v) - 1));
    else i = Math.max(0, chunk.lowerBound(t) - (chunk.lowerBound(t) < chunk.count && chunk.time(chunk.lowerBound(t)) === t ? 0 : 1));
    const next = i + 1 < chunk.count ? chunk.time(i + 1) : (c + 1 < chunks.length ? chunks[c + 1][1] : chunk.time(i));
    const block = chunk.block(i);
    const entry = {
      lane: true, track, branchIndex: chunk.firstIndex + i, start: chunk.time(i), end: next, block, flags: chunk.flags(i),
      instructionStart: positions ? positions[i] : 0, instructionEnd: positions ? positions[i + 1] : 0,
    };
    const code = this.data.code;
    if (code && block) {
      const count = code.count(block);
      const fraction = instructionsAxis ? (t - entry.instructionStart) / Math.max(1e-9, entry.instructionEnd - entry.instructionStart) : (t - entry.start) / Math.max(1e-9, entry.end - entry.start);
      const k = Math.min(count - 1, Math.max(0, Math.floor(fraction * count)));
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
      instructionStart: frames.instructionStart(i), instructions: frames.instructions(i), selfInstructions: frames.selfInstructions(i),
      cycles: frames.cycles(i), firstBranch: frames.firstBranch(i), branchCount: frames.branchCount(i),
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
      this.select(hit && (hit.frameId !== undefined || hit.lane || hit.cpuState) ? hit : null);
    });
    el.addEventListener('pointerleave', () => { this.mouse = null; this.hover = null; this.callbacks.onHover?.(null); this.invalidate(); });
    el.addEventListener('dblclick', e => {
      const hit = this.hitTest(e.offsetX, e.offsetY);
      if (hit && (hit.frameId !== undefined || hit.lane || hit.cpuState)) this.zoomToEntry(hit);
    });
    window.addEventListener('keydown', e => {
      if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement) return;
      const k = e.key.toLowerCase();
      if ('wasd'.includes(k) && k.length === 1) { this.keys.add(k); e.preventDefault(); }
      else if (k === 'f' && this.selection) this.zoomToEntry(this.selection);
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
    const [a, b] = this.entryRange(target);
    if (a < this.t0 || b > this.t1) this.zoomToEntry(target);
    this.scrollToTrack(target.tid, target.depth);
  }
}

function upperBound(array, value, key) {
  let lo = 0, hi = array.length;
  while (lo < hi) { const mid = (lo + hi) >> 1; if (key(array[mid]) <= value) lo = mid + 1; else hi = mid; }
  return lo;
}
