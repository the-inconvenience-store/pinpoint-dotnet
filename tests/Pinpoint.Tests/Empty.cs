using System.Reflection;

namespace Pinpoint.Tests;

/// <summary>Answers every call with the default of its return type, as a mocking library does.</summary>
public class Empty : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.ReturnType is { IsValueType: true } type && type != typeof(void) ? Activator.CreateInstance(type) : null;
}
