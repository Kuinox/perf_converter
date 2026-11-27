# AGENTS.md

Guidance for coding agents working on this repository. User-facing docs: [README.md](README.md).

## What this is

PerfConverter records programs with Intel PT (including .NET JIT code) and converts the trace to Parquet
so it can be analysed with SQL. Pipeline: `perf record -e intel_pt//u` → `perf inject --jit` →
`perf script --dlfilter PerfConverter.so` (C# NativeAOT dlfilter writing Parquet) → stack reconstruction
(`StackFixer`) → query kit (`views.sql` + `README.md` next to the data).

If you were given a trace to *analyse* (a directory with `views.sql`), read the `README.md` in that
directory instead; you do not need this code base.

## Projects

| project | role |
|---|---|
| `CLI` | entry point: `record -- <cmd>`, `convert <perf.data>` (legacy: `CLI <perf.data>`). `RecordCommand.cs`, `ConvertOptions.cs`, `QueryKit.cs` (generated views/README). |
| `PerfConverter` | the dlfilter, NativeAOT shared library loaded by `perf script`. `Program.cs` exports `start`/`filter_event_early`/`stop`; `TraceProcessingPipeline` resolves locations on worker threads and commits in order; `Persistence/Plank/*` writes Parquet. |
| `native/exports.c` | C shim exporting `perf_dlfilter_fns` (NativeAOT cannot export data symbols). |
| `Temp.Schema` | Parquet schemas (`Schema/*RowSchema.cs`, Plank source-generated) and perf structs. |
| `StackFixer` | `StackFrameReconstruction.Run`: rebuilds call stacks from branches → `stack_frames.parquet` (with `parentFrameId`). Also a standalone exe. |
| `PerfCapture` | builds and runs `perf record`/`perf inject` command lines (`PerfCapturePlanBuilder`, `DotNetPerfMapOptions`). |
| `PerfToPerfetto` | stack frames → Perfetto trace. |
| `PerfConverter.Report` | builds the web report from the parquet output: virtual time, frame levels/blocks, branch records, disassembled code blocks (Iced). Format: docs/report-format.md. |
| `viewer/` | the web viewer, plain ES modules (no build step): `data.js` (range-fetched blocks), `gl.js` (WebGL2 instanced rects), `timeline.js` (culling, drawing, input), `main.js` (panels), `agent.js` (live channel). Copied into every report. |
| `CLI/Viewer` | `view` (Kestrel: static report + `api/*` + SSE) and the MCP server (`mcp` stdio, `/mcp` HTTP). |
| `plugin/`, `.claude-plugin/` | Claude Code plugin marketplace: MCP server + `intel-pt-trace` skill. |
| `CodeSnapshotHook` | net8.0 startup hook loaded into traced .NET apps; snapshots JIT/stub code at exit. |
| `Plank` (submodule) | Parquet reader/writer. |
| `*.Tests`, `PerfConverter.E2E.Tests` | unit tests; E2E records real programs with Intel PT (C targets + `Targets/dotnet`). |

## Building and testing

Linux x64 only (perf dlfilter, NativeAOT, `gcc` for `native/exports.c`), .NET 10.

```bash
git submodule update --init --recursive Plank
dotnet build PerfConverter.sln -c Release
dotnet publish CLI/CLI.csproj -c Release -r linux-x64 --self-contained false /p:UseAppHost=false   # also publishes PerfConverter.so
dotnet test Temp.Schema.Tests/Temp.Schema.Tests.csproj
dotnet test PerfCapture.Tests/PerfCapture.Tests.csproj
# E2E: also publish StackFixer and PerfToPerfetto the same way, then
dotnet test PerfConverter.E2E.Tests/PerfConverter.E2E.Tests.csproj --filter TestCategory=E2E
```

`Perfetto.Protos` needs one file from the Perfetto submodule; see README "Perfetto" (avoid cloning the whole thing).

E2E and PerfCapture integration tests need an Intel PT machine; they `Assert.Ignore` otherwise. As non-root,
Intel PT AUX buffers hit the locked-memory limit ("Permission error mapping pages"): run with a raised
`ulimit -l` or as root.

## Viewer development

No build step: edit `viewer/`, copy it into a report (`cp -r viewer/* <report>/`) and reload. The viewer exposes
`window.trace = { data, timeline, agent }` for automation; render cost is in `timeline.stats` and the toolbar.
Headless checks: Chromium with `--use-angle=swiftshader --enable-unsafe-swiftshader` renders WebGL2.
Keep per-frame work proportional to what is on screen (no per-frame allocation proportional to the trace).

## Things that are easy to get wrong

- **Plank API**: writers commit a row on the next `GetRow()`/`Complete()` (there is no `Next()`); read with the
  generated `XxxRowSchema.CreateRowReader(stream[, projection])`, which binds columns by name. Binary/string
  properties read as `RowReaderBinaryValue` (`IsNull`, `Value` span, valid until the reader advances).
  Text columns are `LogicalType = LogicalTypeKind.String` so query engines see strings, not BLOBs.
- **Changing a schema** changes the files every reader expects: update `StackFixer`, `PerfToPerfetto`, the E2E
  readers and `CLI/QueryKit.cs` (views + generated README) together.
- **.NET + Intel PT** needs `JITDUMP_USE_ARCH_TIMESTAMP=1` (perf rejects `-k` with intel_pt) and
  `DOTNET_PerfMapStubGranularity=2` (otherwise the jitdump is truncated). See `PerfCapture/DotNetPerfMapOptions.cs`.
- The runtime's jitdump is not enough for Intel PT: some stubs are logged shorter than their code (VSD resolve
  stubs, R2R delay-load helpers) and the write barrier is rewritten after logging. `CodeSnapshotHook` (startup
  hook) dumps anonymous executable memory at exit and `CLI/JitDumpAugmenter.cs` fills/refreshes the jitdump
  before `perf inject`. Measure changes here with `decode_errors.parquet` and exact call counts (E2E target).
- Count calls with entry frames (`symbolOffset == 0` and start reason Call): catch funclets and code resumed after a
  catch are frames that start mid-function.
- `perf inject --jit` creates one `jitted-<pid>-<n>.so` per method (thousands). Never start a per-DSO external
  process for them (`IsPerfJitImage` in `ParquetSourceLocationPersistence`); it exhausted memory before.
- `perf record` has no `--force`; `OverwriteOutput` deletes the old output in the runner instead.
- The default `--itrace=be` emits branches only; instruction rows (`i0ns`) are ~10x larger and unused by the
  stack reconstruction, so they are opt-in (`--instructions`).

## Environment variables (dlfilter)

- `OUTPUT_DIRECTORY`: Parquet output directory (set by the CLI).
- `PERFCONVERTER_TRACE_PIPELINE_CAPACITY`, `PERFCONVERTER_SYMBOL_RESOLUTION_WORKERS`: pipeline sizing.
- `PERFCONVERTER_LLVM_SYMBOLIZER` / `LLVM_SYMBOLIZER`, `PERFCONVERTER_NM`: tool overrides;
  `PERFCONVERTER_SYMBOLIZER_PROCESSES_PER_DSO`: symbolizer pool size per DSO.
