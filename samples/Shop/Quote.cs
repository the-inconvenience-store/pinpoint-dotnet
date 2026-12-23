namespace Shop;

sealed record Quote(string Sku, int Quantity, decimal Total);
