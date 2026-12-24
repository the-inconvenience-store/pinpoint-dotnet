namespace Pinpoint.Fixtures;

sealed class Account : Named
{
    readonly List<int> history = [];
    int limit;

    public Account(string owner, int limit) : base(owner.Length == 0 ? "nobody" : owner.Trim())
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        Limit = limit;
    }

    public Account(string owner) : this(owner, 5) { }

    public string Label => string.Concat(Owner, "/", Describe());

    public int Limit
    {
        get => limit;
        set
        {
            limit = Math.Clamp(value, 0, 10);
            history.Add(limit);
        }
    }

    public IEnumerable<int> Entries(int count)
    {
        try
        {
            for (var i = 0; i < count; i++) yield return Entry(i);
        }
        finally
        {
            history.Add(count);
        }
    }

    public IEnumerable<int> Broken()
    {
        yield return Entry(1);
        throw new InvalidOperationException("broken");
    }

    int Entry(int index) => index + limit;

    string Describe() => $"{history.Count}";
}
