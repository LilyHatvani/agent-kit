namespace AgentKit.Postgres;

/// <summary>
/// The package's PostgreSQL schema: the append-only guard's trigger function (<c>fn_guard_append_only</c>) and the
/// <c>worker_cursor</c> table. The host runs <see cref="ReadScript"/> with its migrator (as a numbered script of its own,
/// say). Every statement is <c>CREATE OR REPLACE</c> or <c>IF NOT EXISTS</c>, so running it again changes nothing. The
/// role the app connects as needs SELECT, INSERT and UPDATE on <c>worker_cursor</c>.
/// </summary>
public static class PostgresSchema
{
    /// <summary>The embedded resource's name in the package assembly.</summary>
    public const string ResourceName = "AgentKit.Postgres.Schema.agentkit-postgres.sql";

    /// <summary>The tables the schema creates, for a host that grants per table.</summary>
    public static IReadOnlyList<string> Tables { get; } = ["worker_cursor"];

    /// <summary>The schema script (PostgreSQL 14 or later), as shipped in this package version.</summary>
    public static string ReadScript()
    {
        using var stream = typeof(PostgresSchema).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException($"The embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>Identifier quoting shared by the package's generated SQL.</summary>
internal static class Identifier
{
    /// <summary>
    /// Quotes a table name, plain (<c>event</c>) or schema-qualified (<c>audit.event</c>, split at the first dot). Each
    /// part is double-quoted with its quotes doubled, so a name is never read as SQL.
    /// </summary>
    public static string QuoteTable(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? Quote(name) : Quote(name[..dot]) + "." + Quote(name[(dot + 1)..]);
    }

    /// <summary>One identifier, double-quoted.</summary>
    public static string Quote(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>A string literal, single quotes doubled.</summary>
    public static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
