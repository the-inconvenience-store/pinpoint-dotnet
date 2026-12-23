namespace Shop;

sealed record Receipt(string Customer, decimal Total, string Reference);
