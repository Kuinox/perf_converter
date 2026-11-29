// Bridge between the viewer and the user's agent, through the 'perfconverter view' server:
//   - the viewer posts what the user sees (view range, selection, highlight) to api/state;
//   - messages typed in the Agent tab go to api/messages, where the agent picks them up (MCP tool);
//   - the agent drives the viewer through api/events (Server-Sent Events): navigate, select, highlight,
//     annotate, reply.
// Opened as static files (no server), the tab explains how to start the live mode.

import { escapeHtml, formatDuration, shortName } from './format.js';

export async function connectAgent({ data, timeline, showDetails, selectTab, $, highlightPattern }) {
  const log = $('#agent-log');
  const status = $('#agent-status');
  let live = false;
  try {
    const response = await fetch('api/info', { cache: 'no-store' });
    live = response.ok && (await response.json()).live === true;
  } catch { live = false; }

  const add = (role, text) => {
    const div = document.createElement('div');
    div.className = `msg ${role}`;
    div.textContent = text;
    log.appendChild(div);
    log.scrollTop = log.scrollHeight;
    if (role === 'agent' && document.querySelector('#tab-agent').classList.contains('hidden')) $('#agent-tab').classList.add('notify');
  };

  if (!live) {
    status.innerHTML = `Static report: no agent connected. Serve it with <code>perfconverter view ${escapeHtml(data.manifest.source.replace(/\/parquet\/?$/, '/report'))}</code>
      and add the MCP server it prints to your agent (Claude Code, Codex, …) to let the agent see your selection, answer here, and drive this view.`;
    $('#agent-form').classList.add('hidden');
    return { viewChanged() {} };
  }

  status.textContent = 'Connected. Messages go to your agent with the current view and selection attached.';

  const state = () => {
    const s = timeline.selection;
    return {
      view: { start: timeline.t0, end: timeline.t1, nsPerPx: timeline.nsPerPx() },
      timeOrigin: data.manifest.timeOrigin,
      highlight: timeline.highlightLabel || null,
      selection: !s ? null : s.lane
        ? { kind: 'code', tid: s.track.thread.tid, branchIndex: s.branchIndex, start: s.start, end: s.end, function: s.name !== undefined ? data.names[s.name] : null, instruction: s.instruction ? { address: '0x' + s.instruction.address.toString(16), text: s.instruction.text } : null }
        : { kind: 'frame', tid: s.tid, frameId: s.frameId, function: data.names[s.name], start: s.start, duration: s.duration, depth: s.depth, startReason: s.startReason, endReason: s.endReason },
    };
  };

  let timer;
  const push = () => {
    clearTimeout(timer);
    timer = setTimeout(() => fetch('api/state', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(state()) }).catch(() => {}), 250);
  };
  const previousSelect = timeline.callbacks.onSelect;
  timeline.callbacks.onSelect = entry => { previousSelect?.(entry); push(); };

  $('#agent-form').onsubmit = async e => {
    e.preventDefault();
    const text = $('#agent-input').value.trim();
    if (!text) return;
    $('#agent-input').value = '';
    add('user', text);
    const s = state();
    const response = await fetch('api/messages', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ text, state: s }) });
    if (!response.ok) add('system', 'Could not deliver the message.');
    else if (!(await response.json()).agentWaiting) add('system', 'Queued: your agent receives it the next time it checks the viewer (ask it to "watch the trace viewer").');
  };
  $('#agent-input').addEventListener('keydown', e => { if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) $('#agent-form').requestSubmit(); });

  const events = new EventSource('api/events');
  events.onmessage = event => {
    const command = JSON.parse(event.data);
    switch (command.type) {
      case 'message': add('agent', command.text); break;
      case 'goto': timeline.zoomToTime(command.start, command.end, command.tid); break;
      case 'highlight': $('#search').value = command.pattern ?? ''; highlightPattern(command.pattern ?? ''); break;
      case 'annotate':
        timeline.annotations.push({ tid: command.tid, start: command.start, end: command.end ?? command.start, text: command.text });
        timeline.invalidate();
        break;
      case 'clear_annotations': timeline.annotations = []; timeline.invalidate(); break;
      case 'select': selectFrame(command); break;
      case 'hello': add('system', `Agent channel open (${command.clients} viewer${command.clients === 1 ? '' : 's'}).`); break;
    }
  };
  events.onerror = () => { status.textContent = 'Connection to the server lost; retrying…'; };
  events.onopen = () => { status.textContent = 'Connected. Messages go to your agent with the current view and selection attached.'; push(); };

  /** Select a frame the agent named: zoom there, then pick it once its block is loaded. */
  function selectFrame(command) {
    timeline.zoomToTime(command.start, command.start + Math.max(command.duration, 1), command.tid);
    timeline.scrollToTrack(command.tid, command.depth ?? 0);
    let tries = 0;
    const attempt = () => {
      const thread = data.threads.find(t => t.tid === command.tid);
      const match = thread && timeline.framesIn(thread, command.start, command.start + command.duration, command.depth ?? 0, command.depth ?? 999)
        .find(f => f.frameId === command.frameId);
      if (match) { timeline.select(match); add('system', `Selected ${shortName(data.names[match.name])} (${formatDuration(match.duration)}).`); }
      else if (tries++ < 60) setTimeout(attempt, 100);
    };
    setTimeout(attempt, 300);
  }

  return { viewChanged: push };
}
