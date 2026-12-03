using System.Buffers;
using System.Text;

namespace Oagents.Internal;

/// <summary>Validation of the strings that CloudEvents attributes, and Oagents' identities, carry.</summary>
internal static class CloudEventsText
{
    /// <summary>
    /// Whether <paramref name="value"/> is a CloudEvents <c>String</c>: no control characters (U+0000–U+001F,
    /// U+007F–U+009F), no Unicode noncharacters, and no unpaired surrogates.
    /// </summary>
    public static bool IsValidString(ReadOnlySpan<char> value)
    {
        while (!value.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(value, out var rune, out var consumed) != OperationStatus.Done)
            {
                return false;
            }

            var codePoint = rune.Value;
            if (codePoint <= 0x1F || codePoint is >= 0x7F and <= 0x9F || IsNoncharacter(codePoint))
            {
                return false;
            }

            value = value[consumed..];
        }

        return true;
    }

    /// <summary>
    /// Whether <paramref name="value"/> can be a key: a non-empty CloudEvents <c>String</c> of at most
    /// <paramref name="maxLength"/> characters, other than <c>.</c> and <c>..</c>, which URI paths remove.
    /// </summary>
    public static bool IsValidKey(string? value, int maxLength) =>
        !string.IsNullOrEmpty(value) && value.Length <= maxLength && value is not "." and not ".." && IsValidString(value);

    /// <summary>
    /// Whether <paramref name="name"/> can name a CloudEvents attribute: lowercase ASCII letters and digits only.
    /// </summary>
    public static bool IsValidAttributeName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (c is not (>= 'a' and <= 'z') and not (>= '0' and <= '9'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether <paramref name="value"/> starts with a scheme and a colon, which make a URI-reference an absolute URI
    /// (RFC 3986, §3.1 and §4.3).
    /// </summary>
    public static bool HasScheme(ReadOnlySpan<char> value)
    {
        var colon = value.IndexOf(':');
        if (colon < 1 || !char.IsAsciiLetter(value[0]))
        {
            return false;
        }

        foreach (var c in value[1..colon])
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether <paramref name="value"/> is an absolute URI: a URI-reference (<see cref="IsUriReference(string)"/>) with a scheme.
    /// </summary>
    public static bool IsAbsoluteUri(string value) => HasScheme(value) && IsUriReference(value);

    /// <summary>
    /// Whether <paramref name="value"/> is a URI-reference: a CloudEvents <c>String</c> with no white space that
    /// <see cref="Uri"/> parses, as an absolute URI if it has a scheme (RFC 3986, §4.1). <see cref="Uri"/> alone is looser: it
    /// keeps white space, reads <c>a:</c> as a relative reference, and on Unix reads a path that starts with <c>/</c> as an
    /// absolute file URI.
    /// </summary>
    public static bool IsUriReference(string value) =>
        IsValidString(value) && !ContainsWhiteSpace(value)
        && Uri.TryCreate(value, HasScheme(value) ? UriKind.Absolute : UriKind.RelativeOrAbsolute, out _);

    /// <summary>Whether <paramref name="value"/> has a white-space character, which no URI has.</summary>
    public static bool ContainsWhiteSpace(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }

    // U+FDD0–U+FDEF, and the last two code points of every plane.
    private static bool IsNoncharacter(int codePoint) => codePoint is >= 0xFDD0 and <= 0xFDEF || (codePoint & 0xFFFE) == 0xFFFE;
}
