using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Oagents.Runtime;

/// <summary>
/// The ids of event types' JSON Schemas, which events carry as their <c>dataschema</c>: <c>urn:oagents:schema:</c> and the
/// first 16 hexadecimal digits of the SHA-256 of the schema document's canonical form (RFC 8785), without its <c>$id</c>.
/// </summary>
/// <remarks>
/// The id names a schema's content, which includes its <c>title</c>, the event type's name: every process, and a tool in any
/// language, computes the same id for the same schema, and a recorded schema shows if it was edited. Oagents.Testing compiles
/// this file too.
/// </remarks>
internal static class SchemaIds
{
    /// <summary>What every schema id starts with.</summary>
    public const string Prefix = "urn:oagents:schema:";

    /// <summary>The digest's length, in hexadecimal digits: 64 bits.</summary>
    public const int DigestLength = 16;

    /// <summary>The property that holds a schema document's id.</summary>
    public const string IdProperty = "$id";

    /// <summary>Computes the digest of a schema document: what its id ends with.</summary>
    /// <param name="document">The schema document, a JSON object, with or without its <c>$id</c>.</param>
    /// <returns>The digest: 16 lowercase hexadecimal digits.</returns>
    /// <exception cref="FormatException">The document isn't I-JSON.</exception>
    public static string DigestOf(JsonElement document)
    {
        var canonical = JsonCanonicalizer.Canonicalize(document, IdProperty);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash.AsSpan(0, DigestLength / 2));
    }

    /// <summary>Computes the id of a schema document.</summary>
    /// <param name="document">The schema document, a JSON object, with or without its <c>$id</c>.</param>
    /// <returns>The id.</returns>
    /// <exception cref="FormatException">The document isn't I-JSON.</exception>
    public static string Of(JsonElement document) => Prefix + DigestOf(document);
}
