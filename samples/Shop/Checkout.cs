using System.Globalization;

namespace Shop;

/// <summary>Quotes and places orders: async methods, quick loops, spans, generics and errors to look at in a trace.</summary>
sealed class Checkout(Catalog catalog, PriceClient prices)
{
    public async Task<Quote> QuoteAsync(OrderLine line, CancellationToken cancel)
    {
        await ReserveAsync(line).ConfigureAwait(false);
        var cents = await prices.GetAsync(line.Sku, cancel).ConfigureAwait(false);
        return new Quote(line.Sku, line.Quantity, Discount(cents * line.Quantity, line.Quantity) / 100m);
    }

    public async Task<Receipt> PlaceAsync(Order order, CancellationToken cancel)
    {
        var quotes = await Task.WhenAll(order.Lines.Select(line => QuoteAsync(line, cancel))).ConfigureAwait(false);
        var total = quotes.Sum(quote => quote.Total);
        return new Receipt(order.Customer, total, Reference(order.Customer));
    }

    async ValueTask ReserveAsync(OrderLine line)
    {
        if (await catalog.CountAsync(line.Sku).ConfigureAwait(false) < line.Quantity) throw new OutOfStockException(line.Sku);
    }

    static int Discount(int cents, int quantity)
    {
        for (var i = 1; i < quantity; i++) cents = Clamp(cents - i, 0, cents);
        return cents;
    }

    static T Clamp<T>(T value, T low, T high) where T : IComparable<T>
    {
        if (value.CompareTo(low) < 0) return low;
        return value.CompareTo(high) > 0 ? high : value;
    }

    static string Reference(string customer)
    {
        var sum = 0;
        foreach (var part in customer.AsSpan().Split(' ')) sum += Checksum(customer.AsSpan(part));
        return sum.ToString("X4", CultureInfo.InvariantCulture);
    }

    static int Checksum(ReadOnlySpan<char> text)
    {
        var sum = 0;
        foreach (var ch in text) sum = (sum * 31 + ch) & 0xffff;
        return sum;
    }
}
