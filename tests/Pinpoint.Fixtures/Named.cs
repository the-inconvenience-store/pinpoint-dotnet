namespace Pinpoint.Fixtures;

abstract class Named(string owner)
{
    protected string Owner { get; } = owner;
}
