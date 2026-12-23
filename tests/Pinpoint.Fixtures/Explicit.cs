namespace Pinpoint.Fixtures;

sealed class Explicit : INamed
{
    string INamed.Name(string suffix) => $"explicit {suffix}";
}
