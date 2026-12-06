using Npgsql;
using PublishIt.Core.Configuration;
using PublishIt.Core.Security;

namespace PublishIt.Core.Data;

public interface IDbSessionFactory
{
    /// <summary>
    /// Opens a connection from the API pool, starts a transaction, and switches to the request's role and claims.
    /// Everything is transaction-scoped (<c>set_config(..., true)</c>), so nothing leaks back into the pool.
    /// </summary>
    Task<DbSession> BeginAsync(RequestClaims claims, string? method = null, string? path = null,
        CancellationToken ct = default);
}

/// <summary>
/// One user-scoped transaction. Disposing without <see cref="CommitAsync"/> rolls back.
/// </summary>
public sealed class DbSession : IAsyncDisposable
{
    private bool _completed;

    internal DbSession(NpgsqlConnection connection, NpgsqlTransaction transaction, RequestClaims claims)
    {
        Connection = connection;
        Transaction = transaction;
        Claims = claims;
    }

    public NpgsqlConnection Connection { get; }
    public NpgsqlTransaction Transaction { get; }
    public RequestClaims Claims { get; }

    public NpgsqlCommand CreateCommand(string sql) => new(sql, Connection, Transaction);

    public async Task CommitAsync(CancellationToken ct = default)
    {
        await Transaction.CommitAsync(ct);
        _completed = true;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_completed && Transaction.Connection is not null)
                await Transaction.RollbackAsync();
        }
        catch (NpgsqlException)
        {
            // The connection is broken. Disposing it below throws it away instead of returning it to the pool.
        }
        finally
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }
}

public sealed class DbSessionFactory(DbDataSources dataSources, PublishItOptions options) : IDbSessionFactory
{
    private const string SetupSql =
        "SELECT set_config('role', $1, true), " +
        "set_config('request.jwt.claims', $2, true), " +
        "set_config('request.method', $3, true), " +
        "set_config('request.path', $4, true), " +
        "set_config('statement_timeout', $5, true)";

    public async Task<DbSession> BeginAsync(RequestClaims claims, string? method = null, string? path = null,
        CancellationToken ct = default)
    {
        // The role is checked against a fixed allowlist before it reaches SQL.
        if (!DbRoles.IsApiRole(claims.Role))
            throw new InvalidOperationException($"Role '{claims.Role}' is not an API role.");

        var connection = await dataSources.Api.OpenConnectionAsync(ct);
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct);
            await using (var cmd = new NpgsqlCommand(SetupSql, connection, transaction))
            {
                cmd.Parameters.Add(new NpgsqlParameter { Value = claims.Role });
                cmd.Parameters.Add(new NpgsqlParameter { Value = claims.ClaimsJson });
                cmd.Parameters.Add(new NpgsqlParameter { Value = method ?? "" });
                cmd.Parameters.Add(new NpgsqlParameter { Value = path ?? "" });
                cmd.Parameters.Add(new NpgsqlParameter
                {
                    Value = claims.IsServiceRole ? "0" : options.DbStatementTimeout,
                });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            return new DbSession(connection, transaction, claims);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
