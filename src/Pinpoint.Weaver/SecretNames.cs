using System.Text.RegularExpressions;
using Mono.Cecil;

namespace Pinpoint.Weaver;

/// <summary>
/// Values that are credentials going by what the source calls them. They are left out where they would
/// be recorded, so they are not in memory either; by the time a trace is written the name is gone.
/// </summary>
static partial class SecretNames
{
    public const string Masked = "<masked>";

    [GeneratedRegex("(password|passwd|passphrase|pwd|secret|token|api_?key|access_?key|private_?key|credentials?|^pin)$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Name();

    public static bool Has(ParameterDefinition parameter) => IsText(parameter.ParameterType) && Name().IsMatch(parameter.Name);

    /// <summary>What a method like <c>GetAccessTokenAsync</c> returns.</summary>
    public static bool Returns(MethodDefinition method)
    {
        var name = method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name;
        var type = method.ReturnType is GenericInstanceType { GenericArguments.Count: 1 } task && task.Name.Contains("Task`", StringComparison.Ordinal) ? task.GenericArguments[0] : method.ReturnType;
        return IsText(type) && Name().IsMatch(name);
    }

    /// <summary>A CancellationToken, or how many tokens there are, is no secret.</summary>
    static bool IsText(TypeReference type) => type.FullName is "System.String" or "System.Byte[]" or "System.Char[]";
}
