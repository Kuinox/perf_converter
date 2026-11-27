using System.Runtime.CompilerServices;

// Known managed call counts checked by DotNetRecordE2ETests (entry frames):
//   Chain:      Main -> Outer x200 -> Middle x400 -> Leaf x800
//   Interfaces: Circle.Area x250, Square.Area x250 (polymorphic call site -> resolve stub dispatch)
//   Exceptions: Parser.TryParseOrThrow x30 (10 throw, caught in Parser.ParseAll x1)
//   Async:      Worker.Step x40 (4 workers x 10 awaits on the thread pool)
//   Locks:      Bank.Deposit x400 (4 threads x 100)
interface IShape { double Area(); }
sealed class Circle(double r) : IShape { [MethodImpl(MethodImplOptions.NoInlining)] public double Area() => Math.PI * r * r; }
sealed class Square(double s) : IShape { [MethodImpl(MethodImplOptions.NoInlining)] public double Area() => s * s; }

static class E2ETarget
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Outer(int seed) => Middle(seed) + Middle(seed + 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Middle(int seed) => Leaf(seed) ^ Leaf(seed * 3);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Leaf(int seed)
    {
        long acc = seed;
        for (var i = 0; i < 2000; i++)
            acc = acc * 6364136223846793005L + 1442695040888963407L;
        return acc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double TotalArea(IShape[] shapes)
    {
        double total = 0;
        foreach (var shape in shapes)
            total += shape.Area();
        return total;
    }
}

static class Parser
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int TryParseOrThrow(string text)
        => int.TryParse(text, out var value) ? value : throw new FormatException(text);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ParseAll(string[] inputs)
    {
        var failed = 0;
        foreach (var input in inputs)
        {
            try { TryParseOrThrow(input); }
            catch (FormatException) { failed++; }
        }
        return failed;
    }
}

static class Worker
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<long> RunAsync(int id)
    {
        long acc = 0;
        for (var i = 0; i < 10; i++)
            acc ^= await Step(id, i);
        return acc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<long> Step(int id, int i)
    {
        await Task.Yield();
        long x = id * 1000 + i;
        for (var k = 0; k < 500; k++) x = x * 31 + k;
        return x;
    }
}

sealed class Bank
{
    readonly object _gate = new();
    long _balance;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Deposit(long amount) { lock (_gate) _balance += amount; }
    public long Balance => _balance;
}

static class Program
{
    static async Task<int> Main()
    {
        long chain = 0;
        for (var i = 0; i < 200; i++)
            chain += E2ETarget.Outer(i);

        var shapes = new IShape[50];
        for (var i = 0; i < shapes.Length; i++)
            shapes[i] = i % 2 == 0 ? new Circle(i) : new Square(i);
        double area = 0;
        for (var i = 0; i < 10; i++)
            area += E2ETarget.TotalArea(shapes);

        var inputs = new string[30];
        for (var i = 0; i < inputs.Length; i++)
            inputs[i] = i % 3 == 0 ? "x" + i : i.ToString();
        var failed = Parser.ParseAll(inputs);

        var workers = new Task<long>[4];
        for (var i = 0; i < workers.Length; i++)
            workers[i] = Worker.RunAsync(i);
        var results = await Task.WhenAll(workers);

        var bank = new Bank();
        var threads = new Thread[4];
        for (var t = 0; t < threads.Length; t++)
        {
            threads[t] = new Thread(() => { for (var i = 0; i < 100; i++) bank.Deposit(i); });
            threads[t].Start();
        }
        foreach (var thread in threads)
            thread.Join();

        Console.WriteLine($"{chain} {area:F0} {failed} {results[0]} {bank.Balance}");
        return 0;
    }
}
