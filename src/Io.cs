using System.Collections.Concurrent;

namespace Synth;

// Stands in for network I/O: awaits complete a little later on another thread, so the awaiting
// method really suspends and is resumed through its continuation.
public static class Io
{
    static readonly BlockingCollection<TaskCompletionSource<long>> Pending = new();
    static long _ticket;

    static Io()
    {
        for (int i = 0; i < 2; i++)
        {
            new Thread(() =>
            {
                foreach (var tcs in Pending.GetConsumingEnumerable())
                {
                    tcs.SetResult(Interlocked.Increment(ref _ticket));
                }
            }) { IsBackground = true, Name = "io-pump" }.Start();
        }
    }

    public static Task<long> RoundTrip()
    {
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending.Add(tcs);
        return tcs.Task;
    }
}

public struct Value
{
    public object Obj;
    public long Bits;
    public static implicit operator string(Value v) => v.Obj as string;
}

public sealed class Visit { public string Id; public string Country; }

public sealed class Cache
{
    readonly ConcurrentDictionary<string, object> _items = new();

    public async Task<T> Get<T>(string key) where T : class
    {
        await Io.RoundTrip();
        return _items.TryGetValue(key, out var v) ? v as T : null;
    }

    public async Task<bool> SetCore(string key, object value)
    {
        await Io.RoundTrip();
        _items[key] = value;
        return true;
    }

    public Task Set(string key, object value) => SetCore(key, value);
}

public sealed class Db
{
    public async Task<TimeSpan> PingAsync()
    {
        long t = await Io.RoundTrip();
        return TimeSpan.FromTicks(t);
    }

    public async Task<Value> StringGetAsync(string key)
    {
        long t = await Io.RoundTrip();
        return new Value { Obj = key, Bits = t };
    }
}
