using Npgsql;

namespace AgentKit.Postgres.Tests;

/// <summary>A guarded table keeps every row it was given, whatever the statement, except the cleared foreign key it names.</summary>
public sealed class AppendOnlyTests : TestDatabase
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        // Twice, as a replaying migrator would: the second run changes nothing.
        await Exec(PostgresSchema.ReadScript());
        await Exec(PostgresSchema.ReadScript());
        await Exec("""
            CREATE TABLE author (id int PRIMARY KEY);
            CREATE TABLE event (
                id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                author_id int REFERENCES author (id) ON DELETE SET NULL,
                note_id   int,
                body      text NOT NULL);
            CREATE TABLE plain_log (id int PRIMARY KEY, body text NOT NULL);
            INSERT INTO author VALUES (1), (2);
            INSERT INTO event (author_id, note_id, body) VALUES (1, 7, 'first'), (2, 8, 'second');
            INSERT INTO plain_log VALUES (1, 'kept');
            """);
        await Exec(AppendOnly.GuardSql("event", "author_id", "note_id"));
        await Exec(AppendOnly.GuardSql("event", "author_id", "note_id")); // replayed: the same triggers
        await Exec(AppendOnly.GuardSql("plain_log"));
    }

    private async Task<PostgresException> Refused(string sql)
    {
        var e = await Assert.ThrowsAsync<PostgresException>(() => Exec(sql));
        Assert.Equal(AppendOnly.RefusedSqlState, e.SqlState);
        return e;
    }

    private Task<string> Rows(string table, string where = "true") =>
        Scalar<string>($"SELECT coalesce(json_agg(x ORDER BY x.id)::text, '[]') FROM {table} x WHERE {where}");

    [Fact]
    public async Task Update_delete_and_truncate_are_refused_and_every_row_stays_as_written()
    {
        var before = (await Rows("event"), await Rows("plain_log"));

        Assert.Contains("UPDATE refused", (await Refused("UPDATE event SET body = 'rewritten' WHERE id = 1")).MessageText);
        Assert.Contains("DELETE refused", (await Refused("DELETE FROM event WHERE id = 1")).MessageText);
        Assert.Contains("TRUNCATE refused", (await Refused("TRUNCATE event")).MessageText);
        await Refused("UPDATE plain_log SET body = body");          // an UPDATE that changes nothing is still an UPDATE
        await Refused("DELETE FROM plain_log");
        await Refused("TRUNCATE plain_log");

        Assert.Equal(before, (await Rows("event"), await Rows("plain_log")));

        // Appending is what it is for.
        await Exec("INSERT INTO event (author_id, body) VALUES (1, 'third'); INSERT INTO plain_log VALUES (2, 'more')");
        Assert.Equal(3L, await Scalar<long>("SELECT count(*) FROM event"));
    }

    [Fact]
    public async Task A_named_foreign_key_is_cleared_when_its_row_is_deleted_and_never_otherwise()
    {
        // Pointed elsewhere, or cleared while author 1 still exists: refused.
        Assert.Contains("may only be cleared", (await Refused("UPDATE event SET author_id = 2 WHERE id = 1")).MessageText);
        Assert.Contains("row it points at is deleted", (await Refused("UPDATE event SET author_id = NULL WHERE id = 1")).MessageText);
        // A named column that is no foreign key can't be cleared at all.
        Assert.Contains("no single-column foreign key", (await Refused("UPDATE event SET note_id = NULL WHERE id = 1")).MessageText);

        // The author goes: ON DELETE SET NULL clears the event's pointer, and nothing else about the event changes.
        var second = await Rows("event", "x.id = 2");
        await Exec("DELETE FROM author WHERE id = 1");
        Assert.True(await Scalar<bool>("SELECT author_id IS NULL AND note_id = 7 AND body = 'first' FROM event WHERE id = 1"));
        Assert.Equal(second, await Rows("event", "x.id = 2"));

        // A cleared row is as fixed as any other.
        await Refused("UPDATE event SET body = 'edited' WHERE id = 1");
        await Refused("UPDATE event SET author_id = 2 WHERE id = 1");
    }

    [Fact]
    public async Task A_table_in_another_schema_is_guarded_the_same_way()
    {
        await Exec("""
            CREATE SCHEMA audit;
            CREATE TABLE audit.event (id int PRIMARY KEY, author_id int REFERENCES author (id) ON DELETE SET NULL, body text);
            INSERT INTO audit.event VALUES (1, 2, 'kept');
            """);
        await Exec(AppendOnly.GuardSql("audit.event", "author_id"));

        await Refused("UPDATE audit.event SET body = 'x'");
        await Refused("DELETE FROM audit.event");
        await Refused("TRUNCATE audit.event");
        await Refused("UPDATE audit.event SET author_id = NULL");

        // Author 2 goes: both tables' pointers to it are cleared, and nothing else.
        await Exec("DELETE FROM author WHERE id = 2");
        Assert.True(await Scalar<bool>("SELECT author_id IS NULL AND body = 'kept' FROM audit.event WHERE id = 1"));
        Assert.True(await Scalar<bool>("SELECT author_id IS NULL AND body = 'second' FROM public.event WHERE id = 2"));
    }

    [Fact]
    public async Task A_guard_naming_a_column_the_table_does_not_have_refuses_rather_than_ignoring_it()
    {
        await Exec(AppendOnly.GuardSql("plain_log", "no_such_column"));
        Assert.Contains("no column of it", (await Refused("UPDATE plain_log SET body = 'x'")).MessageText);
    }
}
