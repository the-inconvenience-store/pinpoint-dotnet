using System.Globalization;

namespace Pinpoint.Fixtures;

/// <summary>Async methods, and work that moves between threads.</summary>
static class Flow
{
    public static async Task<string> Run()
    {
        var log = new List<string>
        {
            Text(await Nested(3).ConfigureAwait(false)),
            await new Box<string>("old").SwapLater("new").ConfigureAwait(false),
            (await new Box<int>(1).With("other").ConfigureAwait(false)).ToString(),
            await Recovers().ConfigureAwait(false),
            await Lambda().ConfigureAwait(false),
            Text(await CountAsync().ConfigureAwait(false)),
            Text(await Fans().ConfigureAwait(false)),
            Text(await OnThreads().ConfigureAwait(false)),
            await Canceled().ConfigureAwait(false),
        };
        return string.Join('\n', log);
    }

    static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    static async Task<int> Nested(int depth)
    {
        await Task.Yield();
        return depth == 0 ? 0 : 1 + await Nested(depth - 1).ConfigureAwait(false);
    }

    static async Task<string> Recovers()
    {
        try
        {
            await FailsLater().ConfigureAwait(false);
            return "not reached";
        }
        catch (InvalidOperationException error)
        {
            return error.Message;
        }
    }

    static async Task FailsLater()
    {
        await Task.Delay(1).ConfigureAwait(false);
        throw new InvalidOperationException("later");
    }

    static async Task<string> Lambda()
    {
        Func<string, Task<string>> greet = async name =>
        {
            await Task.Yield();
            return $"hello {name}";
        };
        await Task.Yield();
        return await greet("you").ConfigureAwait(false);
    }

    static async Task<int> CountAsync()
    {
        var sum = 0;
        await foreach (var n in Numbers().ConfigureAwait(false)) sum += n;
        return sum;
    }

    static async IAsyncEnumerable<int> Numbers()
    {
        for (var i = 0; i < 3; i++)
        {
            await Task.Yield();
            yield return i;
        }
    }

    static async Task<int> Fans() => (await Task.WhenAll(Enumerable.Range(0, 8).Select(Branch)).ConfigureAwait(false)).Sum();

    static async Task<int> Branch(int n)
    {
        await Task.Delay(n % 3).ConfigureAwait(false);
        return Leaf(n);
    }

    static int Leaf(int n) => n;

    static async Task<int> OnThreads() => await Task.Run(() => OnPool(1)).ConfigureAwait(false) + Hops();

    static int OnPool(int n) => n;

    /// <summary>Not async itself: what it runs elsewhere still belongs under it.</summary>
    static int Hops()
    {
        var sum = 0;
        Parallel.For(0, 4, n => Interlocked.Add(ref sum, OnWorker(n)));
        return sum;
    }

    static int OnWorker(int n) => n;

    static async Task<string> Canceled()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.Delay(1000, source.Token).ConfigureAwait(false);
            return "not reached";
        }
        catch (OperationCanceledException)
        {
            return "canceled";
        }
    }

    /// <summary>Returns how often describing the entity ran its getter.</summary>
    public static int Preview()
    {
        Inspect(new LazyEntity("Ada"), new Dictionary<string, decimal>(StringComparer.Ordinal) { ["mug"] = 2.50m });
        return LazyEntity.Loads;
    }

    static int Inspect(LazyEntity entity, Dictionary<string, decimal> prices) => entity.Name.Length + prices.Count;

    /// <summary>A loop that never ends, suspended between rounds.</summary>
    public static async Task Loop(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            Round();
            await Task.Delay(1500, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    static void Round() { }
}
