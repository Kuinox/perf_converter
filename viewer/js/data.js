// Report data access: manifest, string tables, and lazily fetched binary blocks (HTTP range requests).
// Layout: docs/report-format.md (written by PerfConverter.Report).

export const FRAME_RECORD = 32;      // f64 start, f64 dur, u32 name, u32 frameId, u32 location, u16 depth, u8 flags, u8 reasons
export const BRANCH_RECORD = 16;     // f64 vtime, u32 block, u16 flags, u16 reserved
export const FLAG_ENTRY = 1, FLAG_KERNEL = 2, FLAG_JIT = 4, FLAG_INTERRUPT = 8;
export const REASONS = ['call', 'trace_resume', 'return', 'trace_end', 'aux_loss', 'end_of_input', 'unwound'];

/** A parsed block of frame records, zero-copy typed-array views over the fetched bytes. */
export class FrameBlock {
  constructor(buffer, count, level, stats) {
    this.count = count;
    this.level = level;
    this.f64 = new Float64Array(buffer);   // [i*4] start, [i*4+1] duration
    this.u32 = new Uint32Array(buffer);    // [i*8+4] name, [i*8+5] frameId, [i*8+6] location
    this.u16 = new Uint16Array(buffer);    // [i*16+14] depth
    this.u8 = new Uint8Array(buffer);      // [i*32+30] flags, [i*32+31] reasons
    // Stats (same order): [i*4] first instruction, [i*4+1] instructions; f32 [i*8+4] self instructions, [i*8+5] cycles;
    // u32 [i*8+6] first branch, [i*8+7] branch count.
    this.s64 = stats ? new Float64Array(stats) : null;
    this.s32 = stats ? new Float32Array(stats) : null;
    this.su32 = stats ? new Uint32Array(stats) : null;
    // Longest frame of the block, per axis, for exact culling of frames that start before the view.
    let maxTime = 0, maxInstructions = 0;
    for (let i = 0; i < count; i++) {
      if (this.f64[i * 4 + 1] > maxTime) maxTime = this.f64[i * 4 + 1];
      if (this.s64 && this.s64[i * 4 + 1] > maxInstructions) maxInstructions = this.s64[i * 4 + 1];
    }
    this.maxDuration = [maxTime, maxInstructions];
  }
  instructionStart(i) { return this.s64 ? this.s64[i * 4] : 0; }
  instructions(i) { return this.s64 ? this.s64[i * 4 + 1] : 0; }
  selfInstructions(i) { return this.s32 ? this.s32[i * 8 + 4] : 0; }
  cycles(i) { return this.s32 ? this.s32[i * 8 + 5] : 0; }
  firstBranch(i) { return this.su32 ? this.su32[i * 8 + 6] : 0; }
  branchCount(i) { return this.su32 ? this.su32[i * 8 + 7] : 0; }
  /** First record whose instruction start is >= x (same order as start time). */
  lowerBoundInstruction(x) {
    let lo = 0, hi = this.count;
    while (lo < hi) { const mid = (lo + hi) >> 1; if (this.s64[mid * 4] < x) lo = mid + 1; else hi = mid; }
    return lo;
  }
  start(i) { return this.f64[i * 4]; }
  duration(i) { return this.f64[i * 4 + 1]; }
  name(i) { return this.u32[i * 8 + 4]; }
  frameId(i) { return this.u32[i * 8 + 5]; }
  location(i) { return this.u32[i * 8 + 6]; }
  depth(i) { return this.u16[i * 16 + 14]; }
  flags(i) { return this.u8[i * 32 + 30]; }
  reasons(i) { return this.u8[i * 32 + 31]; }
  /** First record whose start is >= t (records are sorted by start). */
  lowerBound(t) {
    let lo = 0, hi = this.count;
    while (lo < hi) { const mid = (lo + hi) >> 1; if (this.f64[mid * 4] < t) lo = mid + 1; else hi = mid; }
    return lo;
  }
}

export class BranchChunk {
  constructor(buffer, count, firstIndex) {
    this.count = count;
    this.firstIndex = firstIndex;
    this.f64 = new Float64Array(buffer); // [i*2] vtime
    this.u32 = new Uint32Array(buffer);  // [i*4+2] block
    this.u16 = new Uint16Array(buffer);  // [i*8+6] flags
  }
  time(i) { return this.f64[i * 2]; }
  block(i) { return this.u32[i * 4 + 2]; }
  flags(i) { return this.u16[i * 8 + 6]; }
  lowerBound(t) {
    let lo = 0, hi = this.count;
    while (lo < hi) { const mid = (lo + hi) >> 1; if (this.f64[mid * 2] < t) lo = mid + 1; else hi = mid; }
    return lo;
  }
}

/** Fetches byte ranges; falls back to caching the whole file when the server ignores Range. */
class RangeFetcher {
  constructor(base) { this.base = base; this.whole = new Map(); this.rangeOk = true; }
  async get(file, offset, length) {
    const url = this.base + file;
    if (this.whole.has(file)) return (await this.whole.get(file)).slice(offset, offset + length);
    if (this.rangeOk) {
      const response = await fetch(url, { headers: { Range: `bytes=${offset}-${offset + length - 1}` } });
      if (response.status === 206) return await response.arrayBuffer();
      if (!response.ok) throw new Error(`${url}: HTTP ${response.status}`);
      // 200: the server sent the whole file.
      this.rangeOk = false;
      const whole = response.arrayBuffer();
      this.whole.set(file, whole);
      return (await whole).slice(offset, offset + length);
    }
    const whole = fetch(url).then(r => { if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`); return r.arrayBuffer(); });
    this.whole.set(file, whole);
    return (await whole).slice(offset, offset + length);
  }
}

/** Least-recently-used cache of loaded blocks, bounded by bytes. */
class BlockCache {
  constructor(maxBytes) { this.maxBytes = maxBytes; this.bytes = 0; this.map = new Map(); }
  get(key) {
    const entry = this.map.get(key);
    if (entry) { this.map.delete(key); this.map.set(key, entry); }
    return entry;
  }
  set(key, entry, bytes) {
    this.map.set(key, entry);
    entry.bytes = bytes;
    this.bytes += bytes;
    for (const [k, e] of this.map) {
      if (this.bytes <= this.maxBytes) break;
      if (e.pending) continue;
      this.map.delete(k);
      this.bytes -= e.bytes;
    }
  }
}

export class ReportData {
  constructor(base = 'data/') {
    this.base = base;
    this.fetcher = new RangeFetcher(base);
    this.cache = new BlockCache(768 * 1024 * 1024);
    this.onLoaded = () => {};
    this.code = null;
    this.codePromise = null;
    this.locations = null;
    this.locationsPromise = null;
  }

  async open() {
    const [manifest, names, profile, markers] = await Promise.all([
      this.json('manifest.json'), this.json('names.json'), this.json('profile.json'), this.json('markers.json'),
    ]);
    this.manifest = manifest;
    this.names = names;
    this.profile = profile;
    this.markers = markers;
    this.threads = manifest.threads.map((t, index) => {
      const levels = [];
      for (const [level, offset, count, start, maxEnd, instructionStart = 0, instructionMaxEnd = 0] of t.blocks) {
        (levels[level] ??= []).push({ level, offset, count, start, maxEnd, instructionStart, instructionMaxEnd, key: `${t.tid}:f:${offset}` });
      }
      // Longest possible frame of a level (level 0 holds everything longer).
      const maxDuration = levels.map((_, l) => l === 0 ? Infinity : 2 * t.levelZeroSpan / (manifest.pixelsPerSpan * 2 ** l));
      return { ...t, index, levels, maxDuration };
    });
    this.start = Math.min(...this.threads.map(t => t.start));
    this.end = Math.max(...this.threads.map(t => t.end));
    this.maxInstructions = Math.max(0, ...this.threads.map(t => t.instructions ?? 0));
    // CPU states (interrupts, syscalls, off-CPU) by thread, sorted by start.
    this.cpuStates = new Map();
    for (const state of markers.cpuStates ?? []) {
      const [tid] = state;
      if (!this.cpuStates.has(tid)) this.cpuStates.set(tid, []);
      this.cpuStates.get(tid).push(state);
    }
    for (const list of this.cpuStates.values()) list.sort((a, b) => a[1] - b[1]);
    // Was the kernel traced (record --kernel)? Then kernel entries have handler names.
    this.kernelTraced = (markers.cpuStates ?? []).some(state => state[6]);
    // Decode errors by thread: [tid, start, code, message, ip, end, lostNs, instruction].
    this.decodeErrors = new Map();
    for (const e of markers.decodeErrors ?? []) {
      if (!this.decodeErrors.has(e[0])) this.decodeErrors.set(e[0], []);
      this.decodeErrors.get(e[0]).push(e);
    }
  }

  async json(file) {
    const response = await fetch(this.base + file);
    if (!response.ok) throw new Error(`${file}: HTTP ${response.status}`);
    return response.json();
  }

  /** Returns the parsed block if loaded, else starts loading it (onLoaded is called) and returns null. */
  frameBlock(thread, block) {
    const entry = this.cache.get(block.key);
    if (entry) return entry.value ?? null;
    const pending = { pending: true, value: null };
    this.cache.set(block.key, pending, 0);
    const length = block.count * FRAME_RECORD;
    Promise.all([
      this.fetcher.get(thread.frameFile, block.offset, length),
      thread.statsFile ? this.fetcher.get(thread.statsFile, block.offset, length) : Promise.resolve(null),
    ]).then(([buffer, stats]) => {
      pending.pending = false;
      pending.value = new FrameBlock(buffer, block.count, block.level, stats);
      this.cache.map.delete(block.key);
      this.cache.set(block.key, pending, buffer.byteLength * (stats ? 2 : 1));
      this.onLoaded();
    }).catch(error => { console.error(error); pending.pending = false; });
    return null;
  }

  branchChunk(thread, chunkIndex) {
    const key = `${thread.tid}:b:${chunkIndex}`;
    const entry = this.cache.get(key);
    if (entry) return entry.value ?? null;
    const pending = { pending: true, value: null };
    this.cache.set(key, pending, 0);
    const chunks = thread.branchChunks;
    const offset = chunks[chunkIndex][0];
    const count = Math.min(thread.branchChunkSize, thread.branches - chunkIndex * thread.branchChunkSize);
    this.fetcher.get(thread.branchFile, offset, count * BRANCH_RECORD).then(buffer => {
      pending.pending = false;
      pending.value = new BranchChunk(buffer, count, chunkIndex * thread.branchChunkSize);
      this.cache.map.delete(key);
      this.cache.set(key, pending, buffer.byteLength);
      this.onLoaded();
    }).catch(error => { console.error(error); pending.pending = false; });
    return null;
  }

  /** Promise of a branch chunk (for listings that need a whole range, not just what is on screen). */
  branchChunkAsync(thread, chunkIndex) {
    const loaded = this.branchChunk(thread, chunkIndex);
    if (loaded) return Promise.resolve(loaded);
    return new Promise((resolve, reject) => {
      let tries = 0;
      const poll = () => {
        const chunk = this.cache.get(`${thread.tid}:b:${chunkIndex}`)?.value;
        if (chunk) resolve(chunk);
        else if (tries++ > 600) reject(new Error('branch chunk did not load'));
        else setTimeout(poll, 20);
      };
      poll();
    });
  }

  /** Instruction position of each branch of a chunk (needs the code tables for block sizes). */
  chunkInstructions(thread, chunkIndex, chunk) {
    if (chunk.instructions) return chunk.instructions;
    const code = this.code;
    if (!code) return null;
    const positions = new Float64Array(chunk.count + 1);
    positions[0] = thread.branchChunks[chunkIndex][2] ?? 0;
    for (let i = 0; i < chunk.count; i++) {
      const block = chunk.u32[i * 4 + 2];
      positions[i + 1] = positions[i] + Math.max(1, block ? code.count(block) : 1);
    }
    chunk.instructions = positions;
    return positions;
  }

  /** Disassembly tables, loaded on first use (instruction-level zoom). */
  loadCode() {
    if (this.code || !this.manifest.instructions) return this.code;
    this.codePromise ??= Promise.all([
      fetch(this.base + 'code.blocks.bin').then(r => r.arrayBuffer()),
      fetch(this.base + 'code.insns.bin').then(r => r.arrayBuffer()),
      this.json('code.text.json'),
    ]).then(([blocks, insns, text]) => {
      const blockU32 = new Uint32Array(blocks);
      const insnU8 = new Uint8Array(insns);
      this.code = {
        blockCount: blocks.byteLength / 24,
        address: i => blockU32[i * 6] + blockU32[i * 6 + 1] * 4294967296,
        first: i => blockU32[i * 6 + 2],
        count: i => blockU32[i * 6 + 3],
        name: i => blockU32[i * 6 + 4],
        insnOffset: j => new Uint16Array(insns, j * 8, 1)[0],
        insnU16: new Uint16Array(insns),
        insnU32: new Uint32Array(insns),
        insnU8,
        text,
      };
      this.onLoaded();
    }).catch(error => console.error(error));
    return null;
  }

  loadLocations() {
    if (this.locations) return this.locations;
    this.locationsPromise ??= this.json('locations.json').then(l => { this.locations = l; this.onLoaded(); });
    return null;
  }

  describeLocation(locationId) {
    const l = this.locations;
    if (!l || locationId >= l.name.length) return null;
    return {
      dso: l.dsos[l.dso[locationId]],
      tier: l.tiers[l.tier[locationId]],
      file: l.files[l.file[locationId]],
      line: l.line[locationId],
      offset: l.offset[locationId],
      address: l.address[locationId],
    };
  }
}
