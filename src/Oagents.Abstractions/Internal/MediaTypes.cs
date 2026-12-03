namespace Oagents.Internal;

/// <summary>RFC 2046 media types, as the CloudEvents <c>datacontenttype</c> attribute holds them.</summary>
internal static class MediaTypes
{
    /// <summary>Whether <paramref name="value"/> is a media type: <c>type/subtype</c>, optionally followed by parameters.</summary>
    public static bool IsValid(string? value)
    {
        if (value is null || !TrySplit(value, out _, out _, out var parameters))
        {
            return false;
        }

        while (!parameters.IsEmpty)
        {
            // parameters: *( OWS ";" OWS name "=" ( token / quoted-string ) )
            parameters = parameters.TrimStart();
            if (parameters.IsEmpty || parameters[0] != ';')
            {
                return false;
            }

            parameters = parameters[1..].TrimStart();
            var equals = parameters.IndexOf('=');
            if (equals <= 0 || !IsToken(parameters[..equals]))
            {
                return false;
            }

            parameters = parameters[(equals + 1)..];
            int length;
            if (!parameters.IsEmpty && parameters[0] == '"')
            {
                length = QuotedStringLength(parameters);
                if (length < 0)
                {
                    return false;
                }
            }
            else
            {
                length = 0;
                while (length < parameters.Length && IsTokenChar(parameters[length]))
                {
                    length++;
                }

                if (length == 0)
                {
                    return false;
                }
            }

            parameters = parameters[length..];
        }

        return true;
    }

    /// <summary>Whether <paramref name="value"/> declares JSON: its subtype is <c>json</c> or ends in <c>+json</c>.</summary>
    public static bool IsJson(string? value) =>
        value is not null && TrySplit(value, out _, out var subtype, out _)
        && (subtype.Equals("json", StringComparison.OrdinalIgnoreCase) || subtype.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether <paramref name="value"/> declares text other than JSON: a <c>text/*</c> type, or XML or YAML
    /// (a subtype of <c>xml</c>, <c>yaml</c> or <c>x-yaml</c>, or one ending in <c>+xml</c> or <c>+yaml</c>).
    /// </summary>
    public static bool IsText(string? value) =>
        value is not null && TrySplit(value, out var type, out var subtype, out _)
        && (type.Equals("text", StringComparison.OrdinalIgnoreCase)
            || subtype.Equals("xml", StringComparison.OrdinalIgnoreCase)
            || subtype.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)
            || subtype.Equals("yaml", StringComparison.OrdinalIgnoreCase)
            || subtype.Equals("x-yaml", StringComparison.OrdinalIgnoreCase)
            || subtype.EndsWith("+yaml", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether <paramref name="value"/> is <c>application/protobuf</c>, the media type CloudEvents uses for protobuf messages.</summary>
    public static bool IsProtobuf(string? value) =>
        value is not null && TrySplit(value, out var type, out var subtype, out _)
        && type.Equals("application", StringComparison.OrdinalIgnoreCase)
        && subtype.Equals("protobuf", StringComparison.OrdinalIgnoreCase);

    private static bool TrySplit(string value, out ReadOnlySpan<char> type, out ReadOnlySpan<char> subtype, out ReadOnlySpan<char> parameters)
    {
        var span = value.AsSpan();
        var semicolon = span.IndexOf(';');
        var mediaType = (semicolon < 0 ? span : span[..semicolon]).TrimEnd();
        parameters = semicolon < 0 ? [] : span[semicolon..];
        var slash = mediaType.IndexOf('/');
        type = slash < 0 ? [] : mediaType[..slash];
        subtype = slash < 0 ? [] : mediaType[(slash + 1)..];
        return IsToken(type) && IsToken(subtype);
    }

    private static bool IsToken(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!IsTokenChar(c))
            {
                return false;
            }
        }

        return true;
    }

    // RFC 2045: any visible US-ASCII character except the tspecials ()<>@,;:\"/[]?=
    private static bool IsTokenChar(char c) => c is > ' ' and < '\x7F' && "()<>@,;:\\\"/[]?=".IndexOf(c) < 0;

    // The length of the quoted-string at the start of value, or -1 if it isn't closed.
    private static int QuotedStringLength(ReadOnlySpan<char> value)
    {
        for (var i = 1; i < value.Length; i++)
        {
            switch (value[i])
            {
                case '\\':
                    i++;
                    break;
                case '"':
                    return i + 1;
                case < ' ' or '\x7F':
                    return -1;
            }
        }

        return -1;
    }
}
