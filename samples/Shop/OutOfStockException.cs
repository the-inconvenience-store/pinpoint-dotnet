namespace Shop;

sealed class OutOfStockException : Exception
{
    public OutOfStockException() { }

    public OutOfStockException(string sku) : base($"{sku} is out of stock") { }

    public OutOfStockException(string message, Exception innerException) : base(message, innerException) { }
}
