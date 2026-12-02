import { ReportData, FLAG_ENTRY, FLAG_JIT } from './data.js';
import { Timeline } from './timeline.js';
import { escapeHtml, formatCount, formatDuration, shortName } from './format.js';
import { connectAgent } from './agent.js';

const $ = selector => document.querySelector(selector);
const data = new ReportData('data/');
let timeline;
let agent;

main().catch(error => {
  console.error(error);
  $('#loading').textContent = `Could not load the report: ${error.message}`;
});

async function main() {
  await data.open();
  $('#loading').classList.add('hidden');
  const m = data.manifest;
  $('#trace-title').textContent = m.source.replace(/\/parquet\/?$/, '').split('/').slice(-2).join('/');
  document.title = `Trace · ${$('#trace-title').textContent}`;

  timeline = new Timeline($('#timeline'), data, {
    onSelect: showDetails,
    onHover: showTooltip,
    onStats: s => {
      const span = timeline.axis === 'time'
        ? `${formatDuration(timeline.t1 - timeline.t0)} · ${formatDuration(timeline.nsPerPx())}/px`
        : `${formatCount(timeline.t1 - timeline.t0)} insn · ${timeline.nsPerPx() < 10 ? timeline.nsPerPx().toFixed(2) : formatCount(timeline.nsPerPx())} insn/px`;
      $('#stats').textContent = `${span} · ${s.rects.toLocaleString()} rects in ${s.buildMs.toFixed(1)} ms`;
    },
    onAxisChanged: axis => { for (const b of document.querySelectorAll('[data-axis]')) b.classList.toggle('active', b.dataset.axis === axis); },
    onViewChanged: () => { agent?.viewChanged(); scheduleHash(); scheduleInstructionStream(); },
    onEscape: () => { $('#search').value = ''; $('#search-count').textContent = ''; },
  });
  restoreHash() || timeline.fitAll();

  setupTabs();
  setupSearch();
  setupFunctions();
  setupMarkers();
  setupSplitter();
  $('#fit').onclick = () => timeline.fitAll();
  if (!data.kernelTraced) {
    $('#kernel-badge').classList.remove('hidden');
    $('#kernel-badge').onclick = () => selectTab('markers');
  }
  for (const b of document.querySelectorAll('[data-axis]')) b.onclick = () => timeline.setAxis(b.dataset.axis);
  if (!data.maxInstructions) document.querySelector('[data-axis=instructions]').disabled = true;
  $('#show-counts').onchange = e => { timeline.showInstructionCounts = e.target.checked; timeline.invalidate(); };
  $('#help-button').onclick = () => $('#help').classList.toggle('hidden');
  window.addEventListener('keydown', e => {
    if (e.key === '/' && document.activeElement !== $('#search')) { e.preventDefault(); $('#search').focus(); }
    if (e.key === '?' && !(e.target instanceof HTMLInputElement) && !(e.target instanceof HTMLTextAreaElement)) $('#help').classList.toggle('hidden');
  });

  agent = await connectAgent({ data, timeline, showDetails, selectTab, $, highlightPattern });
  window.trace = { data, timeline, agent }; // for debugging and automation
}

// ----- tabs -----

function setupTabs() {
  for (const button of document.querySelectorAll('.tabs button')) button.onclick = () => selectTab(button.dataset.tab);
}

function selectTab(name) {
  if (name === 'instructions') setTimeout(renderInstructionStream, 0);
  for (const button of document.querySelectorAll('.tabs button')) {
    button.classList.toggle('active', button.dataset.tab === name);
    if (button.dataset.tab === name) button.classList.remove('notify');
  }
  for (const body of document.querySelectorAll('.tab-body')) body.classList.toggle('hidden', body.id !== `tab-${name}`);
}

// ----- search / highlight -----

function setupSearch() {
  let timer;
  $('#search').addEventListener('input', () => {
    clearTimeout(timer);
    timer = setTimeout(() => highlightPattern($('#search').value), 120);
  });
  $('#search').addEventListener('keydown', e => { if (e.key === 'Escape') { $('#search').value = ''; highlightPattern(''); $('#search').blur(); } });
}

/** Highlights functions whose name contains the text (case-insensitive), or matches /regex/. */
function highlightPattern(text) {
  text = text.trim();
  if (!text) { timeline.setHighlight(null); $('#search-count').textContent = ''; return []; }
  let test;
  if (text.length > 2 && text.startsWith('/') && text.endsWith('/')) {
    try { const re = new RegExp(text.slice(1, -1), 'i'); test = n => re.test(n); } catch { return []; }
  } else {
    const lower = text.toLowerCase();
    test = n => n.toLowerCase().includes(lower);
  }
  const ids = [];
  data.names.forEach((name, id) => { if (test(name)) ids.push(id); });
  timeline.setHighlight(ids, text);
  $('#search-count').textContent = `${ids.length.toLocaleString()} functions`;
  return ids;
}

// ----- tooltip -----

function showTooltip(hit, x, y) {
  const tip = $('#tooltip');
  if (!hit || hit.header || (hit.frameId === undefined && !hit.lane && !hit.cpuState)) { tip.classList.add('hidden'); return; }
  let html;
  if (hit.cpuState) {
    html = `<b>${escapeHtml(STATE_TEXT[hit.kind]?.[0] ?? hit.kind)}</b>${hit.handler ? ` <span class="mono">${escapeHtml(hit.handler)}</span>` : ''} · ${formatDuration(hit.end - hit.start)}${hit.cpu !== null && hit.cpu !== undefined ? ` · cpu ${hit.cpu}` : ''}<br><span class="muted">${escapeHtml(STATE_TEXT[hit.kind]?.[1] ?? '')}</span>${hit.notRecorded ? '<br><span class="warn">No stack: the kernel was not recorded. Record with --kernel (root) to see what ran.</span>' : ''}`;
  } else if (hit.lane) {
    const name = hit.name !== undefined ? shortName(data.names[hit.name]) : 'code';
    html = `<b>${escapeHtml(name)}</b><br>`;
    if (hit.instruction) html += `<span class="mono">0x${hit.instruction.address.toString(16)}  ${escapeHtml(hit.instruction.text)}</span><br>`;
    html += `<span class="muted">block of ${hit.instruction?.count ?? '?'} instructions · ${formatDuration(hit.end - hit.start)} · branch #${hit.branchIndex.toLocaleString()}</span>`;
  } else {
    const flags = [hit.flags & FLAG_JIT ? 'managed' : 'native', hit.flags & FLAG_ENTRY ? 'call' : 'continuation'];
    const counts = hit.instructions ? ` · ${formatCount(hit.instructions)} insn (self ${formatCount(hit.selfInstructions)})${hit.cycles ? ` · IPC ${(hit.instructions / hit.cycles).toFixed(2)}` : ''}` : '';
    html = `<b>${escapeHtml(shortName(data.names[hit.name]))}</b><br>${formatDuration(hit.duration)}${counts} <span class="muted">· depth ${hit.depth} · ${flags.join(' · ')}${hit.endReason !== 'return' ? ` · ends: ${hit.endReason}` : ''}</span>`;
  }
  tip.innerHTML = html;
  tip.classList.remove('hidden');
  const w = tip.offsetWidth, h = tip.offsetHeight;
  tip.style.left = `${Math.min(x + 14, window.innerWidth - w - 8)}px`;
  tip.style.top = `${y + 18 + h > window.innerHeight ? y - h - 10 : y + 18}px`;
}

// ----- details -----

function showDetails(entry) {
  const el = $('#tab-details');
  if (!entry) { el.innerHTML = '<p class="muted">Click a frame or an instruction.</p>'; return; }
  selectTab('details');
  if (entry.lane) { showInstructionDetails(entry); return; }
  if (entry.cpuState) { showCpuStateDetails(entry); return; }

  const name = data.names[entry.name];
  data.loadLocations();
  const location = data.describeLocation(entry.location);
  const end = entry.start + entry.duration;
  const path = timeline.framesIn(entry.thread, entry.start, end, 0, entry.depth - 1)
    .filter(f => f.start <= entry.start && f.start + f.duration >= end)
    .sort((a, b) => a.depth - b.depth);
  const children = timeline.framesIn(entry.thread, entry.start, end, entry.depth + 1, entry.depth + 1)
    .filter(f => f.start >= entry.start && f.start <= end);
  const childTime = children.reduce((sum, f) => sum + f.duration, 0);
  const byName = new Map();
  for (const child of children) {
    const g = byName.get(child.name) ?? { name: child.name, count: 0, time: 0, first: child };
    g.count++; g.time += child.duration;
    byName.set(child.name, g);
  }
  const groups = [...byName.values()].sort((a, b) => b.time - a.time).slice(0, 25);
  const profileRow = data.profile.rows.find(r => r[0] === entry.name);

  el.innerHTML = `
    <h2 class="title">${escapeHtml(shortName(name))}</h2>
    <div class="muted mono" style="word-break:break-all">${escapeHtml(name)}</div>
    <dl class="kv">
      <dt>Duration</dt><dd>${formatDuration(entry.duration)} <span class="muted">(self ≈ ${formatDuration(Math.max(0, entry.duration - childTime))})</span></dd>
      <dt>Start</dt><dd>${(entry.start / 1e6).toFixed(6)} ms</dd>
      <dt>Thread</dt><dd>${escapeHtml(entry.thread.name)} ${entry.tid}</dd>
      <dt>Depth</dt><dd>${entry.depth}${entry.kernel ? ' (kernel stack)' : ''}</dd>
      <dt>Kind</dt><dd>${entry.flags & FLAG_ENTRY ? 'call' : '<span class="badge warn">starts mid-function</span>'} ${entry.flags & FLAG_JIT ? '<span class="badge">managed (JIT)</span>' : '<span class="badge">native</span>'}</dd>
      <dt>Begins / ends</dt><dd>${entry.startReason} / ${entry.endReason}</dd>
      ${location ? `
      ${location.tier ? `<dt>JIT tier</dt><dd>${escapeHtml(location.tier)}</dd>` : ''}
      <dt>Module</dt><dd class="mono">${escapeHtml(location.dso || '–')}</dd>
      ${location.file ? `<dt>Source</dt><dd class="mono">${escapeHtml(location.file)}:${location.line}</dd>` : ''}
      <dt>Entry offset</dt><dd>+0x${location.offset.toString(16)}</dd>` : ''}
      ${entry.instructions ? `<dt>Instructions</dt><dd>${entry.instructions.toLocaleString()} <span class="muted">(self ${Math.round(entry.selfInstructions).toLocaleString()}, exact)</span></dd>` : ''}
      ${entry.cycles ? `<dt>Cycles</dt><dd>${Math.round(entry.cycles).toLocaleString()} <span class="muted">· IPC ${(entry.instructions / entry.cycles).toFixed(2)} · from perf: estimated from timing packets unless recorded with --cycle-accurate</span></dd>` : ''}
      <dt>Frame id</dt><dd class="mono">${entry.frameId}</dd>
      ${profileRow ? `<dt>All calls</dt><dd>${profileRow[1].toLocaleString()} calls · self ${formatDuration(profileRow[3])} · total ${formatDuration(profileRow[4])}</dd>` : ''}
    </dl>
    <div class="actions">
      <button data-act="zoom">Zoom (F)</button>
      <button data-act="highlight">Highlight all calls</button>
      <button data-act="sql">Copy SQL</button>
      <button data-act="ask">Ask agent</button>
      ${entry.branchCount ? `<button data-act="code">Executed instructions</button>` : ''}
    </div>
    <div id="executed"></div>
    <h3>Call path</h3>
    <ul class="list path">${path.map(f => `<li data-frame="${f.frameId}" style="--depth:${f.depth}"><span class="n">${escapeHtml(shortName(data.names[f.name]))}</span><span class="d">${formatDuration(f.duration)}</span></li>`).join('') || '<li class="muted">root</li>'}</ul>
    <h3>Callees (${children.length.toLocaleString()} calls visible at this zoom)</h3>
    <ul class="list children">${groups.map(g => `<li data-child="${g.name}"><span class="n">${escapeHtml(shortName(data.names[g.name]))}</span><span class="d">${g.count}× · ${formatDuration(g.time)}</span></li>`).join('') || '<li class="muted">none visible (zoom in to load short calls)</li>'}</ul>`;

  const frames = new Map([...path, ...children].map(f => [String(f.frameId), f]));
  el.querySelectorAll('[data-frame]').forEach(li => li.onclick = () => { const f = frames.get(li.dataset.frame); timeline.select(f); timeline.zoomToEntry(f); });
  el.querySelectorAll('[data-child]').forEach(li => li.onclick = () => { const g = byName.get(Number(li.dataset.child)); timeline.select(g.first); timeline.zoomToEntry(g.first); timeline.scrollToTrack(g.first.tid, g.first.depth); });
  el.querySelector('[data-act=zoom]').onclick = () => timeline.zoomToEntry(entry);
  el.querySelector('[data-act=code]')?.addEventListener('click', () => showExecuted(entry));
  // Small frames: show their instruction stream right away.
  if (entry.branchCount && entry.branchCount <= 20000) showExecuted(entry);
  scheduleInstructionStream();
  el.querySelector('[data-act=highlight]').onclick = () => { $('#search').value = shortName(name); highlightPattern(shortName(name)); };
  el.querySelector('[data-act=sql]').onclick = () => navigator.clipboard?.writeText(`SELECT * FROM frames WHERE frame_id = ${entry.frameId};`).catch(() => prompt("SQL", `SELECT * FROM frames WHERE frame_id = ${entry.frameId};`));
  el.querySelector('[data-act=ask]').onclick = () => { selectTab('agent'); $('#agent-input').value = `About ${shortName(name)} (frame ${entry.frameId}): `; $('#agent-input').focus(); };
  if (!data.locations) data.locationsPromise?.then(() => { if (timeline.selection === entry) showDetails(entry); });
}

function showInstructionDetails(entry) {
  const el = $('#tab-details');
  const name = entry.name !== undefined ? data.names[entry.name] : 'unknown code';
  const ins = entry.instruction;
  el.innerHTML = `
    <h2 class="title">${escapeHtml(shortName(name))}</h2>
    <dl class="kv">
      <dt>Branch</dt><dd>#${entry.branchIndex.toLocaleString()} on thread ${entry.track.thread.tid}</dd>
      <dt>Time</dt><dd>${(entry.start / 1e6).toFixed(6)} ms · block lasts ${formatDuration(entry.end - entry.start)}</dd>
      ${ins ? `<dt>Instruction</dt><dd class="mono">${ins.index + 1} / ${ins.count} · 0x${ins.address.toString(16)}</dd>` : ''}
    </dl>
    ${ins ? `<h3>Executed block</h3><pre class="code">${ins.block.map(i => `<span class="${i.current ? 'current' : ''}">${i.address.toString(16).padStart(12, ' ')}  ${escapeHtml(i.text)}</span>`).join('\n')}${ins.count > ins.block.length ? '\n…' : ''}</pre>`
      : '<p class="muted">No disassembly for this block (code not available, or loading).</p>'}
    <p class="muted">Instructions run in this order between two taken branches; their times are spread evenly over the block.</p>`;
}

const STATE_TEXT = {
  'page fault': ['Page fault', 'The thread touched memory that was not mapped yet (first touch of a page, copy-on-write, file-backed page): the kernel fault handler mapped it, then the instruction ran again.'],
  'timer interrupt': ['Timer interrupt', 'The local APIC timer fired (scheduler tick, timers, hrtimer): the kernel ran its handlers on this thread\'s time, possibly deciding to preempt it.'],
  'device interrupt': ['Device interrupt', 'A hardware device (network, disk, …) raised an interrupt that this CPU handled while running the thread.'],
  IPI: ['Inter-processor interrupt', 'Another CPU asked this one to do something (reschedule, run a function, TLB shootdown).'],
  'return to user': ['Kernel exit', 'The trace resumed inside the kernel on its way back to user space (after an interrupt or a context switch it did not see the start of).'],
  'context switch': ['Scheduled back in', 'The thread was just switched back onto the CPU: kernel scheduler code before it returns to user space.'],
  exception: ['CPU exception', 'A CPU exception other than a page fault was handled by the kernel.'],
  lost: ['Trace lost (decode error)', 'Intel PT decoding failed here and resumed at the next sync point: branches, calls and instructions in this window are missing. The window spans from the last branch decoded before the error to the first one after it.'],
  interrupt: ['Interrupt / fault', 'The user-space trace stopped asynchronously: a hardware interrupt, timer tick or page fault was handled by the kernel, then the thread resumed where it was. Its cause is not in the trace: record with --kernel (root) to see the kernel handler and what it did.'],
  syscall: ['System call', 'The thread called into the kernel; user-space tracing pauses until the call returns.'],
  kernel: ['In the kernel', 'The user-space trace stopped and resumed (kernel entry of an unknown kind).'],
  preempted: ['Off CPU: preempted', 'The scheduler switched the thread out while it was still runnable (time slice used up or a higher-priority task).'],
  blocked: ['Off CPU: blocked', 'The thread gave up the CPU itself: waiting on a lock, sleep, I/O or another thread.'],
};

function showCpuStateDetails(entry) {
  const [title, text] = STATE_TEXT[entry.kind] ?? [entry.kind, ''];
  const states = data.cpuStates.get(entry.tid) ?? [];
  const same = states.filter(s => s[3] === entry.kind);
  const total = same.reduce((sum, s) => sum + (s[2] - s[1]), 0);
  $('#tab-details').innerHTML = `
    <h2 class="title">${escapeHtml(title)}</h2>
    <p class="muted">${escapeHtml(text)}</p>
    <dl class="kv">
      <dt>Duration</dt><dd>${formatDuration(entry.end - entry.start)}</dd>
      <dt>Start</dt><dd>${(entry.start / 1e6).toFixed(6)} ms</dd>
      <dt>Thread</dt><dd>${escapeHtml(entry.track.thread.name)} ${entry.tid}</dd>
      ${entry.handler ? `<dt>Handler</dt><dd class="mono">${escapeHtml(entry.handler)}</dd>` : ''}
      ${entry.notRecorded || (!data.kernelTraced && ['interrupt', 'syscall', 'kernel'].includes(entry.kind)) ? `<dt>Kernel</dt><dd><span class="badge warn">not recorded</span> no stack is known for this time; record with <code>--kernel</code> (root) to see the kernel code</dd>` : ''}
      ${entry.cpu !== null && entry.cpu !== undefined ? `<dt>CPU</dt><dd>${entry.cpu}</dd>` : ''}
      ${entry.kind === 'lost' ? `<dt>Lost</dt><dd>${formatDuration(entry.lostNs)} of trace (perf clock)</dd><dt>Error</dt><dd>${entry.code}: ${escapeHtml(entry.message)}</dd><dt>At</dt><dd class="mono">${escapeHtml(entry.ip)}</dd>`
        : `<dt>On this thread</dt><dd>${same.length.toLocaleString()} × ${escapeHtml(title.toLowerCase())}, ${formatDuration(total)} in total</dd>`}
    </dl>
    <div class="actions"><button data-act="zoom">Zoom (F)</button></div>`;
  $('#tab-details [data-act=zoom]').onclick = () => timeline.zoomToEntry(entry);
}

/**
 * The instruction stream executed during a frame, from its branch records: consecutive runs of the same code
 * block (a loop body) are collapsed into one line with a repeat count; click a line to see its instructions.
 */
async function showExecuted(entry) {
  const box = $('#executed');
  const thread = entry.thread;
  const limit = 400000;
  const count = Math.min(entry.branchCount, limit);
  box.innerHTML = `<h3>Executed instructions</h3><p class="muted">Loading ${count.toLocaleString()} branches…</p>`;
  await data.codePromise ?? data.loadCode();
  if (!data.code) { await new Promise(r => setTimeout(r, 300)); data.loadCode(); await data.codePromise; }
  const code = data.code;
  const size = thread.branchChunkSize;
  const blocks = new Uint32Array(count);
  for (let b = entry.firstBranch, n = 0; b < entry.firstBranch + count;) {
    const c = Math.floor(b / size);
    const chunk = await data.branchChunkAsync(thread, c);
    const end = Math.min(entry.firstBranch + count, (c + 1) * size);
    for (; b < end; b++) blocks[n++] = chunk.u32[(b - c * size) * 4 + 2];
  }
  if (timeline.selection !== entry) return;
  const runs = collapseLoops(blocks);
  const insnOf = block => (block ? code.count(block) : 1);
  const nameOf = block => (block ? shortName(data.names[code.name(block)]) : 'unknown code');
  const shown = runs.slice(0, 3000);
  const line = (r, i) => {
    const perIteration = r.pattern.reduce((sum, block) => sum + insnOf(block), 0);
    const names = [...new Set(r.pattern.map(nameOf))];
    const label = r.pattern.length === 1 ? names[0] : `loop: ${names.join(' → ')}`;
    const where = r.pattern.length === 1 && r.pattern[0] ? ` · 0x${code.address(r.pattern[0]).toString(16)}` : ` · ${r.pattern.length} blocks`;
    return `<li data-run="${i}"><span class="n">${r.repeat > 1 ? `<b>×${r.repeat.toLocaleString()}</b> ` : ''}${escapeHtml(label)}</span><span class="d">${perIteration} insn${r.repeat > 1 ? '/iter' : ''}${where}</span></li>`;
  };
  const executed = runs.reduce((sum, r) => sum + r.repeat * r.pattern.reduce((s2, block) => s2 + insnOf(block), 0), 0);
  box.innerHTML = `<h3>Executed instructions</h3>
    <p class="muted">${executed.toLocaleString()} instructions${entry.branchCount > limit ? ` (first ${limit.toLocaleString()} branches)` : ''}, in execution order. Each line is a straight-line block between two branches; repeated sequences (loops) are collapsed into one line. Click a line for its disassembly.</p>
    <ul class="list executed">${shown.map(line).join('')}</ul>${runs.length > shown.length ? `<p class="muted">… ${(runs.length - shown.length).toLocaleString()} more lines</p>` : ''}`;
  box.querySelector('.executed').onclick = e => {
    const li = e.target.closest('li');
    if (!li) return;
    const open = li.nextElementSibling?.classList.contains('disasm');
    box.querySelectorAll('.disasm').forEach(d => d.remove());
    if (open) return;
    const r = shown[Number(li.dataset.run)];
    const lines = [];
    for (const block of r.pattern) {
      if (!block) { lines.push('  (code not available)'); continue; }
      if (r.pattern.length > 1) lines.push(`; ${nameOf(block)}`);
      const first = code.first(block), n = code.count(block), base = code.address(block);
      for (let k = 0; k < n; k++) lines.push(`${(base + code.insnU16[(first + k) * 4]).toString(16).padStart(12, ' ')}  ${code.text[code.insnU32[(first + k) * 2 + 1]]}`);
    }
    const pre = document.createElement('pre');
    pre.className = 'code disasm';
    pre.textContent = lines.join('\n');
    li.after(pre);
  };
}

// ----- instruction stream (follows the timeline) -----

let streamTimer, streamGeneration = 0;
function scheduleInstructionStream() {
  if (document.querySelector('#tab-instructions').classList.contains('hidden')) return;
  clearTimeout(streamTimer);
  streamTimer = setTimeout(renderInstructionStream, 180);
}

/**
 * Lists the instructions the focus thread (the selection's, else the first one) executed in the visible range:
 * every instruction when there are few enough, else blocks with loops collapsed.
 */
async function renderInstructionStream() {
  const box = $('#tab-instructions');
  const generation = ++streamGeneration;
  const thread = timeline.focusThread();
  if (!thread?.branchFile) { box.innerHTML = '<p class="muted">This thread has no branch data.</p>'; return; }
  const chunks = thread.branchChunks;
  const key = timeline.axis === 'time' ? 1 : 2;
  let first = Math.max(0, upperBound(chunks, timeline.t0, e => e[key]) - 1);
  let last = first;
  while (last + 1 < chunks.length && chunks[last + 1][key] <= timeline.t1) last++;
  if (last - first > 24) {
    box.innerHTML = `<p class="muted">Thread ${thread.tid}: ${((last - first) * thread.branchChunkSize).toLocaleString()}+ branches in view. Zoom in to list the executed instructions.</p>`;
    return;
  }
  data.loadCode();
  await data.codePromise;
  const code = data.code;
  if (!code || generation !== streamGeneration) return;
  const branches = [];
  for (let c = first; c <= last; c++) {
    const chunk = await data.branchChunkAsync(thread, c);
    if (generation !== streamGeneration) return;
    const positions = data.chunkInstructions(thread, c, chunk);
    for (let i = 0; i < chunk.count; i++) {
      const a = key === 1 ? chunk.f64[i * 2] : positions[i];
      const b = key === 1 ? (i + 1 < chunk.count ? chunk.f64[(i + 1) * 2] : a) : positions[i + 1];
      if (b < timeline.t0 || a > timeline.t1) continue;
      branches.push({ index: chunk.firstIndex + i, block: chunk.u32[i * 4 + 2], time: chunk.f64[i * 2], instruction: positions[i] });
    }
  }
  const total = branches.reduce((n, b) => n + (b.block ? code.count(b.block) : 1), 0);
  const nameOf = block => (block ? shortName(data.names[code.name(block)]) : 'unknown code');
  const header = `<p class="muted">Thread ${escapeHtml(thread.name)} ${thread.tid} · ${total.toLocaleString()} instructions in ${branches.length.toLocaleString()} blocks in view${timeline.selection ? '' : ' (select a frame to follow another thread)'}.</p>`;
  if (total <= 4000) {
    // Every instruction, in execution order, grouped by function.
    const rows = [];
    let previous = null;
    for (const b of branches) {
      const name = nameOf(b.block);
      if (name !== previous) { rows.push(`<div class="stream-fn" title="${escapeHtml(name)}">${escapeHtml(name)}</div>`); previous = name; }
      if (!b.block) { rows.push('<div class="stream-row muted">  (code not available)</div>'); continue; }
      const f = code.first(b.block), n = code.count(b.block), base = code.address(b.block);
      for (let k = 0; k < n; k++) {
        const kind = code.insnU8[(f + k) * 8 + 3];
        rows.push(`<div class="stream-row k${kind}" data-branch="${b.index}" data-time="${b.time}" data-insn="${b.instruction + k}"><span class="addr">${(base + code.insnU16[(f + k) * 4]).toString(16)}</span>${escapeHtml(code.text[code.insnU32[(f + k) * 2 + 1]])}</div>`);
      }
    }
    box.innerHTML = header + `<div class="stream mono">${rows.join('')}</div>`;
    box.querySelector('.stream').onclick = e => {
      const row = e.target.closest('.stream-row[data-branch]');
      if (!row) return;
      const at = timeline.axis === 'time' ? Number(row.dataset.time) : Number(row.dataset.insn);
      const span = timeline.t1 - timeline.t0;
      timeline.setView(at - span / 8, at + span / 8, true);
    };
    return;
  }
  const runs = collapseLoops(Uint32Array.from(branches, b => b.block));
  box.innerHTML = header + `<p class="muted">Too many to list one by one: blocks between branches, loops collapsed (zoom in for every instruction).</p><ul class="list">${runs.slice(0, 2000).map(r => {
    const per = r.pattern.reduce((n, block) => n + (block ? code.count(block) : 1), 0);
    const names = [...new Set(r.pattern.map(nameOf))];
    return `<li><span class="n">${r.repeat > 1 ? `<b>×${r.repeat.toLocaleString()}</b> ` : ''}${escapeHtml(r.pattern.length > 1 ? `loop: ${names.join(' → ')}` : names[0])}</span><span class="d">${per} insn${r.repeat > 1 ? '/iter' : ''}</span></li>`;
  }).join('')}</ul>`;
}

function upperBound(array, value, key) {
  let lo = 0, hi = array.length;
  while (lo < hi) { const mid = (lo + hi) >> 1; if (key(array[mid]) <= value) lo = mid + 1; else hi = mid; }
  return lo;
}

/** Greedy run-length encoding of a block sequence, detecting repeated patterns of up to 8 blocks (loop bodies). */
function collapseLoops(blocks) {
  const runs = [];
  const n = blocks.length;
  for (let i = 0; i < n;) {
    let bestPeriod = 1, bestRepeat = 1;
    for (let period = 1; period <= 8 && i + 2 * period <= n; period++) {
      let repeat = 1;
      outer: while (i + (repeat + 1) * period <= n) {
        for (let k = 0; k < period; k++) if (blocks[i + k] !== blocks[i + repeat * period + k]) break outer;
        repeat++;
      }
      if (repeat >= 2 && repeat * period > bestRepeat * bestPeriod) { bestPeriod = period; bestRepeat = repeat; }
    }
    runs.push({ pattern: Array.from(blocks.subarray(i, i + bestPeriod)), repeat: bestRepeat });
    i += bestPeriod * bestRepeat;
  }
  return runs;
}

// ----- functions -----

function setupFunctions() {
  const rows = data.profile.rows.map(r => ({ id: r[0], name: data.names[r[0]], short: shortName(data.names[r[0]]), calls: r[1], frames: r[2], self: r[3], incl: r[4], max: r[5], maxTid: r[6], maxStart: r[7] }));
  let sort = 'self', filter = '', active = null;
  const tbody = $('.function-table tbody');
  const render = () => {
    const lower = filter.toLowerCase();
    const shown = rows.filter(r => !lower || r.name.toLowerCase().includes(lower))
      .sort((a, b) => sort === 'name' ? a.short.localeCompare(b.short) : b[sort] - a[sort]).slice(0, 400);
    tbody.innerHTML = shown.map(r => `<tr data-id="${r.id}" class="${r.id === active ? 'active' : ''}" title="${escapeHtml(r.name)}"><td class="name">${escapeHtml(r.short)}</td><td class="num">${r.calls.toLocaleString()}</td><td class="num">${formatDuration(r.self)}</td><td class="num">${formatDuration(r.incl)}</td><td class="num">${formatDuration(r.max)}</td></tr>`).join('');
  };
  tbody.onclick = e => {
    const tr = e.target.closest('tr');
    if (!tr) return;
    const row = rows.find(r => r.id === Number(tr.dataset.id));
    active = row.id;
    timeline.setHighlight([row.id], row.short);
    $('#search').value = '';
    $('#search-count').textContent = `highlighting ${row.short}`;
    timeline.zoomToTime(row.maxStart, row.maxStart + row.max, row.maxTid);
    render();
  };
  document.querySelectorAll('.function-table th').forEach(th => th.onclick = () => { sort = th.dataset.sort; render(); });
  $('#function-filter').oninput = e => { filter = e.target.value; render(); };
  render();
}

// ----- data quality -----

function setupMarkers() {
  const errors = data.markers.decodeErrors, losses = data.markers.auxLoss;
  const byMessage = new Map();
  for (const e of errors) byMessage.set(`${e[2]}: ${e[3]}`, (byMessage.get(`${e[2]}: ${e[3]}`) ?? 0) + 1);
  $('#tab-markers').innerHTML = `
    <p>${errors.length ? `<span class="badge warn">${errors.length.toLocaleString()} decode errors</span>` : '<span class="badge ok">no decode errors</span>'}
       ${losses.length ? `<span class="badge warn">${losses.length.toLocaleString()} buffer losses</span>` : '<span class="badge ok">no buffer loss</span>'}</p>
    <p>${data.kernelTraced ? '<span class="badge ok">kernel recorded</span> interrupts, faults and syscalls show the kernel code that ran.' : '<span class="badge warn">kernel not recorded</span> Interrupts, faults and system calls are holes in the stack (dark bands): the trace only covers user space. Record with <code>perfconverter record --kernel</code> (root) to see what caused them.'}</p>
    <p class="muted">A decode error means Intel PT decoding lost the trace until it resynchronised (usually microseconds): calls in that window are missing. A buffer loss means the trace buffer overflowed. Both are drawn as red / orange ticks on the thread headers.</p>
    ${byMessage.size ? `<h3>By kind</h3><ul class="list">${[...byMessage].map(([k, v]) => `<li><span class="n">${escapeHtml(k)}</span><span class="d">${v}</span></li>`).join('')}</ul>` : ''}
    ${errors.length ? `<h3>Decode errors</h3><ul class="list" id="error-list">${errors.slice(0, 500).map((e, i) => `<li data-i="${i}"><span class="n mono">${(e[1] / 1e6).toFixed(6)} ms · tid ${e[0]} · ${escapeHtml(e[4])}</span><span class="d">lost ${formatDuration(e[6] ?? 0)} · ${e[2]}</span></li>`).join('')}</ul>` : ''}
    ${losses.length ? `<h3>Buffer losses</h3><ul class="list" id="loss-list">${losses.slice(0, 500).map((e, i) => `<li data-i="${i}"><span class="n mono">${(e[1] / 1e6).toFixed(6)} ms · tid ${e[0]} · cpu ${e[2]}</span></li>`).join('')}</ul>` : ''}
    <h3>About times</h3>
    <p class="muted">Intel PT only timestamps every few hundred nanoseconds unless recorded with --cycle-accurate. The viewer spreads the branches between two timing updates evenly over that interval (weighted by instruction count), so sub-microsecond durations are estimates; ordering is exact.</p>`;
  $('#error-list')?.addEventListener('click', e => { const li = e.target.closest('li'); if (!li) return; const m = errors[Number(li.dataset.i)]; const end = m[5] ?? m[1]; const pad = Math.max(2000, (end - m[1]) * 2); timeline.zoomToTime(m[1] - pad, end + pad, m[0]); });
  $('#loss-list')?.addEventListener('click', e => { const li = e.target.closest('li'); if (!li) return; const m = losses[Number(li.dataset.i)]; timeline.zoomToTime(m[1] - 20000, m[1] + 20000, m[0]); });
}

// ----- layout -----

function setupSplitter() {
  const splitter = $('#splitter'), side = $('#side');
  splitter.onpointerdown = e => {
    splitter.setPointerCapture(e.pointerId);
    const startX = e.clientX, startWidth = side.offsetWidth;
    splitter.onpointermove = m => { side.style.width = `${Math.max(260, Math.min(window.innerWidth - 300, startWidth - (m.clientX - startX)))}px`; };
    splitter.onpointerup = () => { splitter.onpointermove = null; };
  };
}

// ----- URL state -----

let hashTimer;
function scheduleHash() {
  clearTimeout(hashTimer);
  hashTimer = setTimeout(() => {
    // Throws in sandboxed iframes (opaque origin): the URL state is a convenience only.
    try { history.replaceState(null, '', `#t=${timeline.t0.toFixed(3)},${timeline.t1.toFixed(3)}`); } catch { /* ignore */ }
  }, 300);
}

function restoreHash() {
  const m = /t=([-\d.e]+),([-\d.e]+)/.exec(location.hash);
  if (!m) return false;
  timeline.setView(Number(m[1]), Number(m[2]));
  return true;
}
