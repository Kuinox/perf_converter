import { ReportData, FLAG_ENTRY, FLAG_JIT } from './data.js';
import { Timeline } from './timeline.js';
import { escapeHtml, formatDuration, shortName } from './format.js';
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
    onStats: s => { $('#stats').textContent = `${formatDuration(timeline.t1 - timeline.t0)} · ${formatDuration(timeline.nsPerPx())}/px · ${s.rects.toLocaleString()} rects in ${s.buildMs.toFixed(1)} ms`; },
    onViewChanged: () => { agent?.viewChanged(); scheduleHash(); },
    onEscape: () => { $('#search').value = ''; $('#search-count').textContent = ''; },
  });
  restoreHash() || timeline.fitAll();

  setupTabs();
  setupSearch();
  setupFunctions();
  setupMarkers();
  setupSplitter();
  $('#fit').onclick = () => timeline.fitAll();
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
  if (!hit || hit.header || (hit.frameId === undefined && !hit.lane)) { tip.classList.add('hidden'); return; }
  let html;
  if (hit.lane) {
    const name = hit.name !== undefined ? shortName(data.names[hit.name]) : 'code';
    html = `<b>${escapeHtml(name)}</b><br>`;
    if (hit.instruction) html += `<span class="mono">0x${hit.instruction.address.toString(16)}  ${escapeHtml(hit.instruction.text)}</span><br>`;
    html += `<span class="muted">block of ${hit.instruction?.count ?? '?'} instructions · ${formatDuration(hit.end - hit.start)} · branch #${hit.branchIndex.toLocaleString()}</span>`;
  } else {
    const flags = [hit.flags & FLAG_JIT ? 'managed' : 'native', hit.flags & FLAG_ENTRY ? 'call' : 'continuation'];
    html = `<b>${escapeHtml(shortName(data.names[hit.name]))}</b><br>${formatDuration(hit.duration)} <span class="muted">· depth ${hit.depth} · ${flags.join(' · ')}${hit.endReason !== 'return' ? ` · ends: ${hit.endReason}` : ''}</span>`;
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
      <dt>Frame id</dt><dd class="mono">${entry.frameId}</dd>
      ${profileRow ? `<dt>All calls</dt><dd>${profileRow[1].toLocaleString()} calls · self ${formatDuration(profileRow[3])} · total ${formatDuration(profileRow[4])}</dd>` : ''}
    </dl>
    <div class="actions">
      <button data-act="zoom">Zoom (F)</button>
      <button data-act="highlight">Highlight all calls</button>
      <button data-act="sql">Copy SQL</button>
      <button data-act="ask">Ask agent</button>
    </div>
    <h3>Call path</h3>
    <ul class="list path">${path.map(f => `<li data-frame="${f.frameId}" style="--depth:${f.depth}"><span class="n">${escapeHtml(shortName(data.names[f.name]))}</span><span class="d">${formatDuration(f.duration)}</span></li>`).join('') || '<li class="muted">root</li>'}</ul>
    <h3>Callees (${children.length.toLocaleString()} calls visible at this zoom)</h3>
    <ul class="list children">${groups.map(g => `<li data-child="${g.name}"><span class="n">${escapeHtml(shortName(data.names[g.name]))}</span><span class="d">${g.count}× · ${formatDuration(g.time)}</span></li>`).join('') || '<li class="muted">none visible (zoom in to load short calls)</li>'}</ul>`;

  const frames = new Map([...path, ...children].map(f => [String(f.frameId), f]));
  el.querySelectorAll('[data-frame]').forEach(li => li.onclick = () => { const f = frames.get(li.dataset.frame); timeline.select(f); timeline.zoomTo(f.start, f.start + f.duration); });
  el.querySelectorAll('[data-child]').forEach(li => li.onclick = () => { const g = byName.get(Number(li.dataset.child)); timeline.select(g.first); timeline.zoomTo(g.first.start, g.first.start + g.first.duration); timeline.scrollToTrack(g.first.tid, g.first.depth); });
  el.querySelector('[data-act=zoom]').onclick = () => timeline.zoomTo(entry.start, end);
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
    timeline.zoomTo(row.maxStart, row.maxStart + row.max, row.maxTid);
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
    <p class="muted">A decode error means Intel PT decoding lost the trace until it resynchronised (usually microseconds): calls in that window are missing. A buffer loss means the trace buffer overflowed. Both are drawn as red / orange ticks on the thread headers.</p>
    ${byMessage.size ? `<h3>By kind</h3><ul class="list">${[...byMessage].map(([k, v]) => `<li><span class="n">${escapeHtml(k)}</span><span class="d">${v}</span></li>`).join('')}</ul>` : ''}
    ${errors.length ? `<h3>Decode errors</h3><ul class="list" id="error-list">${errors.slice(0, 500).map((e, i) => `<li data-i="${i}"><span class="n mono">${(e[1] / 1e6).toFixed(6)} ms · tid ${e[0]} · ${escapeHtml(e[4])}</span><span class="d">${e[2]}</span></li>`).join('')}</ul>` : ''}
    ${losses.length ? `<h3>Buffer losses</h3><ul class="list" id="loss-list">${losses.slice(0, 500).map((e, i) => `<li data-i="${i}"><span class="n mono">${(e[1] / 1e6).toFixed(6)} ms · tid ${e[0]} · cpu ${e[2]}</span></li>`).join('')}</ul>` : ''}
    <h3>About times</h3>
    <p class="muted">Intel PT only timestamps every few hundred nanoseconds unless recorded with --cycle-accurate. The viewer spreads the branches between two timing updates evenly over that interval (weighted by instruction count), so sub-microsecond durations are estimates; ordering is exact.</p>`;
  $('#error-list')?.addEventListener('click', e => { const li = e.target.closest('li'); if (!li) return; const m = errors[Number(li.dataset.i)]; timeline.zoomTo(m[1] - 2000, m[1] + 2000, m[0]); });
  $('#loss-list')?.addEventListener('click', e => { const li = e.target.closest('li'); if (!li) return; const m = losses[Number(li.dataset.i)]; timeline.zoomTo(m[1] - 20000, m[1] + 20000, m[0]); });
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
