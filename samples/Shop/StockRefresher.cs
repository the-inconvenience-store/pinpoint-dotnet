namespace Shop;

/// <summary>Background work: each round is a trace of its own.</summary>
sealed class StockRefresher(Catalog catalog) : BackgroundService
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) catalog.Refresh();
    }
}
