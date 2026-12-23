namespace Pinpoint.Fixtures;

readonly ref struct Window(Span<int> values) : ILength
{
    readonly Span<int> values = values;

    public int Length => values.Length;
}
