namespace Shop;

/// <summary>Asks the price service.</summary>
sealed class PriceClient(HttpClient http)
{
    public async Task<int> GetAsync(string sku, CancellationToken cancel)
    {
        using var response = await http.PostAsJsonAsync("/prices", new PriceRequest(sku), cancel).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<PriceReply>(cancel).ConfigureAwait(false);
        return reply!.Cents;
    }
}
