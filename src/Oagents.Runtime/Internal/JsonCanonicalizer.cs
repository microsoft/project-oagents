using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Oagents.Runtime;

/// <summary>
/// The JSON Canonicalization Scheme (RFC 8785): properties sorted by their UTF-16 code units, no whitespace, strings escaped
/// minimally, numbers written as ECMAScript writes them. A digest of this form is the same in every language, however the
/// JSON was formatted.
/// </summary>
/// <remarks>Oagents.Testing compiles this file too, to check the schema ids of the schemas it records.</remarks>
internal static class JsonCanonicalizer
{
    /// <summary>Writes a JSON value in its canonical form.</summary>
    /// <param name="element">The value.</param>
    /// <param name="excludedProperty">A property of the root object to leave out, such as a digest's own place.</param>
    /// <returns>The canonical form.</returns>
    /// <exception cref="FormatException">
    /// The value isn't I-JSON: an object has a property twice, a string has a lone surrogate, or a number isn't a finite double.
    /// </exception>
    public static string Canonicalize(JsonElement element, string? excludedProperty = null)
    {
        var builder = new StringBuilder();
        Write(builder, element, excludedProperty);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonElement element, string? excludedProperty = null)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                string? previous = null;
                foreach (var property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    if (property.Name == excludedProperty)
                    {
                        continue;
                    }

                    if (previous is not null)
                    {
                        if (previous == property.Name)
                        {
                            throw new FormatException($"The property '{property.Name}' appears twice, which I-JSON forbids.");
                        }

                        builder.Append(',');
                    }

                    WriteString(builder, property.Name);
                    builder.Append(':');
                    Write(builder, property.Value);
                    previous = property.Name;
                }

                builder.Append('}');
                break;

            case JsonValueKind.Array:
                builder.Append('[');
                var first = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    Write(builder, item);
                    first = false;
                }

                builder.Append(']');
                break;

            case JsonValueKind.String:
                WriteString(builder, element.GetString()!);
                break;

            case JsonValueKind.Number:
                WriteNumber(builder, element.TryGetDouble(out var number) ? number : double.NaN);
                break;

            case JsonValueKind.True:
                builder.Append("true");
                break;

            case JsonValueKind.False:
                builder.Append("false");
                break;

            case JsonValueKind.Null:
                builder.Append("null");
                break;

            default:
                throw new FormatException($"A JSON value can't be {element.ValueKind}.");
        }
    }

    /// <summary>Writes a string as RFC 8785 §3.2.2.2 does.</summary>
    private static void WriteString(StringBuilder builder, string value)
    {
        builder.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                builder.Append(c).Append(value[++i]);
                continue;
            }

            if (char.IsSurrogate(c))
            {
                throw new FormatException($"The string has a lone surrogate (U+{(int)c:X4}) at {i}, which I-JSON forbids.");
            }

            _ = c switch
            {
                '"' => builder.Append("\\\""),
                '\\' => builder.Append("\\\\"),
                '\b' => builder.Append("\\b"),
                '\t' => builder.Append("\\t"),
                '\n' => builder.Append("\\n"),
                '\f' => builder.Append("\\f"),
                '\r' => builder.Append("\\r"),
                < ' ' => builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"),
                _ => builder.Append(c),
            };
        }

        builder.Append('"');
    }

    /// <summary>Writes a number as ECMAScript's <c>Number.prototype.toString</c> does (ECMA-262 §7.1.12.1).</summary>
    private static void WriteNumber(StringBuilder builder, double value)
    {
        if (!double.IsFinite(value))
        {
            throw new FormatException("A number must be a finite double, which I-JSON requires.");
        }

        if (value == 0)
        {
            builder.Append('0');
            return;
        }

        if (value < 0)
        {
            builder.Append('-');
            value = -value;
        }

        // .NET writes the shortest digits that round-trip, as ECMAScript does: only the layout differs.
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var exponentAt = text.IndexOf('E', StringComparison.Ordinal);
        var mantissa = exponentAt < 0 ? text : text[..exponentAt];
        var exponent = exponentAt < 0 ? 0 : int.Parse(text[(exponentAt + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var point = mantissa.IndexOf('.', StringComparison.Ordinal);
        var digits = point < 0 ? mantissa : mantissa.Remove(point, 1);

        // The value is 0.digits × 10^n, with no leading or trailing zeros in digits.
        var n = (point < 0 ? mantissa.Length : point) + exponent;
        var leadingZeros = digits.Length - digits.TrimStart('0').Length;
        digits = digits.Trim('0');
        n -= leadingZeros;
        var k = digits.Length;

        if (k <= n && n <= 21)
        {
            builder.Append(digits).Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            builder.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            builder.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            builder.Append(digits[0]);
            if (k > 1)
            {
                builder.Append('.').Append(digits, 1, k - 1);
            }

            builder.Append('e').Append(n - 1 < 0 ? '-' : '+').Append(Math.Abs(n - 1).ToString(CultureInfo.InvariantCulture));
        }
    }
}
