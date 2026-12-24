using System.Buffers;
using System.Text.RegularExpressions;

namespace Pinpoint.Runtime;

/// <summary>
/// Hides credentials in what a trace shows. Works on text that is already described, where a string may
/// be quoted inside another, so a quote can come with any number of backslashes, and may have been cut
/// short, which leaves an ellipsis where its end was.
/// </summary>
static partial class Secrets
{
    public const string Masked = "<masked>";
    const RegexOptions Options = RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    const int TimeoutMs = 2000;

    /// <summary>A JSON Web Token: base64 of <c>{"</c>, then at least one more part.</summary>
    [GeneratedRegex(@"eyJ[\w-]{0,2000}((\.[\w-]*)+…?|…)", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex Jwt();

    /// <summary>An authorization header's value. The digit tells it from prose ("bearer authentication").</summary>
    [GeneratedRegex(@"(?<keep>\b(bearer|basic)\s+)(?=[\w.~+/=-]*\d)[\w.~+/=-]{8,}…?", Options, TimeoutMs)]
    private static partial Regex Authorization();

    /// <summary>The password in <c>scheme://user:password@host</c>.</summary>
    [GeneratedRegex(@"(?<keep>://[^/@\s:""]*:)[^/@\s""]+(?=@)", Options, TimeoutMs)]
    private static partial Regex UrlPassword();

    /// <summary>
    /// <c>Password=…</c> in a connection string, ended by a semicolon, or by the next setting where commas
    /// or ampersands separate them. A SQL parameter (<c>Password = @p1</c>) is not a value.
    /// </summary>
    [GeneratedRegex(@"(?<keep>(password|pwd|account_?key|shared_?access_?key|shared_?access_?signature)\s*=(?>\s*))(?!@\w+[\s,)])(?!<masked>)('([^']|'')+'|(?<quote>\\*"").+?(?<!\\)\k<quote>(?=;|\\*""|$)|((?!;|[,&]\s{0,4}[\w ]{1,40}=|\\{0,16}""([,:}\])\s]|$))(\\.|[^\r\n]))+)", Options, TimeoutMs)]
    private static partial Regex Setting();

    /// <summary><c>access_token=…</c> in a URL or a form. An assembly name has a <c>PublicKeyToken</c>, which is no secret.</summary>
    [GeneratedRegex(@"(?<keep>((?<!PublicKey)token|secret|api_?key|[?&]sig)=)(?!<masked>)[^&;,\s""'\\)}\]]+", Options, TimeoutMs)]
    private static partial Regex Parameter();

    /// <summary><c>"password":"…"</c> in JSON, <c>Password:"…"</c> in a described object and <c>"Password" => "…"</c> in a map.</summary>
    [GeneratedRegex(@"(?<keep>(password|pwd|token|secret|api_?key|account_?key)(\\*"")?\s*(:|=>)\s*(?<quote>\\*""))(?!\k<quote>|<masked>)([^\r\n]+?(?<!\\)(?<end>\k<quote>)|[^\r\n]+$)", Options, TimeoutMs)]
    private static partial Regex Named();

    /// <summary>Each of what every pattern above needs one of has one of these: "://", passWord, pWd, toKen, seCret, Key, siG, Bearer, Basic, eyJ.</summary>
    static readonly SearchValues<char> Marks = SearchValues.Create("/JwWkKcCgGbB");

    /// <summary>Whether matching the patterns is worthwhile. Most values have nothing they look for, and one pass over them says so.</summary>
    static bool MayHoldSecrets(ReadOnlySpan<char> text)
    {
        for (var at = 0; text[at..].IndexOfAny(Marks) is >= 0 and var found; at++)
        {
            at += found;
            var sign = text[at] switch
            {
                '/' => Has(text, at - 1, "://"),
                'J' => Has(text, at - 2, "eyJ"),
                'w' or 'W' => Has(text, at - 4, "password") || Has(text, at - 1, "pwd"),
                'k' or 'K' => Has(text, at, "key") || Has(text, at - 2, "token"),
                'c' or 'C' => Has(text, at - 2, "secret"),
                'g' or 'G' => Has(text, at - 2, "sig"),
                _ => Has(text, at, "bearer") || Has(text, at, "basic"),
            };
            if (sign) return true;
        }
        return false;
    }

    static bool Has(ReadOnlySpan<char> text, int at, string word) => at >= 0 && text[at..].StartsWith(word, StringComparison.OrdinalIgnoreCase);

    public static string Hide(string text)
    {
        // Shorter than any name with a value.
        if (text.Length < 5 || !MayHoldSecrets(text)) return text;
        try
        {
            text = Jwt().Replace(text, Masked);
            text = Authorization().Replace(text, $"${{keep}}{Masked}");
            text = UrlPassword().Replace(text, $"${{keep}}{Masked}");
            text = Setting().Replace(text, $"${{keep}}{Masked}");
            text = Parameter().Replace(text, $"${{keep}}{Masked}");
            return Named().Replace(text, $"${{keep}}{Masked}${{end}}");
        }
        catch (RegexMatchTimeoutException)
        {
            // Not known to be safe to show.
            return $"({text.Length} characters, not checked for secrets in time)";
        }
    }
}
