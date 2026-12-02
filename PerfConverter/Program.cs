using PerfConverter.PerfStructs;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Temp.Schema.Entry;

namespace PerfConverter;

[StructLayout(LayoutKind.Sequential)]
public unsafe class PerfDlFilter
{
    // This symbol is exported by the current NativeAOT shared library.
    [DllImport("__Internal", EntryPoint = "get_perf_dlfilter_fns")]
    static extern unsafe PerfDlfilterFns* get_perf_dlfilter_fns();

    // native/exports.c: keeps this library mapped after perf dlclose()s it (NativeAOT cannot be unloaded).
    [DllImport("__Internal", EntryPoint = "pin_perfconverter_library")]
    static extern int pin_perfconverter_library();

    static TraceProcessingPipeline _traceProcessingPipeline = null!;
    static MetricsPipeReporter? _metricsPipeReporter;

    class State
    {
    }

    [UnmanagedCallersOnly(EntryPoint = "start")]
    public static int Start(void** data, void* ctx)
    {
        try
        {
            Console.WriteLine("DOTNET_READY");
            if (pin_perfconverter_library() != 0)
                Console.Error.WriteLine("warning: could not pin PerfConverter.so; perf may crash when unloading it.");

            var fns = get_perf_dlfilter_fns();
            int argCount;
            var argsPtr = fns->args(data, &argCount);
            var args = new string[argCount];
            for (var i = 0; i < argCount; i++)
            {
                args[i] = Marshal.PtrToStringUTF8((nint)argsPtr[i])!;
            }
            var state = new State();

            *data = (void*)GCHandle.ToIntPtr(GCHandle.Alloc(state));

            _metricsPipeReporter = MetricsPipeReporter.TryStart();
            _traceProcessingPipeline = TraceProcessingPipeline.Create();

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return -1;
        }
    }

    static ulong _count = 0;

    [UnmanagedCallersOnly(EntryPoint = "filter_event_early")]
    public static int FilterEventEarly(void* rawState, PerfDlFilterSample* sample, void* ctx)
    {
        try
        {
            if ((_count++) % 1000 == 0)
                EntryContentPool.Shared.Tick();

            var handle = GCHandle.FromIntPtr((IntPtr)rawState);
            _ = (State)handle.Target!;
            PerfConverterMetrics.IncrementProcessedEvents(sample->time);

            var fns = get_perf_dlfilter_fns();
            var start = Stopwatch.GetTimestamp();
            var ip = ResolvedLocation.From(fns->resolve_ip(ctx))!;
            PerfConverterMetrics.PipelineStageElapsed("perf.resolve_ip", Stopwatch.GetTimestamp() - start);

            ResolvedLocation? address = null;
            if (sample->addr_correlates_sym != 0)
            {
                start = Stopwatch.GetTimestamp();
                address = ResolvedLocation.From(fns->resolve_addr(ctx));
                PerfConverterMetrics.PipelineStageElapsed("perf.resolve_addr", Stopwatch.GetTimestamp() - start);
            }

            _traceProcessingPipeline.Enqueue(OwnedPerfSample.From(sample), ip, address);

        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Exception in FilterEventEarly: {ex}");
            return -1;
        }
        return 1;
    }

    [UnmanagedCallersOnly(EntryPoint = "stop")]
    public static int Stop(void* rawState, void* ctx)
    {
        try
        {
            var handle = GCHandle.FromIntPtr((IntPtr)rawState);
            _ = (State)handle.Target!;
            handle.Free();

            _metricsPipeReporter?.Dispose();
            _metricsPipeReporter = null;
            _traceProcessingPipeline.Dispose();
            EntryContentPool.Shared.Dispose();
            Console.Error.WriteLine("Done.");
            Console.Error.WriteLine("EXIT_MESSAGE");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Exception in Stop: {ex}");
            return -1;
        }
    }
}
