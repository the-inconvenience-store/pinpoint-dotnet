namespace Shop;

sealed record Order(string Customer, IReadOnlyList<OrderLine> Lines);
