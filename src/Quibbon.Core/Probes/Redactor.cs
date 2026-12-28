using System.Text.RegularExpressions;

namespace Quibbon.Probes;

/// <summary>Masks what looks like a secret before it leaves for an LLM. A safety net for logs, not a guarantee.</summary>
public static partial class Redactor
{
    private const string Mask = "[redacted]";

    public static string Redact(string text)
    {
        text = PrivateKey().Replace(text, Mask);
        text = Assignment().Replace(text, m => m.Groups["key"].Value + Mask);
        text = Header().Replace(text, m => m.Groups["key"].Value + Mask);
        text = UrlPassword().Replace(text, m => m.Groups["before"].Value + Mask + "@");
        text = PasswordHash().Replace(text, Mask);
        return KnownToken().Replace(text, Mask);
    }

    [GeneratedRegex("-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(-----END [A-Z ]*PRIVATE KEY-----|$)", RegexOptions.Singleline)]
    private static partial Regex PrivateKey();

    [GeneratedRegex("""(?<key>[\w-]*(password|passwd|pwd|secret|api[_-]?key|access[_-]?key|token)["']?\s*[=:]\s*["']?)[^\s"'&;,]+""", RegexOptions.IgnoreCase)]
    private static partial Regex Assignment();

    [GeneratedRegex("""(?<key>\b(bearer|basic)\s+)[A-Za-z0-9+/_.~=-]{8,}""", RegexOptions.IgnoreCase)]
    private static partial Regex Header();

    [GeneratedRegex("""(?<before>\b[a-z][a-z0-9+.-]*://[^\s:/@]+:)[^\s@/]+@""", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPassword();

    /// <summary>As in /etc/shadow, and as many applications keep them.</summary>
    [GeneratedRegex("""\$(1|2[abxy]?|5|6|7|y|gy|argon2(id|i|d))\$[A-Za-z0-9./+=,$-]{16,}""")]
    private static partial Regex PasswordHash();

    [GeneratedRegex("""\b(sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|AKIA[A-Z0-9]{16}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]*)""")]
    private static partial Regex KnownToken();
}
