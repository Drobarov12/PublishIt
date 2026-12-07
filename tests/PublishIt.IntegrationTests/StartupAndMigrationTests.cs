using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PublishIt.Database;

namespace PublishIt.IntegrationTests;

[Collection(AppCollection.Name)]
public class StartupAndMigrationTests(PublishItAppFixture app)
{
    [Fact]
    public async Task Health_is_ok()
    {
        var res = await app.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Ready_after_migrations()
    {
        var res = await app.Client.GetAsync("/health/ready");
        var body = await res.Content.ReadFromJsonAsync<Dictionary<string, object>>();

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("ready", body!["status"].ToString());
        Assert.True(body.ContainsKey("realtime"));
    }

    [Fact]
    public async Task All_migrations_are_recorded()
    {
        var count = await app.ScalarAdminAsync<long>("SELECT count(*) FROM publishit.migrations");
        Assert.Equal(EmbeddedMigrations.All.Count, count);
    }

    [Fact]
    public async Task Running_migrations_again_is_a_no_op()
    {
        var runner = app.Factory.Services.GetRequiredService<MigrationRunner>();
        Assert.Equal(0, await runner.RunAsync());
    }

    [Fact]
    public async Task Api_roles_exist_with_expected_attributes()
    {
        Assert.True(await app.ScalarAdminAsync<bool>(
            "SELECT rolbypassrls FROM pg_roles WHERE rolname = 'service_role'"));
        Assert.False(await app.ScalarAdminAsync<bool>(
            "SELECT rolbypassrls FROM pg_roles WHERE rolname = 'authenticated'"));
        Assert.False(await app.ScalarAdminAsync<bool>(
            "SELECT rolinherit FROM pg_roles WHERE rolname = 'authenticator'"));
        Assert.False(await app.ScalarAdminAsync<bool>(
            "SELECT rolcanlogin FROM pg_roles WHERE rolname = 'anon'"));
    }

    [Fact]
    public async Task Settings_are_synced_from_config()
    {
        Assert.Equal("true", await app.ScalarAdminAsync<string>(
            "SELECT value::text FROM publishit.settings WHERE key = 'auto_enable_rls'"));
        Assert.Equal("[\"public\"]", await app.ScalarAdminAsync<string>(
            "SELECT value::text FROM publishit.settings WHERE key = 'rest_schemas'"));
    }

    [Fact]
    public async Task New_table_in_public_gets_rls_enabled_automatically()
    {
        await app.ExecAdminAsync("CREATE TABLE public.auto_rls_check (id int primary key)");

        Assert.True(await app.ScalarAdminAsync<bool>(
            "SELECT relrowsecurity FROM pg_class WHERE oid = 'public.auto_rls_check'::regclass"));
    }

    [Fact]
    public async Task New_table_outside_exposed_schemas_is_left_alone()
    {
        await app.ExecAdminAsync("CREATE SCHEMA IF NOT EXISTS private_stuff; CREATE TABLE private_stuff.t (id int)");

        Assert.False(await app.ScalarAdminAsync<bool>(
            "SELECT relrowsecurity FROM pg_class WHERE oid = 'private_stuff.t'::regclass"));
    }

    [Fact]
    public async Task Ddl_sends_schema_reload_notification()
    {
        await using var listener = new NpgsqlConnection(app.AdminConnectionString);
        await listener.OpenAsync();
        var received = new TaskCompletionSource<string>();
        listener.Notification += (_, e) => received.TrySetResult(e.Channel);
        await using (var listen = new NpgsqlCommand("LISTEN publishit_schema_reload", listener))
            await listen.ExecuteNonQueryAsync();

        await app.ExecAdminAsync("CREATE TABLE public.notify_check (id int)");
        var wait = listener.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAny(received.Task, wait);

        Assert.True(received.Task.IsCompleted, "No publishit_schema_reload notification received");
        Assert.Equal("publishit_schema_reload", await received.Task);
    }
}
