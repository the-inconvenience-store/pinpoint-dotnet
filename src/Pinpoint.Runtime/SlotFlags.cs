namespace Pinpoint.Runtime;

/// <summary>Bits of <see cref="Slot.Flags"/>, and of <see cref="Slot.Marks"/>.</summary>
static class SlotFlags
{
    public const int Entered = 1;
    public const int Async = 2;
    public const int Threw = 4;
    public const int Done = 8;

    /// <summary>The call sent a request.</summary>
    public const int HasEdge = 1;
    /// <summary>A call under this one is written in full, so this one is too.</summary>
    public const int Keep = 2;
    /// <summary>A detail rule asked for this call in full.</summary>
    public const int Force = 4;
}
