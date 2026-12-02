---
name: intel-pt-trace
description: Record a program (C#/.NET or native) with Intel PT on Linux, convert it to Parquet, and investigate it - alone with SQL, or together with the user in the PerfConverter trace viewer (they click on frames and ask questions, you answer and point at things). Use for "why is this slow", "what does this code actually execute", call counts, call paths, JIT/tiering, or exploring a perf/Intel PT trace.
---

# Intel PT traces with PerfConverter

`perfconverter` (dotnet tool, Linux x64, Intel CPU) turns an Intel PT recording into Parquet tables, a
reconstructed call tree, and a web report that shows every call and, zoomed in, every executed instruction.

## 1. Get a trace

```bash
perfconverter record -o mytrace -- dotnet bin/Release/net10.0/App.dll args   # trace + convert + stacks
perfconverter convert perf.data -o out/parquet                                  # an existing perf.data
```

`record` needs Intel PT (`/sys/bus/event_source/devices/intel_pt`), `perf`, and locked memory for the trace
buffer (root, or a raised `ulimit -l`). For .NET it sets the jitdump environment, snapshots JIT code at exit
to repair the runtime's code map, and runs `perf inject --jit` - the process must exit normally.
Keep traces short: expect roughly 300 MB of output (parquet, and as much again for the viewer report) per 100 ms of busy code.

## 2. Work with the user in the viewer (MCP tools of the `trace-viewer` server)

1. `open_trace(path)` - a `record` output dir, a parquet dir or a report dir. Builds the report if needed and
   returns a URL: **give the URL to the user** and ask them to open it.
2. Loop: `wait_for_user_message(timeout_seconds)` returns what the user typed in the viewer's Agent tab with
   their current view and selection (function, frame id, times). On timeout, call it again.
3. Investigate (`sql`, `get_view`), then show your answer in the viewer:
   - `reply(text)` - message in the Agent tab (keep it short; the user is looking at the timeline);
   - `show_frame(frame_id)` - select and zoom to a frame found with SQL;
   - `highlight(pattern)` - highlight all calls of matching functions (substring or `/regex/`);
   - `goto(start, end, tid)` / `annotate(start, end, text, tid)` - viewer times are ns since trace start;
     pass `perf_clock: true` to use SQL `start_time`/`end_time` values directly.
4. Go back to `wait_for_user_message` until the user is done.

Without MCP: `perfconverter view <dir>` serves the same viewer and prints an HTTP MCP endpoint.

## 3. SQL (tool `sql`, or DuckDB on `<dir>/parquet` with `duckdb -init views.sql`)

The parquet directory contains a README.md with every view and recipe; read it before writing queries.
Essentials:

- `frames` - one row per invocation: `frame_id`, `parent_frame_id`, `tid`, `depth`, `method`, `start_time`,
  `duration_ns`, `is_entry`, `jit_tier`, `start_reason`, `end_reason`. **Count calls with `is_entry`**
  (catch funclets, code resumed after a catch and .NET OSR bodies are frames that are not calls).
- `function_profile` (`calls`, `self_ns`, `inclusive_ns`), `call_edges` (`caller`, `callee`, `calls`).
- `branches` - every taken branch in order (`tid`, `seq`); huge: always filter by `tid` and a `seq`/time range.
- `decode_errors`, `aux_loss` - **check first**: places where trace data is missing (counts too low there).

Times: Intel PT timestamps are coarse (a few hundred ns) unless recorded with `--cycle-accurate`; counts and
order are exact, sub-microsecond durations are estimates. The viewer interpolates between timing packets.

## Pitfalls

- A function entered by a jump (interface dispatch stub, tail call) still gets a frame; stubs such as
  `stub Allocate<FixupPrecode>` / `ThePreStub` appear on first calls (method preparation).
- Interrupts and faults nest under the frame they interrupted. User space only (default): `[kernel]` frames are
  syscalls and `[interrupt]` frames (`stack = 'interrupt'`) are interrupts/faults of unknown cause. Recorded
  with `--kernel` (root): kernel frames (`stack = 'kernel'`) show the handler and what it did, e.g. page faults
  waiting on I/O (`filemap_fault → io_schedule`).
- Thousands of decode errors in a .NET trace mean the jitdump repair did not run (process killed, or not
  recorded with `perfconverter record`).
