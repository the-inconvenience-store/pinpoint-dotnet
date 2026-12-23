namespace Pinpoint.Fixtures;

/// <summary>Like an ORM entity: reading Orders would go to the database.</summary>
sealed class LazyEntity(string name)
{
    public static int Loads { get; private set; }

    readonly string name = name;
    IReadOnlyList<string>? orders;

    public string Name => name;

    public IReadOnlyList<string> Orders
    {
        get
        {
            Loads++;
            return orders ??= ["loaded"];
        }
    }

    public override string ToString() => string.Join(',', Orders);
}
