# Report format

`perfconverter report <parquet-dir>` writes a static folder read by the web viewer (`viewer/`):

```
report/
  index.html, app.css, js/*.js    the viewer (copied from viewer/)
  data/manifest.json              threads, block indexes, settings
  data/names.json                 function display names (index = name id)
  data/locations.json             per code location: name, module, JIT tier, source file/line, entry offset
  data/profile.json               per function: calls, frames, self/inclusive/max ns, where the longest call is
  data/markers.json               decode errors, AUX losses, CPU states (interrupts, syscalls, off-CPU)
  data/t<tid>.frames.bin          frames of a thread, by level (below)
  data/t<tid>.stats.bin           per frame (same order): exact instruction position/count, cycles, branch range
  data/t<tid>.branches.bin        every taken branch of a thread, in order
  data/code.blocks.bin            disassembled straight-line code blocks
  data/code.insns.bin, code.text.json   their instructions
```

All binary data is little endian. Times are **viewer times**: nanoseconds since `manifest.timeOrigin`
(a perf clock value), as `f64`.

## Virtual time

Without cycle-accurate packets, Intel PT timestamps advance every few hundred nanoseconds, so runs of
branches share one raw time. Each branch gets a virtual time: a run of equal timestamps is spread over the
interval to the next timestamp, proportionally to the number of instructions executed after each branch,
and never wider than twice the thread's typical rate (so a run just before an off-CPU gap is not smeared
over it). Frames start and end at the virtual time of their first and last branch. Ordering is exact;
sub-microsecond durations are estimates.

## Frames: levels and blocks

The viewer must draw a 9-million-frame thread at 60 fps at any zoom without loading it. Each frame is
stored once, in the **level** where it first becomes visible:

- `levelZeroSpan` (per thread) = thread duration rounded up to a power of two (ns);
- a frame of duration `D` goes to level `L = ceil(log2(levelZeroSpan / (pixelsPerSpan * D)))`, clamped to
  `[0, 48]` (zero-length frames: 48). `pixelsPerSpan` is 2048, so a frame is at least ~1/2048 of a level-L
  span `levelZeroSpan / 2^L`, and shorter than twice that, except level 0 which holds every longer frame.

Within a level, frames are sorted by start and cut into **blocks** of 2048 records. `manifest.threads[].blocks`
lists `[level, byteOffset, count, firstStart, maxEnd, firstInstruction, maxEndInstruction]` for each block. To draw a view `[t0, t1]` at `ns/px`,
the viewer takes levels `0 .. 1 + log2(levelZeroSpan / (2048 * 0.35 * ns/px))`, and the blocks of those levels
overlapping the view, fetched with HTTP range requests and cached. Inside a block it binary-searches
`t0 - maxDuration(level)`. The work per frame depends on what is on screen, not on the trace size.

Frame record (32 bytes):

| offset | type | field |
|---|---|---|
| 0 | f64 | start (viewer ns) |
| 8 | f64 | duration (ns) |
| 16 | u32 | name id (`names.json`) |
| 20 | u32 | frame id (= `frames.frame_id` in SQL) |
| 24 | u32 | location id (`locations.json`, = `source_locations.id`) |
| 28 | u16 | depth |
| 30 | u8 | flags: 1 = entry (a call to the function's first instruction), 2 = kernel stack, 4 = JIT code |
| 31 | u8 | start reason (low 4 bits), end reason (high 4 bits): call, trace_resume, return, trace_end, aux_loss, end_of_input, unwound |

## Frame stats (instruction axis)

`t<tid>.stats.bin` has one 32-byte record per frame record, at the same byte offset:

| offset | type | field |
|---|---|---|
| 0 | f64 | instructions executed on the thread before the frame starts (exact) |
| 8 | f64 | instructions executed during the frame (inclusive) |
| 16 | f32 | self instructions (inclusive minus direct callees) |
| 20 | f32 | cycles during the frame (only with cycle-accurate recording, else 0) |
| 24 | u32 | first branch index of the frame |
| 28 | u32 | number of branches in the frame |

Instruction positions are prefix sums of the instruction counts of the code blocks executed between branches
(1 for a block without code), so they are exact where the trace has no decode error. The viewer's
instruction axis places frames on them; frames inside a level stay sorted on both axes.

## Decode errors

`markers.json` → `decodeErrors`: `[tid, start, code, message, ip, end, lostNs, instruction]`. The trace is
missing from `start` (the last branch decoded before the error) to `end` (the first branch decoded after it,
where the decoder resynchronised at the next PSB). `lostNs` is that gap on the raw perf clock;
`instruction` is the instruction position where decoding resumed.

## CPU states

`markers.json` → `cpuStates`: `[tid, start, end, kind, cpu, instruction]` where `kind` is

- `preempted` / `blocked`: off the CPU, from context switches (`switches.parquet`, recorded with
  `--switch-events`; `preempted` when switched out while runnable);
- `interrupt`: the user-space trace stopped asynchronously (interrupt, timer, page fault) and resumed;
- `syscall`: a system call; `kernel`: another trace stop.

Times are viewer times (raw switch times mapped onto the thread's virtual time); `instruction` is the
instruction position where the thread stopped.

## Branches and code

`t<tid>.branches.bin`: one 16-byte record per taken branch, in trace order, in chunks of `branchChunkSize`
(16384) records; `branchChunks` lists `[byteOffset, firstVirtualTime, instructionsBefore]` per chunk.

| offset | type | field |
|---|---|---|
| 0 | f64 | virtual time |
| 8 | u32 | code block executed after this branch, until the next one (0 = unknown) |
| 12 | u16 | perf branch flags (call, return, …) |
| 14 | u16 | reserved |

Between two taken branches the CPU executes straight-line code: from the target of branch *i* to the source
of branch *i+1*. Intel PT does not record instructions: perf rebuilds them by walking the code bytes of the
binaries, and so does the report, from the same files (the DSO or jitted image, at the DSO-relative address
perf reports, which is a file offset), with the Iced decoder for the instruction text. A block is kept only if
the last decoded instruction starts exactly at the next branch's source. The .NET E2E test checks that the
reconstructed stream is identical (address and length of every instruction) to perf's own instruction trace
(`perf script --itrace=i1i`) over a sample call; perf alone can only print raw bytes unless it is built with
capstone or given XED.

- `code.blocks.bin`: 24 bytes per block: u64 address, u32 first instruction, u32 instruction count, u32 name id, u32 module id.
- `code.insns.bin`: 8 bytes per instruction: u16 offset in block, u8 length, u8 kind (0 other, 1 call, 2 return, 3 jump, 4 conditional, 5 interrupt), u32 text id.
- `code.text.json`: instruction texts (Intel syntax).
