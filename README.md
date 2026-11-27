# PerfConverter

Record a program with **Intel Processor Trace** (every branch it takes, with timestamps), including
**.NET JIT-compiled code**, and turn it into **Parquet** tables that can be explored with SQL
(DuckDB, Polars, Spark, …). The output ships with ready-made DuckDB views and a README, so an
agent can query a trace without knowing this code base.

```bash
# trace a .NET program, convert, rebuild call stacks: one command
dotnet CLI.dll record -o mytrace -- dotnet bin/Release/net10.0/MyApp.dll --some-arg

cd mytrace/parquet
duckdb -init views.sql -c "SELECT method, calls, self_ns/1e6 AS self_ms FROM function_profile WHERE is_jit ORDER BY self_ns DESC LIMIT 20"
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
# -> CLI/bin/Release/net10.0/linux-x64/publish/{CLI.dll, PerfConverter.so}
```

Publishing the CLI also publishes the NativeAOT dlfilter `PerfConverter.so` next to it.

## Usage

### `record`: trace and convert in one go

```
dotnet CLI.dll record [options] -- <command> [args...]
  -o, --output <dir>      output directory (default ./trace-<timestamp>)
  --kernel                also trace kernel code (root)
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
dotnet CLI.dll convert perf.data -o parquet_output      # or the legacy form: dotnet CLI.dll perf.data -o ...
```

Default `perf script` arguments: `-f --itrace=be --no-inline` (branches and decode errors). Override with
`--perf-args`; `--instructions` adds `i0ns`.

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
