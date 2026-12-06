using System.Text.Json;

namespace Oagents.Runtime;

/// <summary>
/// The versions of the schema generator, <see cref="SchemaDocuments"/>. A schema document follows the rules of the generator
/// that wrote it, so the schema compatibility check compares a recorded revision with the current contract as that generator
/// writes it: what a later generator adds, such as a constraint that it newly describes, doesn't count as a change of the
/// payload. A document of any generator but the first says which wrote it, in <c>x-oagents-generator</c>, which its id digests
/// with the rest of its content.
/// </summary>
/// <remarks>
/// A release that changes what the generator writes takes the next version, marks its documents, and keeps writing each
/// earlier version's documents for the check. Oagents.Testing compiles this file too.
/// </remarks>
internal static class SchemaGenerations
{
    /// <summary>The keyword that marks a document of any generator but the first.</summary>
    public const string Keyword = "x-oagents-generator";

    /// <summary>The version of the generator that this build has.</summary>
    public const int Current = 1;

    /// <summary>Gets which generator wrote a schema document: its mark, or the first.</summary>
    /// <param name="document">The schema document.</param>
    /// <returns>The generator's version: 1 without a mark, or 0 when the mark isn't a positive integer.</returns>
    public static int Of(JsonElement document) =>
        document.ValueKind != JsonValueKind.Object || !document.TryGetProperty(Keyword, out var mark)
            ? 1
            : mark.ValueKind == JsonValueKind.Number && mark.TryGetInt32(out var version) && version > 0 ? version : 0;
}
