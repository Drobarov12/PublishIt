using Npgsql;
using PublishIt.Core.Configuration;

namespace PublishIt.Core.Data;

/// <summary>
/// Connection pools (docs/03-database.md):
/// <list type="bullet">
/// <item><see cref="Api"/>: logs in as <c>authenticator</c>. Every user request switches role inside a transaction.</item>
/// <item><see cref="Admin"/>: logs in as the admin (superuser) role. Used for migrations, internal tables and Meta.</item>
/// </list>
/// </summary>
public sealed class DbDataSources : IAsyncDisposable
{
    public const string AuthenticatorRole = "authenticator";

    public NpgsqlDataSource Api { get; }
    public NpgsqlDataSource Admin { get; }

    /// <summary>Admin credentials for the logical replication connection (Realtime), which cannot use a pool.</summary>
    public string ReplicationConnectionString { get; }

    public DbDataSources(PublishItOptions o)
    {
        Api = Build(o, AuthenticatorRole, o.DbAuthenticatorPassword, o.DbApiMaxPoolSize, "publishit-api");
        Admin = Build(o, o.DbAdminUser, o.DbAdminPassword, o.DbAdminMaxPoolSize, "publishit-admin");
        ReplicationConnectionString = new NpgsqlConnectionStringBuilder
        {
            Host = o.DbHost,
            Port = o.DbPort,
            Database = o.DbName,
            Username = o.DbAdminUser,
            Password = o.DbAdminPassword,
            ApplicationName = "publishit-realtime",
        }.ConnectionString;
        SqlEditorConnectionString = new NpgsqlConnectionStringBuilder(ReplicationConnectionString)
        {
            ApplicationName = "publishit-studio-sql",
            Pooling = false,
        }.ConnectionString;
    }

    /// <summary>
    /// Admin credentials without pooling, for the Studio SQL editor: whatever session state a query leaves behind
    /// (SET role, search_path, temp tables, an open transaction) dies with its own connection.
    /// </summary>
    public string SqlEditorConnectionString { get; }

    private static NpgsqlDataSource Build(PublishItOptions o, string user, string password, int maxPool, string appName)
    {
        var csb = new NpgsqlConnectionStringBuilder
        {
            Host = o.DbHost,
            Port = o.DbPort,
            Database = o.DbName,
            Username = user,
            Password = password,
            MaxPoolSize = maxPool,
            ApplicationName = appName,
        };
        return NpgsqlDataSource.Create(csb);
    }

    public async ValueTask DisposeAsync()
    {
        await Api.DisposeAsync();
        await Admin.DisposeAsync();
    }
}
