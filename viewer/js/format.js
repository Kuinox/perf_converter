// Formatting and colours.

export function formatDuration(ns) {
  if (!isFinite(ns)) return '–';
  const a = Math.abs(ns);
  if (a < 1) return `${(ns * 1000).toFixed(0)} ps`;
  if (a < 1e3) return `${ns.toFixed(a < 10 ? 2 : a < 100 ? 1 : 0)} ns`;
  if (a < 1e6) return `${(ns / 1e3).toFixed(a < 1e4 ? 2 : a < 1e5 ? 1 : 0)} µs`;
  if (a < 1e9) return `${(ns / 1e6).toFixed(a < 1e7 ? 2 : a < 1e8 ? 1 : 0)} ms`;
  return `${(ns / 1e9).toFixed(3)} s`;
}

/** Time since trace start, in ms, with enough decimals for the given tick step (ns). */
export function formatTime(ns, step) {
  const decimals = Math.min(9, Math.max(0, Math.ceil(-Math.log10(step / 1e6) - 1e-9)));
  return `${(ns / 1e6).toFixed(decimals)} ms`;
}

export function niceStep(rough) {
  const p = 10 ** Math.floor(Math.log10(rough));
  const m = rough / p;
  return (m < 1.5 ? 1 : m < 3.5 ? 2 : m < 7.5 ? 5 : 10) * p;
}

/** 'instance float64 [App] Circle::Area()' -> 'Circle::Area()' (drops return type and assembly). */
export function shortName(name) {
  const m = /\] (.+)$/.exec(name);
  if (m && name.indexOf('::') > name.indexOf('] ')) return m[1];
  return name;
}

/** Progressively shorter labels for a frame: full short name, without arguments, method only. */
export function labelVariants(name) {
  const short = shortName(name);
  const paren = short.indexOf('(');
  const noArgs = paren > 0 ? short.slice(0, paren) : short;
  const sep = noArgs.lastIndexOf('::');
  const method = sep >= 0 ? noArgs.slice(sep + 2) : noArgs;
  return [short, noArgs, method];
}

function hash(s) {
  let h = 2166136261;
  for (let i = 0; i < s.length; i++) { h ^= s.charCodeAt(i); h = Math.imul(h, 16777619); }
  return h >>> 0;
}

function hslToRgba(h, s, l) {
  const k = n => (n + h / 30) % 12;
  const a = s * Math.min(l, 1 - l);
  const f = n => l - a * Math.max(-1, Math.min(k(n) - 3, Math.min(9 - k(n), 1)));
  const r = Math.round(f(0) * 255), g = Math.round(f(8) * 255), b = Math.round(f(4) * 255);
  return (255 << 24 | b << 16 | g << 8 | r) >>> 0;
}

/** Colour family by kind of code, hue by function so the same function always has the same colour. */
export function colorFor(name, isJit, isKernel = false) {
  const h = hash(shortName(name));
  const jitter = (h % 1000) / 1000;
  if (name === '[interrupt]') return hslToRgba(300, 0.6, 0.5);
  if (isKernel) return hslToRgba(345 + jitter * 25, 0.5, 0.42 + ((h >>> 10) % 100) / 1000); // kernel: red / rose
  if (name.startsWith('stub ') || name === 'ThePreStub') return hslToRgba(220, 0.08, 0.42 + jitter * 0.1);
  if (name === '[kernel]') return hslToRgba(0, 0.55, 0.42);
  if (name.includes('+0x')) return hslToRgba(230, 0.1, 0.34 + jitter * 0.08);
  if (isJit) return hslToRgba(18 + jitter * 42, 0.72, 0.52 + ((h >>> 10) % 100) / 1000);  // managed: warm
  return hslToRgba(170 + jitter * 70, 0.42, 0.40 + ((h >>> 10) % 100) / 1000);          // native: cool
}

export const INSTRUCTION_COLORS = [
  hslToRgba(210, 0.15, 0.46),  // other
  hslToRgba(130, 0.5, 0.45),   // call
  hslToRgba(0, 0.6, 0.52),     // return
  hslToRgba(275, 0.45, 0.55),  // jump
  hslToRgba(45, 0.7, 0.5),     // conditional branch
  hslToRgba(320, 0.6, 0.5),    // interrupt / exception
];

export function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
}

/** 1234 -> '1.2k', 3_400_000 -> '3.4M'. With a tick step, keeps enough digits to tell ticks apart. */
export function formatCount(n, step) {
  const a = Math.abs(n);
  const [div, unit] = a >= 1e9 ? [1e9, 'G'] : a >= 1e6 ? [1e6, 'M'] : a >= 1e3 ? [1e3, 'k'] : [1, ''];
  let decimals = div === 1 ? 0 : a / div >= 100 ? 0 : 1;
  if (step !== undefined && div > 1) decimals = Math.min(6, Math.max(decimals, Math.ceil(Math.log10(div / step) - 1e-9)));
  return `${(n / div).toFixed(decimals)}${unit}`;
}
