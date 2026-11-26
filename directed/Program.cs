// Runs every generated pair once: P (sync) and then N (runtime-async) are compiled back to back on the
// current thread. N stores a Stopwatch in a local, awaits, and reads the local again.
// Expected: "RESULT hits 0". Actual on .NET 11.0.0: some pairs throw NullReferenceException after the
// await, because the JIT left the local out of the continuation. See ../README.md.
using System.Collections.Concurrent;
public static class Io
{
    static readonly BlockingCollection<TaskCompletionSource<long>> Pending = new();
    static Io()
    {
        new Thread(() => { foreach (var tcs in Pending.GetConsumingEnumerable()) tcs.SetResult(1); }) { IsBackground = true }.Start();
    }
    public static Task<long> RoundTrip()
    {
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending.Add(tcs);
        return tcs.Task;
    }
}
public static class Driver
{
    static readonly List<string> Hits = new();
    public static void Hit(int i, int j, int k, int f) { lock (Hits) Hits.Add($"pair{i}(P cases {j}, N cases {k}, fill {f})"); }
    public static async Task<int> Main()
    {
        S.I = 1; S.Str = "s"; S.L = 1; S.D = 1; S.O = S.Str; F.A(1); F.B(1, 2, 3); F.C("x"); await Io.RoundTrip();
        await G.RunAll();
        Console.WriteLine($"RESULT hits {Hits.Count}: {string.Join(",", Hits)}");
        return Hits.Count == 0 ? 0 : 1;
    }
}
