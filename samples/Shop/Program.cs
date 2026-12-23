using Shop;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<Catalog>();
builder.Services.AddSingleton<Checkout>();
builder.Services.AddHostedService<StockRefresher>();
builder.Services.AddHttpClient<PriceClient>(client => client.BaseAddress = new Uri(builder.Configuration["PriceUrl"] ?? "http://127.0.0.1:5080"));

var app = builder.Build();
app.MapGet("/orders/{sku}/quote", async (string sku, int? quantity, Checkout checkout, CancellationToken cancel) =>
    Results.Ok(await checkout.QuoteAsync(new OrderLine(sku, quantity ?? 1), cancel).ConfigureAwait(false)));
app.MapPost("/orders", async (Order order, Checkout checkout, CancellationToken cancel) =>
{
    try
    {
        return Results.Ok(await checkout.PlaceAsync(order, cancel).ConfigureAwait(false));
    }
    catch (OutOfStockException error)
    {
        return Results.Conflict(error.Message);
    }
});
app.MapGet("/crash", void () => throw new InvalidOperationException("nothing catches this"));

// The service this one asks for prices, in the same process to keep the sample in one piece.
app.MapPost("/prices", (PriceRequest request) => new PriceReply(request.Sku, request.Sku.Length * 100));
await app.RunAsync().ConfigureAwait(false);
