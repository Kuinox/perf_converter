# PerfConverter

Record a program with **Intel Processor Trace** (every branch it takes), including **.NET JIT-compiled
code**, then:

- explore it in a **web viewer** that stays at 60 fps on millions of calls, from the whole run down to every
  executed instruction with its disassembly;
- work on it **with your agent**: the agent sees what you select in the viewer, answers your questions there,
  and points at things (select, highlight, annotate) through MCP;
- query it with **SQL**: Parquet tables with ready-made DuckDB views and a README, so an agent can analyse a
  trace without knowing this code base.

```bash
dotnet tool install -g PerfConverter            # the 'perfconverter' command (Linux x64)

perfconverter record -o mytrace -- dotnet bin/Release/net10.0/MyApp.dll --some-arg
perfconverter view mytrace                       # builds the report, opens http://127.0.0.1:7300/

cd mytrace/parquet && duckdb -init views.sql -c "SELECT method, calls, self_ns/1e6 AS self_ms FROM function_profile WHERE is_jit ORDER BY self_ns DESC LIMIT 20"
```

## Requirements

- Linux on an Intel CPU with Intel PT (`ls /sys/bus/event_source/devices/intel_pt`); not available in most VMs.
- `perf` (tested with 6.12), .NET 10 SDK, `gcc` (builds the dlfilter shim).
- Optional: `llvm-symbolizer` / `llvm-nm` for native source lines and symbols.
- Permissions: user-space tracing needs `kernel.perf_event_paranoid <= 2` and enough locked memory for
  the AUX buffer (`--aux-buffer-mb`, default 64 MiB). Run as root, raise `ulimit -l`, or raise
  `kernel.perf_event_mlock_kb`. Kernel tracing (`--kernel`) needs root.

## Build

```bash
git submodule update --init --recursive Plank   # Perfetto protos: see "Perfetto" below
dotnet publish CLI/CLI.csproj -c Release -r linux-x64 --self-contained false /p:UseAppHost=false
# -> CLI/bin/Release/net10.0/linux-x64/publish/{CLI.dll, PerfConverter.so, viewer/, …}
dotnet pack CLI/CLI.csproj -c Release -o out    # dotnet tool package (PerfConverter.<version>.nupkg)
dotnet tool install -g PerfConverter --add-source out
```

Publishing the CLI also publishes the NativeAOT dlfilter `PerfConverter.so` next to it. From a checkout,
`dotnet CLI.dll <command>` is the same as `perfconverter <command>`.

## Usage

### `record`: trace and convert in one go

```
perfconverter record [options] -- <command> [args...]
  -o, --output <dir>      output directory (default ./trace-<timestamp>)
  --kernel                also trace kernel code (root): interrupt / fault / syscall causes and kernel stacks
  --cycle-accurate        cyc/mtc packets: finer timestamps, bigger trace
  --aux-buffer-mb <n>     Intel PT buffer per CPU (default 64); too small => data loss (aux_loss)
  --instructions          also emit a row per instruction (huge)
  --no-convert            only record + inject JIT code
  --no-stacks             skip call-stack reconstruction
  --no-dotnet             do not set the .NET jitdump environment
  --disable-r2r           DOTNET_ReadyToRun=0 (all code JIT-compiled; only useful with --no-code-snapshot)
  --no-code-snapshot      do not load the code snapshot startup hook (see below)
  --no-ui                 plain progress output (automatic when not on a terminal)
```

Output:

```
mytrace/perf.data        raw Intel PT recording
mytrace/jit/             .NET jitdump + one ELF image per JIT-compiled method
mytrace/perf.jit.data    recording with the JIT images injected
mytrace/parquet/         the tables, views.sql and README.md (start here)
```

What `record` does for .NET (all verified on .NET 10, perf 6.12):

| setting | why |
|---|---|
| `DOTNET_PerfMapEnabled=2` | the runtime writes a jitdump describing each JIT-compiled method (jitdump only: the text map is overhead) |
| `DOTNET_PerfMapStubGranularity=2` | without it the jitdump is truncated and almost no method is injected |
| `JITDUMP_USE_ARCH_TIMESTAMP=1` | TSC timestamps in the jitdump; perf refuses `-k` (clockid) with Intel PT |
| `DOTNET_PerfMapJitDumpPath=<out>/jit` | keeps the jitdump and generated images with the trace instead of `/tmp` |
| `DOTNET_EnableWriteXorExecute=0` | JIT code at a single address |
| `DOTNET_STARTUP_HOOKS=…CodeSnapshotHook.dll` | at exit, snapshots the process's JIT/stub code (`jit/code-<pid>.snapshot`) |
| jitdump repair (`CLI/JitDumpAugmenter.cs`) | adds code the runtime never logged or logged too short (interface dispatch stubs, …) and refreshes stubs patched after logging (GC write barrier) |
| `perf inject --jit` | turns the jitdump into ELF images so Intel PT decoding can follow JIT code |

Why the repair matters: Intel PT only records branch outcomes, and perf rebuilds the path by walking the
code bytes. Wherever its bytes are missing or stale it reports a decode error and skips ahead, losing
the calls in between. On a test program with interface calls, exceptions, async and locks, the raw
jitdump gave thousands of decode errors and lost ~99.7% of the interface calls; with the repair, 5 errors
and the measured call counts match the program (ReadyToRun kept on, as in production).

### `convert`: an existing recording

```bash
perfconverter convert perf.data -o parquet_output      # or the legacy form: perfconverter perf.data -o ...
```

Default `perf script` arguments: `-f --itrace=be --no-inline` (branches and decode errors). Override with
`--perf-args`; `--instructions` adds `i0ns`.

### `view`: the trace viewer

```bash
perfconverter view mytrace            # a record output dir, a parquet dir or a report dir
perfconverter report mytrace/parquet  # only build the static report (mytrace/report)
```

The report is a static folder: the viewer plus a binary index of frames, branches and disassembled code
([docs/report-format.md](docs/report-format.md)); expect a size similar to the parquet output. `view`
serves it with HTTP range requests and adds the live agent channel; any static server that supports range
requests also works for browsing without the agent.

- **Timeline**: one flame chart per thread; colour = function (managed code warm, native cool, runtime
  stubs grey). Wheel / W S zoom around the cursor, drag / A D pan, Shift+drag zooms to a range,
  click selects, double-click zooms to a call, arrows walk the call tree (parent, child, siblings).
- **CPU lane**: under each thread header, when the thread was not running its own code: interrupts and
  faults, system calls, and off-CPU time (preempted or blocked, from context switches), which also
  shades the frames.
- **Interrupts in the stack**: an interrupt or fault nests under the function it interrupted, so the stack
  continues across it. Recorded with `--kernel` (root), its frames are the kernel's: what caused it
  (`asm_exc_page_fault`, `asm_sysvec_apic_timer_interrupt`, a syscall…) and what the kernel did (e.g.
  `filemap_fault → io_schedule`: a major fault waiting for disk). The CPU lane names the cause; kernel code
  is disassembled from the kernel copy perf saves (`perf.data/kcore_dir`). Recorded user space only (the
  default), nothing is known about that time: the viewer shows a hole across the thread's stack (a dark
  purple band, "kernel not recorded"), and a toolbar badge says the kernel was not recorded. In the Parquet
  data, the interrupt is one `[interrupt]` frame (kind 2) covering the time in the kernel.
- **Instruction counts**: every frame has its exact executed instruction count (total and self; cycles and
  IPC when recorded with `--cycle-accurate`), on its label and in its details. "Executed instructions"
  lists the frame's instruction stream with loops collapsed (`×2000 Leaf …`), and each block's disassembly.
- **Instruction axis**: switch the x axis from time to instructions executed. Positions are exact (no
  interpolation between timing packets); each thread is placed on its own instruction count.
- **Instructions**: zoom in and the lane under each thread header shows the executed code blocks, then
  every instruction (call / return / jump / branch coloured) with its disassembly. Click one to see the
  whole block, in execution order.
- **Details**: duration, self time, JIT tier, module, source line, frame id, call path, callees.
- **Functions**: calls / self / total / longest call per function; click to highlight every call and jump
  to the longest one. `/` highlights by name (substring or `/regex/`).
- **Data quality**: Intel PT decode errors drawn as the window where the trace is missing (from the last
  branch decoded before the error to the first one after it, "trace lost 376 ns"), buffer losses, and a list.
- **Instructions tab**: the instructions the selected thread executed in the visible range, in order and
  grouped by function (every instruction when zoomed in, loops collapsed otherwise); click one to jump there.
- **Agent**: talk to your agent about what you are looking at (below).

Performance: the frame index is organised by zoom level (each call stored once, in the level where it
becomes one pixel wide), so each frame draws only what is on screen. On a 9-million-call trace, a sweep
from the whole run (270 ms) down to 10 ns costs 0.8 ms of JavaScript per frame on average (2 ms p95),
with one WebGL draw call.

### Your agent in the viewer (MCP)

`perfconverter mcp` is an MCP server (stdio); `view` also serves it over HTTP at `/mcp`. Tools:

| tool | what it does |
|---|---|
| `open_trace(path)` | build the report if needed, serve the viewer, return its URL for the user |
| `wait_for_user_message()` | wait for a question typed in the viewer's Agent tab; returns it with the user's view and selection |
| `get_view()` | what the user is looking at: time range, selected frame or instruction, highlight |
| `reply(text)` | answer in the Agent tab |
| `show_frame(frame_id)`, `goto(start, end, tid)` | select / zoom (frame ids and times from SQL work directly) |
| `highlight(pattern)`, `annotate(start, end, text)` | point at things on the timeline |
| `sql(query)` | DuckDB over the trace's views (`frames`, `function_profile`, `call_edges`, `branches`, …) |

Claude Code: install the plugin from this repository (MCP server + a skill describing the workflow):

```
/plugin marketplace add Kuinox/perf_converter
/plugin install trace-viewer@perf-converter
```

Other agents: register `perfconverter mcp` as a stdio MCP server, or point them at `http://127.0.0.1:7300/mcp`
while `perfconverter view` runs. Then ask the agent to open a trace and watch the viewer; type questions
in the Agent tab.

## Output tables

See the `README.md` generated next to the Parquet files (source: [`CLI/QueryKit.cs`](CLI/QueryKit.cs)) for
the full description and query recipes. In short:

| view (`views.sql`) | raw file | one row per |
|---|---|---|
| `frames`, `frame_times` | `stack_frames.parquet` | reconstructed function invocation (call → return) with `parent_frame_id`, inclusive and self time |
| `function_profile`, `call_edges` | – | aggregates over `frames` |
| `branches` | `pid=<pid>/tid=<tid>/branches.parquet` | taken branch, in order (`seq`) per thread |
| `instructions` | `pid=<pid>/tid=<tid>/instructions.parquet` | instruction (only with `--instructions`) |
| `locations` | `source_locations.parquet` | distinct code address → symbol, DSO, source line |
| `aux_loss` | `aux_loss.parquet` | trace buffer overflow (data lost) |
| `decode_errors` | `decode_errors.parquet` | Intel PT decoder error (data lost until resync) |

## How it works

1. `perf record -e intel_pt//u` captures the trace (`PerfCapture` builds the command line).
2. `perf inject --jit` merges .NET JIT code images.
3. `perf script --itrace=be --dlfilter PerfConverter.so` decodes the trace; the dlfilter is C# compiled with
   NativeAOT into a shared library (`PerfConverter/`, `native/exports.c`). It streams samples through a
   resolver pipeline (symbols via perf, source lines via `llvm-symbolizer`) into Parquet written with
   [Plank](https://github.com/Kuinox/Plank) (`Temp.Schema/Schema/*` are the schemas).
4. `StackFixer` rebuilds call stacks from call/return branches, resynchronising on trace gaps and AUX
   losses, and writes `stack_frames.parquet` (run in-process by the CLI; also a standalone tool).
5. `QueryKit` writes `views.sql` and `README.md` next to the data.

Other tools:

- `PerfToPerfetto <parquet_dir> <out.perfetto-trace>`: stack frames as a Perfetto trace for ui.perfetto.dev.
- `SymbolResolutionQuality`: reports how many addresses got symbols/source lines.

## Tests

```bash
dotnet test Temp.Schema.Tests/Temp.Schema.Tests.csproj
dotnet test PerfCapture.Tests/PerfCapture.Tests.csproj          # needs perf; some cases need Intel PT
# E2E (Intel PT machine, after publishing CLI, StackFixer and PerfToPerfetto):
dotnet publish StackFixer/StackFixer.csproj -c Release -r linux-x64 --self-contained false /p:UseAppHost=false
dotnet publish PerfToPerfetto/PerfToPerfetto.csproj -c Release -r linux-x64 --self-contained false /p:UseAppHost=false
dotnet test PerfConverter.E2E.Tests/PerfConverter.E2E.Tests.csproj --filter TestCategory=E2E
```

The E2E suite records C programs with known call chains and checks reconstructed stacks against sampled
call graphs, and records a .NET program (`Targets/dotnet`) through `record` to check the managed call tree.

## Perfetto

`Perfetto.Protos` compiles `perfetto-submodule/protos/perfetto/trace/perfetto_trace.proto`. The full
Perfetto submodule is large; fetching only that file is enough:

```bash
C=$(git ls-tree HEAD Perfetto.Protos/perfetto-submodule | awk '{print $3}')
mkdir -p Perfetto.Protos/perfetto-submodule/protos/perfetto/trace
curl -fL https://raw.githubusercontent.com/google/perfetto/$C/protos/perfetto/trace/perfetto_trace.proto \
  -o Perfetto.Protos/perfetto-submodule/protos/perfetto/trace/perfetto_trace.proto
```

## Limitations

- Managed code has method names but no source lines: the .NET jitdump carries no debug info.
- The code snapshot is taken when the process exits normally (`ProcessExit`); a killed or crashing process
  is decoded with the unrepaired jitdump (more decode errors, see `decode_errors`). Code patched several
  times during the run is decoded with its final bytes.
- Without `--cycle-accurate`, timestamps have roughly 0.3 µs granularity.
- .NET on-stack replacement (OSR) transitions go through runtime helpers; a few frames around them can get the wrong parent.
- Whole-program traces are big: runtime startup dominates short programs, and long runs can overflow the AUX buffer (see `aux_loss`).
