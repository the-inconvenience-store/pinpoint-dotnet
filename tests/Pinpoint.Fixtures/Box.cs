namespace Pinpoint.Fixtures;

sealed class Box<T>(T value)
{
    T held = value;

    public T Swap(T next)
    {
        var old = held;
        held = next;
        return old;
    }

    public async Task<T> SwapLater(T next)
    {
        await Task.Yield();
        return Swap(next);
    }

    public async ValueTask<(T, TOther)> With<TOther>(TOther other)
    {
        await Task.Yield();
        return (held, other);
    }
}
