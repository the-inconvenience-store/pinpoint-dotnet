namespace Pinpoint.Runtime;

/// <summary>Stopwatch timestamps, which every time is kept as until it is written.</summary>
static class Clock
{
    public static long Now => System.Diagnostics.Stopwatch.GetTimestamp();
    public static double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    public static long Ticks(double ms) => (long)(ms * System.Diagnostics.Stopwatch.Frequency / 1000);
    public static double Round(double ms) => Math.Round(ms, 2, MidpointRounding.AwayFromZero);
}
