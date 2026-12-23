namespace Pinpoint.Runtime;

/// <summary>Bits of <see cref="Slot.Flags"/>.</summary>
static class SlotFlags
{
    public const int Async = 1;
    public const int Threw = 2;
    public const int Done = 4;

    // The rest are set by the writer, after the trace has closed.

    /// <summary>The call sent a request.</summary>
    public const int HasEdge = 8;
    /// <summary>A call under this one is written in full, so this one is too.</summary>
    public const int Keep = 16;
    /// <summary>A detail rule asked for this call in full.</summary>
    public const int Force = 32;
    /// <summary>The trace has been written, finished or not.</summary>
    public const int Written = 64;
}
