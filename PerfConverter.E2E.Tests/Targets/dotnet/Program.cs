using System.Runtime.CompilerServices;

// Known managed call tree for the .NET E2E test:
//   Main -> Outer x200 -> Middle x400 -> Leaf x800
static class E2ETarget
{
    public const int OuterCalls = 200;

    static int Main()
    {
        long total = 0;
        for (var i = 0; i < OuterCalls; i++)
            total += Outer(i);
        Console.WriteLine(total);
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Outer(int seed) => Middle(seed) + Middle(seed + 1);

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
}
