using System.Globalization;

namespace Pinpoint.Fixtures;

/// <summary>Constructors, accessors and iterators, and values named like secrets.</summary>
static class Members
{
    public static string Run()
    {
        var log = new List<string>();
        var account = new Account("Ada", 3);
        log.Add(account.Label);
        account.Limit = 12;
        log.Add(Text(account.Limit));
        log.Add(Text(new Account("Bob").Limit));
        log.Add(Text(new Point(1, 2).X));
        log.Add(Fails());
        log.Add(string.Join(',', account.Entries(3)));
        var twice = account.Entries(2);
        log.Add($"{string.Join(',', twice)} {string.Join(',', twice)}");
        log.Add(Text(account.Entries(100).First()));
        log.Add(Thrown(account.Broken()));
        log.Add(string.Join(',', Pairs("a", "b")));
        log.Add(Text(SignIn("Ada", "hunter2")));
        log.Add(GetToken(7));
        return string.Join('\n', log);
    }

    public static async Task<string> RunLater()
    {
        var log = new List<string>();
        await foreach (var page in Pages(3).ConfigureAwait(false)) log.Add(page);
        await foreach (var page in Pages(50).ConfigureAwait(false))
        {
            log.Add(page);
            if (log.Count > 3) break;
        }
        try
        {
            await foreach (var page in Pages(-1).ConfigureAwait(false)) log.Add(page);
        }
        catch (InvalidOperationException error)
        {
            log.Add(error.Message);
        }
        log.Add(await GetTokenAsync(8).ConfigureAwait(false));
        return string.Join('\n', log);
    }

    static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    static string Fails()
    {
        try
        {
            return new Account("", 1).Label;
        }
        catch (ArgumentException error)
        {
            return error.Message;
        }
    }

    static string Thrown(IEnumerable<int> items)
    {
        try
        {
            return Text(items.Sum());
        }
        catch (InvalidOperationException error)
        {
            return error.Message;
        }
    }

    static IEnumerable<T> Pairs<T>(T first, T second)
    {
        yield return first;
        yield return second;
    }

    static async IAsyncEnumerable<string> Pages(int count)
    {
        if (count < 0) throw new InvalidOperationException("no pages");
        for (var i = 0; i < count; i++) yield return await Page(i).ConfigureAwait(false);
    }

    static async Task<string> Page(int number)
    {
        await Task.Yield();
        return $"page {Text(number)}";
    }

    static int SignIn(string user, string password) => user.Length + password.Length;

    static string GetToken(int seed) => $"s3cret-{Text(seed)}";

    static async Task<string> GetTokenAsync(int seed)
    {
        await Task.Yield();
        return GetToken(seed);
    }
}
