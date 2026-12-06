using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PublishIt.Core.Data;
using PublishIt.Core.Security;

namespace PublishIt.IntegrationTests;

/// <summary>
/// The core security contract (docs/07-row-level-security.md): SQL run through a DbSession is filtered by RLS
/// for the request's user, and nothing leaks back into the connection pool.
/// </summary>
[Collection(AppCollection.Name)]
public class RlsTests(PublishItAppFixture app) : IAsyncLifetime
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private readonly string _table = "todos_" + Guid.NewGuid().ToString("N")[..8];

    private IDbSessionFactory Sessions => app.Factory.Services.GetRequiredService<IDbSessionFactory>();

    public async Task InitializeAsync()
    {
        await app.ExecAdminAsync($"""
            CREATE TABLE public.{_table} (
              id serial PRIMARY KEY,
              user_id uuid NOT NULL,
              title text NOT NULL
            );
            CREATE POLICY own_rows ON public.{_table} FOR ALL TO authenticated
              USING (user_id = auth.uid()) WITH CHECK (user_id = auth.uid());
            INSERT INTO public.{_table} (user_id, title) VALUES
              ('{Alice}', 'alice 1'), ('{Alice}', 'alice 2'), ('{Bob}', 'bob 1');
            """);
    }

    public Task DisposeAsync() => app.ExecAdminAsync($"DROP TABLE IF EXISTS public.{_table}");

    private static RequestClaims User(Guid id) => new(
        DbRoles.Authenticated, id.ToString(), null, null,
        $$"""{"sub":"{{id}}","role":"authenticated"}""");

    private static readonly RequestClaims Anon = new(DbRoles.Anon, null, null, null, """{"role":"anon"}""");
    private static readonly RequestClaims Service = new(DbRoles.ServiceRole, null, null, null, """{"role":"service_role"}""");

    private async Task<long> CountAs(RequestClaims claims)
    {
        await using var s = await Sessions.BeginAsync(claims);
        await using var cmd = s.CreateCommand($"SELECT count(*) FROM public.{_table}");
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task Users_only_see_their_own_rows()
    {
        Assert.Equal(2, await CountAs(User(Alice)));
        Assert.Equal(1, await CountAs(User(Bob)));
    }

    [Fact]
    public async Task Anon_sees_nothing_without_a_policy()
    {
        Assert.Equal(0, await CountAs(Anon));
    }

    [Fact]
    public async Task Service_role_bypasses_rls()
    {
        Assert.Equal(3, await CountAs(Service));
    }

    [Fact]
    public async Task User_cannot_insert_rows_for_someone_else()
    {
        await using var s = await Sessions.BeginAsync(User(Alice));
        await using var cmd = s.CreateCommand($"INSERT INTO public.{_table} (user_id, title) VALUES ($1, 'sneaky')");
        cmd.Parameters.Add(new NpgsqlParameter { Value = Bob });

        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task User_cannot_update_or_delete_someone_elses_rows()
    {
        await using (var s = await Sessions.BeginAsync(User(Alice)))
        {
            await using var upd = s.CreateCommand($"UPDATE public.{_table} SET title = 'hacked' WHERE user_id = $1");
            upd.Parameters.Add(new NpgsqlParameter { Value = Bob });
            Assert.Equal(0, await upd.ExecuteNonQueryAsync());

            await using var del = s.CreateCommand($"DELETE FROM public.{_table} WHERE user_id = $1");
            del.Parameters.Add(new NpgsqlParameter { Value = Bob });
            Assert.Equal(0, await del.ExecuteNonQueryAsync());
            await s.CommitAsync();
        }

        Assert.Equal(1, await CountAs(User(Bob)));
    }

    [Fact]
    public async Task Committed_writes_are_persisted_and_uncommitted_ones_roll_back()
    {
        await using (var s = await Sessions.BeginAsync(User(Bob)))
        {
            await using var cmd = s.CreateCommand($"INSERT INTO public.{_table} (user_id, title) VALUES ($1, 'kept')");
            cmd.Parameters.Add(new NpgsqlParameter { Value = Bob });
            await cmd.ExecuteNonQueryAsync();
            await s.CommitAsync();
        }
        await using (var s = await Sessions.BeginAsync(User(Bob)))
        {
            await using var cmd = s.CreateCommand($"INSERT INTO public.{_table} (user_id, title) VALUES ($1, 'dropped')");
            cmd.Parameters.Add(new NpgsqlParameter { Value = Bob });
            await cmd.ExecuteNonQueryAsync();
            // no commit
        }

        Assert.Equal(1, await app.ScalarAdminAsync<long>(
            $"SELECT count(*) FROM public.{_table} WHERE title IN ('kept', 'dropped')"));
    }

    [Fact]
    public async Task Role_and_claims_do_not_leak_back_into_the_pool()
    {
        await using (var s = await Sessions.BeginAsync(User(Alice)))
        {
            await using var cmd = s.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync();
        }

        var ds = app.Factory.Services.GetRequiredService<DbDataSources>();
        await using var conn = await ds.Api.OpenConnectionAsync();
        await using var check = new NpgsqlCommand(
            "SELECT current_user::text, coalesce(current_setting('request.jwt.claims', true), '')", conn);
        await using var reader = await check.ExecuteReaderAsync();
        await reader.ReadAsync();

        Assert.Equal("authenticator", reader.GetString(0));
        Assert.Equal("", reader.GetString(1));
    }

    [Fact]
    public async Task Authenticator_alone_has_no_table_access()
    {
        var ds = app.Factory.Services.GetRequiredService<DbDataSources>();
        await using var conn = await ds.Api.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM public.{_table}", conn);

        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteScalarAsync());
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task Non_api_role_is_refused_before_reaching_sql()
    {
        var bad = new RequestClaims("postgres", null, null, null, "{}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sessions.BeginAsync(bad));
    }
}
