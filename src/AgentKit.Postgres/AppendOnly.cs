namespace AgentKit.Postgres;

/// <summary>
/// The append-only guard: a table whose rows, once written, are never changed or removed (an event log, a journal, an
/// audit trail). <see cref="GuardSql"/> attaches <c>fn_guard_append_only</c> (from <see cref="PostgresSchema"/>) to a
/// table; the database then refuses every DELETE, TRUNCATE and UPDATE on it, whoever sends them, with SQLSTATE
/// <see cref="RefusedSqlState"/>.
/// </summary>
public static class AppendOnly
{
    /// <summary>The SQLSTATE every refusal carries: 23001, <c>restrict_violation</c>.</summary>
    public const string RefusedSqlState = "23001";

    /// <summary>
    /// The DDL that guards <paramref name="table"/>: a row trigger before UPDATE or DELETE and a statement trigger before
    /// TRUNCATE, both <c>CREATE OR REPLACE TRIGGER</c> (PostgreSQL 14 or later), so it can run in a migration that is
    /// replayed. Put it in a migration after the table and the package schema.
    /// </summary>
    /// <param name="table">The table, plain or schema-qualified (<c>audit.event</c>).</param>
    /// <param name="clearable">
    /// Columns an UPDATE may clear, and only clear: each must be a single-column foreign key (declared
    /// <c>ON DELETE SET NULL</c>), and it may go to NULL only once the row it points at is deleted. Nothing else in the
    /// row may change in the same statement. None: every UPDATE is refused.
    /// </param>
    public static string GuardSql(string table, params string[] clearable)
    {
        ArgumentNullException.ThrowIfNull(clearable);
        var quoted = Identifier.QuoteTable(table);
        var bare = table[(table.IndexOf('.', StringComparison.Ordinal) + 1)..];
        var args = string.Join(", ", clearable.Select(c =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(c, nameof(clearable));
            return Identifier.Literal(c);
        }));
        return $"""
            CREATE OR REPLACE TRIGGER {Identifier.Quote(bare + "_append_only")} BEFORE UPDATE OR DELETE ON {quoted}
                FOR EACH ROW EXECUTE FUNCTION fn_guard_append_only({args});
            CREATE OR REPLACE TRIGGER {Identifier.Quote(bare + "_no_truncate")} BEFORE TRUNCATE ON {quoted}
                FOR EACH STATEMENT EXECUTE FUNCTION fn_guard_append_only();
            """;
    }
}
