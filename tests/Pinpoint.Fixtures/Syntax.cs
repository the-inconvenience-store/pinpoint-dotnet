using System.Globalization;
using System.Runtime.CompilerServices;

namespace Pinpoint.Fixtures;

/// <summary>Method shapes that are easy to weave into something the runtime rejects.</summary>
static class Syntax
{
    public static string Run()
    {
        var log = new List<string>();
        Span<int> numbers = stackalloc int[] { 3, 1, 2 };
        log.Add(Text(SumOf(numbers)));
        log.Add(Text(Tail(numbers).Length));
        ReadIn(5, out var written, ref numbers[0]);
        log.Add(Text(written + numbers[0]));
        LargestOf(numbers) = 9;
        log.Add(Text(numbers[0]));
        log.Add(Text(Address(numbers)));
        log.Add(Text(LengthOf(new Window(numbers))));
        log.Add(Echo("text"));
        log.Add(Text(Echo(7)));
        log.Add(Text(new Box<string>("held").Swap("new").Length));
        log.Add(Text(new Box<int>(4).Swap(5)));
        log.Add(Guarded("a"));
        log.Add(Guarded("b"));
        log.Add(Guarded("c"));
        log.Add(Text(Factorial(5)));
        log.Add(Branches(3) + Branches(20) + Branches(-1));
        log.Add(((INamed)new Explicit()).Name("x"));
        log.Add(string.Join(',', Countdown(3)));
        log.Add(Text(Large(1)));
        log.Add(Closures(2));
        return string.Join('\n', log);
    }

    static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    static int SumOf(ReadOnlySpan<int> values)
    {
        var sum = 0;
        foreach (var value in values) sum += value;
        return sum;
    }

    static Span<int> Tail(Span<int> values) => values[1..];

    static void ReadIn(in int given, out int written, ref int changed)
    {
        written = given * 2;
        changed++;
    }

    static ref int LargestOf(Span<int> values)
    {
        ref var largest = ref values[0];
        foreach (ref var value in values) if (value > largest) largest = ref value;
        return ref largest;
    }

    static unsafe int Address(Span<int> values)
    {
        fixed (int* first = values) return First(first);
    }

    static unsafe int First(int* pointer) => *pointer;

    static int LengthOf<T>(T value) where T : ILength, allows ref struct => value.Length;

    static T Echo<T>(T value) => value;

    static string Guarded(string kind)
    {
        try
        {
            try
            {
                return Fail(kind);
            }
            catch (InvalidOperationException error) when (error.Message.EndsWith('a'))
            {
                return "filtered";
            }
            finally
            {
                _ = Echo(kind);
            }
        }
        catch (InvalidOperationException)
        {
            return "caught";
        }
    }

    static string Fail(string kind) => string.Equals(kind, "c", StringComparison.Ordinal) ? "fine" : throw new InvalidOperationException($"failed {kind}");

    static int Factorial(int n) => n <= 1 ? 1 : n * Factorial(n - 1);

    static string Branches(int n)
    {
        switch (n)
        {
            case < 0: return "negative";
            case 3: return "three";
            default:
                for (var i = 0; ; i++) if (i * i > n) return Text(i);
        }
    }

    static IEnumerable<int> Countdown(int from)
    {
        for (var i = from; i > 0; i--) yield return i;
    }

    /// <summary>Long enough that branches over it do not fit the short form.</summary>
    static int Large(int n)
    {
        for (var i = 0; i < 2; i++)
        {
            n = Math.Max(n, Math.Min(n + 1, 1000)) + Math.Abs(n) + Math.Max(n, Math.Min(n + 2, 1000)) + Math.Abs(n);
            n = Math.Max(n, Math.Min(n + 1, 1000)) + Math.Abs(n) + Math.Max(n, Math.Min(n + 2, 1000)) + Math.Abs(n);
            n = Math.Max(n, Math.Min(n + 1, 1000)) + Math.Abs(n) + Math.Max(n, Math.Min(n + 2, 1000)) + Math.Abs(n);
            if (n > 100_000) return n;
        }
        return n;
    }

    static string Closures(int by)
    {
        Func<int, int> scale = n => n * by;
        return Text(Enumerable.Range(1, 3).Select(n => scale(n) + Local(n)).Sum());

        int Local(int n) => n + by;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Throw() => Deeper();

    static void Deeper() => throw new InvalidOperationException("deep");
}
