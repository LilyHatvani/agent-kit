using Npgsql;

namespace AgentKit.Postgres.Tests;

/// <summary>
/// A throwaway database per test, created through AGENTKIT_TEST_ADMIN_CONNECTION (default localhost, password from
/// pgpass) and dropped after. Only a database this run created is ever dropped.
/// </summary>
public abstract class TestDatabase : IAsyncLifetime
{
    private static string Admin => Environment.GetEnvironmentVariable("AGENTKIT_TEST_ADMIN_CONNECTION")
        ?? "Host=localhost;Username=postgres;Database=postgres";

    private readonly string _db = "agentkit_pg_" + Guid.NewGuid().ToString("N")[..12];
    private bool _created;

    /// <summary>A pooled connection string to the test database.</summary>
    protected string Cs => new NpgsqlConnectionStringBuilder(Admin) { Database = _db }.ConnectionString;

    protected NpgsqlDataSource Source { get; private set; } = null!;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public virtual async ValueTask InitializeAsync()
    {
        await using (var admin = new NpgsqlConnection(Admin))
        {
            await admin.OpenAsync(Ct);
            await Exec(admin, $"CREATE DATABASE {_db}");
            _created = true;
        }
        Source = NpgsqlDataSource.Create(Cs);
    }

    public async ValueTask DisposeAsync()
    {
        if (Source is not null) await Source.DisposeAsync();
        if (!_created) return;
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await Exec(admin, $"DROP DATABASE IF EXISTS {_db} WITH (FORCE)");
        GC.SuppressFinalize(this);
    }

    protected async Task<NpgsqlConnection> OpenAsync()
    {
        var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Cs) { Pooling = false }.ConnectionString);
        await c.OpenAsync(Ct);
        return c;
    }

    protected static async Task Exec(NpgsqlConnection c, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    protected async Task Exec(string sql)
    {
        await using var c = await OpenAsync();
        await Exec(c, sql);
    }

    protected async Task<T> Scalar<T>(string sql)
    {
        await using var c = await OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return (T)(await cmd.ExecuteScalarAsync(Ct))!;
    }
}
