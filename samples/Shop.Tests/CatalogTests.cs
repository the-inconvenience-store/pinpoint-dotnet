using Xunit;

namespace Shop.Tests;

public sealed class CatalogTests
{
    [Fact]
    public async Task CountsWhatIsInStock()
    {
        var catalog = new Catalog();
        catalog.Refresh();
        Assert.Equal(12, await catalog.CountAsync("mug"));
        Assert.Equal(1, catalog.Refreshes);
    }

    [Theory]
    [InlineData("poster")]
    [InlineData("unknown")]
    public async Task HasNoneOfWhatIsNot(string sku) => Assert.Equal(0, await new Catalog().CountAsync(sku));
}
