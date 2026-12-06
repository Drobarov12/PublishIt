using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PublishIt.Core.Security;
using Testcontainers.PostgreSql;

namespace PublishIt.IntegrationTests;

/// <summary>
/// Starts PublishIt against a real Postgres:
/// <list type="bullet">
/// <item>If <c>PUBLISHIT_TEST_PG</c> is set (for example <c>Host=localhost;Port=5432;Username=postgres;Password=postgres</c>),
/// a fresh database is created on that server and dropped afterwards. The user must be a superuser.</item>
/// <item>Otherwise a <c>postgres:17</c> container is started with Testcontainers (needs Docker).</item>
/// </list>
/// </summary>
public sealed class PublishItAppFixture : IAsyncLifetime
{
    public const string JwtSecret = "integration-test-secret-integration-test-secret-0001";
    public const string AuthenticatorPassword = "authenticator-test-password";

    private PostgreSqlContainer? _container;
    private string? _createdDatabase;
    private string _serverConnectionString = "";

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;
    public string AdminConnectionString { get; private set; } = "";
    public ApiKeys Keys => Factory.Services.GetRequiredService<ApiKeys>();
    public JwtService Jwt => Factory.Services.GetRequiredService<JwtService>();

    public async Task InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("PUBLISHIT_TEST_PG");
        NpgsqlConnectionStringBuilder admin;

        if (!string.IsNullOrWhiteSpace(external))
        {
            _serverConnectionString = external;
            _createdDatabase = "publishit_test_" + Guid.NewGuid().ToString("N")[..12];
            await ExecOnServerAsync($"CREATE DATABASE \"{_createdDatabase}\"");
            admin = new NpgsqlConnectionStringBuilder(external) { Database = _createdDatabase };
        }
        else
        {
            try
            {
                _container = new PostgreSqlBuilder("postgres:17")
                    .WithCommand("-c", "wal_level=logical")
                    .Build();
                await _container.StartAsync();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Integration tests need Postgres. Start Docker, or set PUBLISHIT_TEST_PG to a superuser " +
                    "connection string, e.g. Host=localhost;Port=5432;Username=postgres;Password=postgres", ex);
            }
            admin = new NpgsqlConnectionStringBuilder(_container.GetConnectionString());
        }

        AdminConnectionString = admin.ConnectionString;

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("PUBLISHIT_DB_HOST", admin.Host);
            b.UseSetting("PUBLISHIT_DB_PORT", admin.Port.ToString());
            b.UseSetting("PUBLISHIT_DB_NAME", admin.Database);
            b.UseSetting("PUBLISHIT_DB_ADMIN_USER", admin.Username);
            b.UseSetting("PUBLISHIT_DB_ADMIN_PASSWORD", admin.Password);
            b.UseSetting("PUBLISHIT_DB_AUTHENTICATOR_PASSWORD", AuthenticatorPassword);
            b.UseSetting("PUBLISHIT_JWT_SECRET", JwtSecret);
        });

        // Creating the client starts the host, which runs migrations (StartupTasks).
        Client = Factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        Client?.Dispose();
        if (Factory is not null) await Factory.DisposeAsync();
        NpgsqlConnection.ClearAllPools();

        if (_createdDatabase is not null)
            await ExecOnServerAsync($"DROP DATABASE IF EXISTS \"{_createdDatabase}\" WITH (FORCE)");
        if (_container is not null)
            await _container.DisposeAsync();
    }

    /// <summary>Runs SQL as the admin (superuser) on the test database.</summary>
    public async Task ExecAdminAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAdminAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>A user access token like the Auth module will issue (M3).</summary>
    public string UserToken(Guid userId, string email = "user@example.com", TimeSpan? lifetime = null)
    {
        var now = DateTimeOffset.UtcNow;
        return Jwt.CreateToken(new Dictionary<string, object>
        {
            ["sub"] = userId.ToString(),
            ["role"] = DbRoles.Authenticated,
            ["aud"] = DbRoles.Authenticated,
            ["email"] = email,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(lifetime ?? TimeSpan.FromHours(1)).ToUnixTimeSeconds(),
        });
    }

    public HttpRequestMessage Request(HttpMethod method, string path, string? apiKey, string? bearer = null)
    {
        var req = new HttpRequestMessage(method, path);
        if (apiKey is not null) req.Headers.Add("apikey", apiKey);
        if (bearer is not null) req.Headers.Authorization = new("Bearer", bearer);
        return req;
    }

    private async Task ExecOnServerAsync(string sql)
    {
        var csb = new NpgsqlConnectionStringBuilder(_serverConnectionString) { Database = "postgres" };
        await using var conn = new NpgsqlConnection(csb.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class AppCollection : ICollectionFixture<PublishItAppFixture>
{
    public const string Name = "PublishIt app";
}
