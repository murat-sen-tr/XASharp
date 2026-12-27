using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace XASharp;

// Identifiers cannot be SQL parameters. Compiled into each database assembly so none has to expose it.
internal static partial class TableName
{
    // 63 is PostgreSQL's limit. It truncates a longer name instead of refusing it.
    [GeneratedRegex(@"\A([A-Za-z_][A-Za-z0-9_]{0,62})\.([A-Za-z_][A-Za-z0-9_]{0,62})\z", RegexOptions.CultureInvariant)]
    private static partial Regex SchemaAndTable();

    internal static string Quote(string name, char open, char close, [CallerArgumentExpression(nameof(name))] string? parameter = null) =>
        SchemaAndTable().Match(name ?? "") is { Success: true } match
            ? $"{open}{match.Groups[1].Value}{close}.{open}{match.Groups[2].Value}{close}"
            : throw new ArgumentException("Use schema.table with ASCII letters, digits and underscores, up to 63 characters each.", parameter);
}
