namespace Pinpoint.Runtime;

/// <summary>The result of a method that returns nothing. Shown as <c>undefined</c>, which every Pinpoint reader leaves out.</summary>
sealed class Undefined
{
    public static readonly Undefined Value = new();
}
