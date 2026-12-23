using System.Collections.Concurrent;

namespace Shop;

/// <summary>What is in stock.</summary>
sealed class Catalog
{
    readonly ConcurrentDictionary<string, int> stock = new(StringComparer.Ordinal) { ["mug"] = 12, ["shirt"] = 3, ["poster"] = 0 };

    public int Refreshes { get; private set; }

    public ValueTask<int> CountAsync(string sku) => ValueTask.FromResult(stock.GetValueOrDefault(sku));

    public void Refresh()
    {
        Refreshes++;
        foreach (var sku in stock.Keys) Touch(sku);
    }

    void Touch(string sku) => stock.AddOrUpdate(sku, 1, static (_, count) => count);
}
