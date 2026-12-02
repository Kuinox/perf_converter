namespace CLI;

/// <summary>
/// Writes <c>views.sql</c> (DuckDB views with decoded, joined, snake_case columns) and <c>README.md</c>
/// (what each table means and how to query it) next to the Parquet files, so an agent dropped into the
/// output directory can start querying without reading this code base.
/// </summary>
static class QueryKit
{
    public const string ViewsFileName = "views.sql";
    public const string ReadmeFileName = "README.md";

    public static void Write(string outputDirectory, string sourcePerfData)
    {
        var hasBranches = Directory.EnumerateFiles(outputDirectory, "branches.parquet", SearchOption.AllDirectories).Any();
        var hasInstructions = Directory.EnumerateFiles(outputDirectory, "instructions.parquet", SearchOption.AllDirectories).Any();
        var hasFrames = File.Exists(Path.Combine(outputDirectory, "stack_frames.parquet"));
        var hasLocations = File.Exists(Path.Combine(outputDirectory, "source_locations.parquet"));
        var hasAuxLoss = File.Exists(Path.Combine(outputDirectory, "aux_loss.parquet"));
        var hasDecodeErrors = File.Exists(Path.Combine(outputDirectory, DecodeErrorWriter.FileName));
        var hasSwitches = File.Exists(Path.Combine(outputDirectory, SwitchEventWriter.FileName));

        File.WriteAllText(
            Path.Combine(outputDirectory, ViewsFileName),
            BuildViews(hasBranches, hasInstructions, hasFrames, hasLocations, hasAuxLoss, hasDecodeErrors, hasSwitches));
        File.WriteAllText(
            Path.Combine(outputDirectory, ReadmeFileName),
            Readme.Replace("{SOURCE}", sourcePerfData, StringComparison.Ordinal));
    }

    static string BuildViews(bool hasBranches, bool hasInstructions, bool hasFrames, bool hasLocations, bool hasAuxLoss, bool hasDecodeErrors, bool hasSwitches)
    {
        var sql = new System.Text.StringBuilder();
        sql.AppendLine("""
            -- PerfConverter query kit (DuckDB). Paths are relative: run from this directory.
            --   duckdb -init views.sql            (interactive)
            --   duckdb -c ".read views.sql" -c "SELECT ..."
            --   python: con = duckdb.connect(); con.execute(open('views.sql').read())
            -- Times are perf timestamps in nanoseconds (same clock for every table).
            """);

        if (hasLocations)
        {
            sql.AppendLine("""

                -- One row per distinct code address seen in the trace (branch sources/targets, frame entry points).
                CREATE OR REPLACE VIEW locations AS
                SELECT
                    id                                   AS location_id,
                    nullif(symbol, '')                   AS symbol,
                    -- Always non-empty display name:
                    --   .NET JIT symbols lose their tier suffix ('int64 [App] Program::Leaf(int32)[OptimizedTier1]' -> '... Program::Leaf(int32)'),
                    --   '[kernel]' = control went to untraced kernel code (syscalls/interrupts when recording user space only),
                    --   'libfoo.so+0x1234' = code without a symbol.
                    CASE
                        WHEN coalesce(symbol, '') <> '' AND dso LIKE '%/jitted-%.so' THEN regexp_replace(symbol, '\[[A-Za-z0-9]+\]$', '')
                        WHEN coalesce(symbol, '') <> '' THEN symbol
                        WHEN coalesce(dso, '') = '' AND relativeAddress = 0 THEN '[kernel]'
                        WHEN coalesce(dso, '') = '' THEN printf('[unknown]+0x%x', relativeAddress)
                        ELSE printf('%s+0x%x', regexp_extract(dso, '[^/]+$'), relativeAddress)
                    END                                  AS method,
                    CASE WHEN dso LIKE '%/jitted-%.so' THEN nullif(regexp_extract(symbol, '\[([A-Za-z0-9]+)\]$', 1), '') END AS jit_tier,
                    dso,
                    dso LIKE '%/jitted-%.so'             AS is_jit,
                    relativeAddress                      AS relative_address,
                    symbolOffset                         AS symbol_offset,
                    sourceFileName                       AS source_file,
                    nullif(sourceLineNumber, 0)          AS source_line,
                    isKernelIp = 1                       AS is_kernel
                FROM 'source_locations.parquet';
                """);
        }

        if (hasBranches)
        {
            sql.AppendLine("""

                -- One row per taken branch (Intel PT 'b' events), per thread, in execution order (seq).
                CREATE OR REPLACE VIEW branches AS
                SELECT
                    pid, tid,
                    id                                   AS seq,
                    time, cpu, flags,
                    (flags & 2)   <> 0                   AS is_call,
                    (flags & 4)   <> 0                   AS is_return,
                    (flags & 8)   <> 0                   AS is_conditional,
                    (flags & 16)  <> 0                   AS is_syscall_return,
                    (flags & 32)  <> 0                   AS is_async,
                    (flags & 64)  <> 0                   AS is_interrupt,
                    (flags & 256) <> 0                   AS is_trace_begin,
                    (flags & 512) <> 0                   AS is_trace_end,
                    ip                                   AS from_ip,
                    ipLocationId                         AS from_location_id,
                    ipSym                                AS from_symbol,
                    ipDso                                AS from_dso,
                    addr                                 AS to_ip,
                    nullif(addressLocationId, 0)         AS to_location_id,
                    addressSym                           AS to_symbol,
                    addressDso                           AS to_dso,
                    cpumode = 1                          AS in_kernel,
                    ipComm                               AS comm,
                    insnCnt                              AS insn_count,
                    cycCnt                               AS cycle_count
                FROM read_parquet('pid=*/tid=*/branches.parquet', hive_partitioning = false);
                """);
        }

        if (hasInstructions)
        {
            sql.AppendLine("""

                -- One row per traced instruction (only with --instructions / --itrace=...i0ns). Huge.
                CREATE OR REPLACE VIEW instructions AS
                SELECT pid, tid, id AS seq, time, cpu, ip, ipLocationId AS location_id, ipSym AS symbol, ipDso AS dso,
                       insnCnt AS insn_count, cycCnt AS cycle_count
                FROM read_parquet('pid=*/tid=*/instructions.parquet', hive_partitioning = false);
                """);
        }

        if (hasFrames)
        {
            var locationColumns = hasLocations
                ? """
                    l.symbol,
                    -- kind 2: synthetic frame for the time the thread spent in the untraced kernel after an interrupt.
                    CASE WHEN f.kind = 2 THEN '[interrupt]' ELSE l.method END AS method,
                    l.jit_tier, l.dso, l.is_jit, l.source_file, l.source_line,
                    l.symbol_offset                      AS entry_offset,
                    -- false: the frame starts mid-function (exception catch funclet, code resumed after a catch,
                    -- or a caller rebuilt after a trace gap) or continues a call split by a trace pause.
                    -- Count calls with is_entry.
                    -- .NET OSR bodies ([...OSR] tier) are entered by the runtime mid-invocation, never by a call.
                    coalesce(l.symbol_offset, 0) = 0 AND f.startReason = 0 AND coalesce(l.jit_tier, '') NOT LIKE '%OSR' AS is_entry,
                  """
                : string.Empty;
            var locationJoin = hasLocations
                ? "LEFT JOIN locations l ON l.location_id = f.locationId"
                : string.Empty;

            sql.AppendLine($"""

                -- Reconstructed call stack: one row per function invocation (call..return), per thread.
                -- parent_frame_id = the caller's frame (0 = root). duration_ns is inclusive (includes callees).
                CREATE OR REPLACE VIEW frames AS
                SELECT
                    f.frameId                            AS frame_id,
                    nullif(f.parentFrameId, 0)           AS parent_frame_id,
                    f.tid,
                    f.depth,
                    CASE f.kind WHEN 0 THEN 'user' WHEN 1 THEN 'kernel' ELSE 'interrupt' END AS stack,
                    f.startTime                          AS start_time,
                    f.endTime                            AS end_time,
                    f.endTime - f.startTime              AS duration_ns,
                    {locationColumns}
                    f.locationId                         AS location_id,
                    f.startTrace                         AS start_seq,
                    f.endTrace                           AS end_seq,
                    ['call','trace_resume','return','trace_end','aux_loss','end_of_input','unwound'][f.startReason + 1] AS start_reason,
                    ['call','trace_resume','return','trace_end','aux_loss','end_of_input','unwound'][f.endReason + 1]   AS end_reason
                FROM 'stack_frames.parquet' f
                {locationJoin};

                -- Inclusive and self time per frame (self = duration minus direct children).
                CREATE OR REPLACE VIEW frame_times AS
                SELECT f.*,
                       f.duration_ns - coalesce(c.children_ns, 0) AS self_ns
                FROM frames f
                LEFT JOIN (
                    SELECT parent_frame_id, sum(duration_ns) AS children_ns
                    FROM frames WHERE parent_frame_id IS NOT NULL GROUP BY ALL
                ) c ON c.parent_frame_id = f.frame_id;
                """);

            if (hasLocations)
            {
                sql.AppendLine("""

                    -- Per-function profile. inclusive_ns double counts recursion; self_ns does not.
                    CREATE OR REPLACE VIEW function_profile AS
                    SELECT method, any_value(dso) AS dso, bool_or(is_jit) AS is_jit,
                           count(*) FILTER (WHERE is_entry) AS calls,
                           count(*)                 AS frames,
                           sum(self_ns)             AS self_ns,
                           sum(duration_ns)         AS inclusive_ns,
                           max(duration_ns)         AS max_call_ns,
                           list(DISTINCT jit_tier) FILTER (WHERE jit_tier IS NOT NULL) AS jit_tiers
                    FROM frame_times
                    GROUP BY method;

                    -- Caller -> callee edges with call counts and inclusive callee time.
                    CREATE OR REPLACE VIEW call_edges AS
                    SELECT p.method AS caller, c.method AS callee,
                           count(*) AS calls, sum(c.duration_ns) AS callee_inclusive_ns
                    FROM frames c JOIN frames p ON p.frame_id = c.parent_frame_id
                    WHERE c.is_entry
                    GROUP BY ALL;
                    """);
            }
        }

        if (hasAuxLoss)
        {
            sql.AppendLine("""

                -- Moments where the Intel PT buffer overflowed and trace data was lost (stacks are cut there).
                CREATE OR REPLACE VIEW aux_loss AS
                SELECT id, time, pid, tid, cpu, flags FROM 'aux_loss.parquet';
                """);
        }

        if (hasDecodeErrors)
        {
            sql.AppendLine("""

                -- Intel PT decoder errors: from each one until the decoder resyncs (usually microseconds),
                -- branches and calls on that thread are MISSING. code 5 = no code bytes known at ip,
                -- code 6 = trace does not match the code bytes (code patched after it was logged).
                CREATE OR REPLACE VIEW decode_errors AS
                SELECT id, time, pid, tid, cpu, ip, code, message FROM 'decode_errors.parquet';
                """);
        }

        if (hasSwitches)
        {
            sql.AppendLine("""

                -- Context switches (perf record --switch-events) and the resulting off-CPU intervals per thread.
                CREATE OR REPLACE VIEW context_switches AS
                SELECT time, pid, tid, cpu, "out" = 1 AS switched_out, preempt = 1 AS preempted FROM 'switches.parquet';

                CREATE OR REPLACE VIEW off_cpu AS
                SELECT tid, cpu, time AS start_time, next_in AS end_time, next_in - time AS duration_ns,
                       CASE WHEN preempted THEN 'preempted' ELSE 'blocked' END AS reason
                FROM (SELECT *, lead(time) OVER (PARTITION BY tid ORDER BY time) AS next_in,
                             lead(switched_out) OVER (PARTITION BY tid ORDER BY time) AS next_out
                      FROM context_switches)
                WHERE switched_out AND next_out = false;
                """);
        }

        return sql.ToString();
    }

    const string Readme = """
        # Intel PT trace as Parquet

        Converted from `{SOURCE}` by PerfConverter. Query with DuckDB from **this directory**:

        ```bash
        duckdb -init views.sql                      # interactive, views loaded
        duckdb -c ".read views.sql" -c "SELECT * FROM function_profile ORDER BY self_ns DESC LIMIT 20"
        ```
        ```python
        import duckdb; con = duckdb.connect(); con.execute(open("views.sql").read())
        con.sql("SELECT * FROM function_profile ORDER BY self_ns DESC LIMIT 20").show()
        ```

        `views.sql` defines friendly views (snake_case, decoded flags, joined symbols) over the raw files.
        Prefer the views; raw files are listed at the end.

        ## Views

        | view | one row per | key columns |
        |---|---|---|
        | `frames` | function invocation (call → return) on one thread | `frame_id`, `parent_frame_id`, `tid`, `depth`, `start_time`, `end_time`, `duration_ns`, `method`, `symbol`, `dso`, `is_jit`, `jit_tier`, `source_file`, `source_line`, `stack` (user/kernel), `start_reason`, `end_reason`, `is_entry` |
        | `frame_times` | same as `frames` | + `self_ns` (time not spent in direct callees) |
        | `function_profile` | function (`method`) | `calls` (entries), `frames`, `self_ns`, `inclusive_ns` (double counts recursion), `max_call_ns`, `jit_tiers` |
        | `call_edges` | caller → callee pair | `calls`, `callee_inclusive_ns` |
        | `branches` | taken branch (call, return, jump, …) | `tid`, `seq` (order within the thread), `time`, `is_call`, `is_return`, `from_symbol`, `to_symbol`, `from_ip`, `to_ip`, `from_location_id`, `to_location_id` |
        | `instructions` | executed instruction (only if converted with `--instructions`) | `tid`, `seq`, `time`, `ip`, `symbol` |
        | `locations` | distinct code address | `location_id`, `symbol`, `method`, `jit_tier`, `dso`, `is_jit`, `source_file`, `source_line` |
        | `aux_loss` | trace-buffer overflow | `time`, `tid`, `cpu` — trace data is missing around these times |
        | `off_cpu`, `context_switches` | interval the thread was off the CPU / switch event | `tid`, `start_time`, `duration_ns`, `reason` (preempted, blocked) |
        | `decode_errors` | Intel PT decoder error | `time`, `tid`, `ip`, `code`, `message` — trace is missing after each until the decoder resyncs |

        Notes:
        - **Time** is the perf clock in nanoseconds (TSC-derived), shared by all tables. Subtract `min(start_time)` for relative times.
        - **Time resolution**: unless recorded with `--cycle-accurate`, Intel PT only emits a timestamp every few
          hundred nanoseconds, so every branch between two timing packets gets the same `time`: most short calls
          have `duration_ns = 0` and durations are quantised. Use counts and `seq` order for short calls; trust
          `duration_ns` for calls longer than a few microseconds.
        - **.NET methods** come from the runtime's jitdump: `symbol` looks like `int64 [App] Program::Leaf(int32)[OptimizedTier1]`.
          `method` strips the tier suffix so tiers of the same method aggregate; `jit_tier` keeps it
          (`QuickJitted`, `OptimizedTier1`, `Optimized`, `OSR`, …). Runtime stubs look like `stub <name>`.
          Managed code has no source lines (the jitdump has no debug info); native code with DWARF does.
        - **Stacks** are rebuilt from call/return branches. A stack is cut (`end_reason`/`start_reason` =
          `trace_end`/`trace_resume`/`aux_loss`) where tracing paused or data was lost, so a long call may appear as
          several frames. Frames still open when the trace ended get `end_reason = 'end_of_input'`.
          `end_reason = 'unwound'`: the function never returned by itself (tail jump, exception unwinding,
          longjmp, runtime stub); it is closed when a return from one of its callers is seen, so its
          `duration_ns` is an upper bound.
        - `method` is never empty: `[kernel]` frames are time spent in syscalls/interrupts when only user space
          was traced (the default); `libfoo.so+0x1234` is native code without a symbol.
        - Interrupts and faults nest in the stack under the function they interrupted. Traced with `--kernel`, their
          frames are the kernel handlers (`stack = 'kernel'`, e.g. `asm_exc_page_fault` → `handle_mm_fault`);
          user space only, they are one `[interrupt]` frame (`stack = 'interrupt'`) covering the time in the kernel.
        - .NET on-stack replacement (OSR) jumps into the optimized loop body through runtime helpers
          (`ClrRestoreNonvolatileContextWorker`, …); a few frames around those transitions can get the wrong parent.
        - Startup (loader, `hostfxr`, runtime init) is usually a large part of a .NET trace; filter on
          `is_jit` or a `method` pattern to focus on managed code.

        ## Data quality: check this first

        Intel PT records only branch outcomes; perf rebuilds the path by walking the code bytes. Where it does
        not have the exact bytes that ran, it reports a **decode error** and skips ahead to the next sync point:
        calls in that window are **missing** (counts too low, durations of enclosing frames still right).

        ```sql
        SELECT code, message, count(*) FROM decode_errors GROUP BY ALL ORDER BY 3 DESC;
        SELECT count(*) FROM aux_loss;            -- buffer overflows (bigger --aux-buffer-mb helps)
        -- Was a given function's region affected? errors on the same thread during its calls:
        SELECT f.method, count(DISTINCT f.frame_id) calls, count(e.id) errors_inside
        FROM frames f LEFT JOIN decode_errors e ON e.tid = f.tid AND e.time BETWEEN f.start_time AND f.end_time
        WHERE f.method LIKE '%MyType::MyMethod%' GROUP BY ALL;
        ```

        For .NET, `record` repairs the runtime's jitdump before decoding with a snapshot of the process's JIT/stub
        code taken at exit (stubs logged shorter than their code, e.g. interface dispatch, and stubs patched after
        being logged, e.g. the GC write barrier). Expect only a handful of decode errors for a .NET program;
        thousands mean the repair did not happen (process killed before exit, `--no-code-snapshot`, or a
        recording converted with `convert` that was not made with `record`).

        **Counting calls**: a frame is one stretch of a function on the stack. Use `is_entry` (the frame starts at
        the function's first instruction) to count calls: frames with `is_entry = false` are exception catch
        funclets, code resumed after a catch, callers rebuilt after a trace gap, or the continuation of a call
        split by a trace pause (`start_reason = 'trace_resume'`), or a .NET OSR body (`jit_tier` ending in `OSR`:
        the runtime switches a running loop to optimized code mid-call). `function_profile.calls` and
        `call_edges` already count entries only.
        Methods entered by a jump (interface dispatch stub → implementation, tail calls) appear as frames too:
        the reconstruction treats a jump to a function entry from another function as a call.

        ## Recipes

        ```sql
        -- Hottest functions by self time (managed only)
        SELECT method, calls, self_ns / 1e6 AS self_ms, inclusive_ns / 1e6 AS incl_ms
        FROM function_profile WHERE is_jit ORDER BY self_ns DESC LIMIT 20;

        -- How many times was a method called (entries, not funclets/resumes)
        SELECT count(*) FROM frames WHERE method LIKE '%Program::Leaf%' AND is_entry;

        -- Who calls a method, and how often
        SELECT caller, calls, callee_inclusive_ns / 1e6 AS ms
        FROM call_edges WHERE callee LIKE '%Program::Leaf%' ORDER BY calls DESC;

        -- Slowest individual calls of a method, with their caller
        SELECT f.frame_id, f.tid, f.duration_ns, p.method AS caller
        FROM frames f LEFT JOIN frames p ON p.frame_id = f.parent_frame_id
        WHERE f.method LIKE '%Program::Middle%' ORDER BY f.duration_ns DESC LIMIT 10;

        -- Full call path (root → frame) of one frame
        WITH RECURSIVE path AS (
            SELECT frame_id, parent_frame_id, method, depth FROM frames WHERE frame_id = 12345
            UNION ALL
            SELECT f.frame_id, f.parent_frame_id, f.method, f.depth FROM frames f JOIN path ON f.frame_id = path.parent_frame_id)
        SELECT string_agg(method, ' -> ' ORDER BY depth) FROM path;

        -- Children of one frame, in order
        SELECT frame_id, method, start_time, duration_ns FROM frames WHERE parent_frame_id = 12345 ORDER BY start_time;

        -- Timeline: what a thread was doing between two times
        SELECT depth, method, start_time, duration_ns FROM frames
        WHERE tid = 4242 AND start_time < 1000000 + (SELECT min(start_time) FROM frames)
        ORDER BY start_time, depth LIMIT 200;

        -- Tier-up: when each tier of a method first ran
        SELECT jit_tier, min(start_time) AS first_seen, count(*) AS calls
        FROM frames WHERE method LIKE '%Program::Leaf%' GROUP BY ALL ORDER BY first_seen;

        -- Threads and how much each ran
        SELECT tid, count(*) AS frames, (max(end_time) - min(start_time)) / 1e6 AS span_ms FROM frames GROUP BY tid ORDER BY frames DESC;

        -- Exact branch sequence around a moment on one thread
        SELECT seq, time, from_symbol, to_symbol, is_call, is_return FROM branches
        WHERE tid = 4242 AND seq BETWEEN 1000 AND 1100 ORDER BY seq;

        -- Was data lost? (stacks are incomplete around these times)
        SELECT count(*) FROM aux_loss;
        ```

        Performance tips: `branches` can hold hundreds of millions of rows; always filter on `tid` and a
        `seq`/`time` range, or aggregate. `frames` is much smaller and is usually the right starting point.

        ## Raw files

        - `pid=<pid>/tid=<tid>/branches.parquet` — branch samples (camelCase perf dlfilter fields: `id`, `time`, `flags`, `ip`, `addr`, `ipSym`, `addressSym`, `ipLocationId`, `addressLocationId`, …).
        - `pid=<pid>/tid=<tid>/instructions.parquet` — instruction samples (optional).
        - `source_locations.parquet` — address → `symbol`, `dso`, `sourceFileName`, `sourceLineNumber` (`id` joins `*LocationId`).
        - `stack_frames.parquet` — reconstructed frames (`frameId`, `parentFrameId`, `tid`, `depth`, `startTime`, `endTime`, `locationId`, `startReason`, `endReason`, `kind`).
        - `aux_loss.parquet` — AUX buffer losses.
        """;
}
