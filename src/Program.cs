using System.Collections.Concurrent;
using System.Diagnostics;
using Synth;

// Calls every generated method at its own rate so that their tier transitions are spread over the run.
// Each generated method checks every local after every await. A value lost across an await shows up
// as a NullReferenceException or a SynthFailure inside that method.
//
// usage: Repro [seconds=20] [minCallsPerSecond=1] [maxCallsPerSecond=20]
public static class Program
{
    record struct Window(int Count, double FirstMs, double LastMs);

    static readonly ConcurrentDictionary<string, Window> Failures = new();
    static int _calls;

    public static async Task<int> Main(string[] args)
    {
        double seconds = args.Length > 0 ? double.Parse(args[0]) : 20;
        double minRate = args.Length > 1 ? double.Parse(args[1]) : 1;
        double maxRate = args.Length > 2 ? double.Parse(args[2]) : 20;

        var table = Table.Build(new Db(), new Cache());
        var visit = new Visit { Id = "v", Country = "se" };
        var sw = Stopwatch.StartNew();

        var due = new PriorityQueue<int, double>();
        var interval = new double[table.Length];
        for (int m = 0; m < table.Length; m++)
        {
            double rate = minRate * Math.Pow(maxRate / minRate, Random.Shared.NextDouble());
            interval[m] = 1000 / rate;
            due.Enqueue(m, Random.Shared.NextDouble() * interval[m]);
        }

        var pending = new List<Task>();
        int n = 0;
        while (sw.Elapsed.TotalSeconds < seconds && due.TryDequeue(out int m, out double at))
        {
            double wait = at - sw.Elapsed.TotalMilliseconds;
            if (wait > 1) await Task.Delay((int)wait);

            int arg = ++n;
            var (name, call) = table[m];
            var payload = new Payload { S = "p" + arg, G = Guid.NewGuid(), Items = [arg, arg, arg], Visit = visit, B = new Box { A = arg } };
            pending.Add(Task.Run(async () =>
            {
                Interlocked.Increment(ref _calls);
                try
                {
                    var r = await call("id" + (arg % 50), payload, arg);
                    if (r.N != arg) V.Fail(name, 0, "top result");
                }
                catch (Exception e)
                {
                    Record(e, name, arg, sw.Elapsed.TotalMilliseconds);
                }
            }));
            if (pending.Count > 20000) { await Task.WhenAll(pending); pending.Clear(); }
            due.Enqueue(m, at + interval[m] * (0.5 + Random.Shared.NextDouble()));
        }
        await Task.WhenAll(pending);

        foreach (var f in Failures)
            Console.WriteLine($"WINDOW {f.Key}: {f.Value.Count} failures from {f.Value.FirstMs:F0}ms to {f.Value.LastMs:F0}ms");
        Console.WriteLine($"RESULT calls {_calls}, failing methods {Failures.Count}");
        return Failures.IsEmpty ? 0 : 1;
    }

    static void Record(Exception e, string via, int call, double ms)
    {
        var frame = new StackTrace(e, true).GetFrame(0);
        var method = frame?.GetMethod();
        string where = e is SynthFailure ? e.Message : $"{e.GetType().Name} in {method?.DeclaringType?.Name}.{method?.Name}";
        bool first = false;
        Failures.AddOrUpdate(where, _ => { first = true; return new Window(1, ms, ms); }, (_, w) => new Window(w.Count + 1, w.FirstMs, ms));
        if (first)
            Console.WriteLine($"FIRST at {ms:F0}ms call#{call} via {via} [IL_{frame?.GetILOffset():x4} native+0x{frame?.GetNativeOffset():x}]: {e}");
    }
}
