using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PublishIt.Rest.Schema;

namespace PublishIt.IntegrationTests;

/// <summary>GET /rest/v1/{table} end to end: HTTP → parser → SQL → Postgres (with RLS) → JSON.</summary>
[Collection(AppCollection.Name)]
public class RestReadTests(PublishItAppFixture app) : IAsyncLifetime
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

    private string Profiles => "profiles_" + _suffix;
    private string Todos => "todos_" + _suffix;
    private string Comments => "comments_" + _suffix;

    public async Task InitializeAsync()
    {
        await app.ExecAdminAsync($"""
            CREATE TABLE public.{Profiles} (id uuid PRIMARY KEY, username text NOT NULL);
            CREATE TABLE public.{Todos} (
              id int PRIMARY KEY,
              user_id uuid NOT NULL REFERENCES public.{Profiles}(id),
              title text NOT NULL,
              done boolean NOT NULL DEFAULT false,
              due date
            );
            CREATE TABLE public.{Comments} (
              id int PRIMARY KEY,
              todo_id int NOT NULL REFERENCES public.{Todos}(id),
              body text NOT NULL
            );

            CREATE POLICY read_all ON public.{Profiles} FOR SELECT TO anon, authenticated USING (true);
            CREATE POLICY own_todos ON public.{Todos} FOR ALL TO authenticated USING (user_id = auth.uid());
            CREATE POLICY read_comments ON public.{Comments} FOR SELECT TO authenticated USING (true);

            INSERT INTO public.{Profiles} VALUES ('{Alice}', 'alice'), ('{Bob}', 'bob');
            INSERT INTO public.{Todos} (id, user_id, title, done, due) VALUES
              (1, '{Alice}', 'buy milk', false, '2026-12-01'),
              (2, '{Alice}', 'walk dog', true, NULL),
              (3, '{Alice}', 'write docs', false, '2026-12-24'),
              (4, '{Bob}', 'bob task', false, NULL);
            INSERT INTO public.{Comments} VALUES (1, 1, 'whole milk'), (2, 1, 'or oat'), (3, 3, 'in markdown');
            """);
        // Don't wait for the NOTIFY debounce; reload right away.
        await app.Factory.Services.GetRequiredService<SchemaCache>().ReloadAsync();
    }

    public Task DisposeAsync() =>
        app.ExecAdminAsync($"DROP TABLE IF EXISTS public.{Comments}, public.{Todos}, public.{Profiles}");

    private async Task<HttpResponseMessage> Get(string pathAndQuery, string? bearer = null,
        Action<HttpRequestMessage>? configure = null)
    {
        var req = app.Request(HttpMethod.Get, "/rest/v1/" + pathAndQuery, app.Keys.AnonKey, bearer);
        configure?.Invoke(req);
        return await app.Client.SendAsync(req);
    }

    private string AsService => app.Keys.ServiceRoleKey;
    private string AsAlice => app.UserToken(Alice);

    private static async Task<JsonElement> Json(HttpResponseMessage res) =>
        JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Service_role_reads_all_rows()
    {
        var res = await Get($"{Todos}?order=id", AsService);
        var rows = await Json(res);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(4, rows.GetArrayLength());
        Assert.Equal("buy milk", rows[0].GetProperty("title").GetString());
    }

    [Fact]
    public async Task Rls_limits_users_to_their_own_rows()
    {
        var rows = await Json(await Get($"{Todos}?select=id&order=id", AsAlice));
        Assert.Equal([1, 2, 3], rows.EnumerateArray().Select(r => r.GetProperty("id").GetInt32()));

        var bobRows = await Json(await Get(Todos, app.UserToken(Bob)));
        Assert.Equal(1, bobRows.GetArrayLength());
    }

    [Fact]
    public async Task Anon_without_policy_gets_empty_array()
    {
        var res = await Get(Todos);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("[]", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Filters_order_and_select_with_alias()
    {
        var rows = await Json(await Get($"{Todos}?select=id,name:title&done=eq.false&order=id.desc", AsAlice));

        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal(3, rows[0].GetProperty("id").GetInt32());
        Assert.Equal("write docs", rows[0].GetProperty("name").GetString());
        Assert.False(rows[0].TryGetProperty("title", out _));
    }

    [Fact]
    public async Task Typed_comparisons_work_through_unknown_parameters()
    {
        var byDate = await Json(await Get($"{Todos}?select=id&due=gt.2026-12-10", AsService));
        Assert.Equal(3, byDate[0].GetProperty("id").GetInt32());

        var byUuid = await Json(await Get($"{Todos}?select=id&user_id=eq.{Bob}", AsService));
        Assert.Equal(4, byUuid[0].GetProperty("id").GetInt32());

        var byIn = await Json(await Get($"{Todos}?select=id&id=in.(2,4)&order=id", AsService));
        Assert.Equal([2, 4], byIn.EnumerateArray().Select(r => r.GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task Or_groups_and_is_null()
    {
        var rows = await Json(await Get($"{Todos}?select=id&or=(done.is.true,due.is.null)&order=id", AsService));
        Assert.Equal([2, 4], rows.EnumerateArray().Select(r => r.GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task Ilike_with_wildcards()
    {
        var rows = await Json(await Get($"{Todos}?select=id&title=ilike.*MILK*", AsService));
        Assert.Equal(1, rows[0].GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Paging_sets_content_range_with_exact_count()
    {
        var res = await Get($"{Todos}?select=id&order=id&limit=2&offset=1", AsService,
            r => r.Headers.Add("Prefer", "count=exact"));
        var rows = await Json(res);

        Assert.Equal([2, 3], rows.EnumerateArray().Select(r => r.GetProperty("id").GetInt32()));
        // "1-2/4" has no unit, so HttpClient can't parse it as a typed ContentRange. Read the raw value.
        Assert.Equal("1-2/4", res.Content.Headers.NonValidated["Content-Range"].ToString());
    }

    [Fact]
    public async Task Range_header_works_like_limit_offset()
    {
        var res = await Get($"{Todos}?select=id&order=id", AsService, r => r.Headers.TryAddWithoutValidation("Range", "0-1")); // HttpClient insists on a unit otherwise
        var rows = await Json(res);

        Assert.Equal([1, 2], rows.EnumerateArray().Select(r => r.GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task Head_returns_no_body()
    {
        var req = app.Request(HttpMethod.Head, $"/rest/v1/{Todos}", app.Keys.AnonKey, AsService);
        req.Headers.Add("Prefer", "count=exact");
        var res = await app.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Single_object_returns_an_object_or_406()
    {
        var one = await Get($"{Todos}?id=eq.1", AsService,
            r => r.Headers.Add("Accept", "application/vnd.publishit.object+json"));
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.Equal(JsonValueKind.Object, (await Json(one)).ValueKind);

        var many = await Get(Todos, AsService,
            r => r.Headers.Add("Accept", "application/vnd.publishit.object+json"));
        Assert.Equal(HttpStatusCode.NotAcceptable, many.StatusCode);

        var none = await Get($"{Todos}?id=eq.999", AsService,
            r => r.Headers.Add("Accept", "application/vnd.publishit.object+json"));
        Assert.Equal(HttpStatusCode.NotAcceptable, none.StatusCode);
    }

    [Fact]
    public async Task Embeds_many_to_one_and_one_to_many()
    {
        var rows = await Json(await Get(
            $"{Todos}?select=id,owner:{Profiles}(username),{Comments}(body)&id=eq.1", AsAlice));

        var row = rows[0];
        Assert.Equal("alice", row.GetProperty("owner").GetProperty("username").GetString());
        Assert.Equal(2, row.GetProperty(Comments).GetArrayLength());
    }

    [Fact]
    public async Task Embedded_rows_respect_rls()
    {
        // Comments are only readable for authenticated; Bob's todo has none, Alice's todos are invisible to Bob.
        var rows = await Json(await Get($"{Profiles}?select=username,{Todos}(id)&order=username", app.UserToken(Bob)));

        Assert.Equal(0, rows[0].GetProperty(Todos).GetArrayLength()); // alice's todos hidden from bob
        Assert.Equal(1, rows[1].GetProperty(Todos).GetArrayLength()); // bob's own
    }

    [Fact]
    public async Task Unknown_table_is_404()
    {
        var res = await Get("does_not_exist", AsService);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("PI-REST-404", (await Json(res)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Unknown_column_is_400_with_hint()
    {
        var res = await Get($"{Todos}?select=nope", AsService);
        var body = await Json(res);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("title", body.GetProperty("hint").GetString());
    }

    [Fact]
    public async Task Invalid_value_for_column_type_is_400()
    {
        var res = await Get($"{Todos}?user_id=eq.not-a-uuid", AsService);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("22P02", (await Json(res)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Internal_schemas_are_not_exposed()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Get("settings", AsService)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get("migrations", AsService)).StatusCode);
    }

    [Fact]
    public async Task New_table_appears_after_ddl_without_manual_reload()
    {
        var table = "late_" + _suffix;
        await app.ExecAdminAsync($"CREATE TABLE public.{table} (id int); ALTER TABLE public.{table} DISABLE ROW LEVEL SECURITY;");
        try
        {
            HttpStatusCode status = HttpStatusCode.NotFound;
            for (var i = 0; i < 50 && status == HttpStatusCode.NotFound; i++)
            {
                await Task.Delay(100);
                status = (await Get(table, AsService)).StatusCode;
            }
            Assert.Equal(HttpStatusCode.OK, status);
        }
        finally
        {
            await app.ExecAdminAsync($"DROP TABLE IF EXISTS public.{table}");
        }
    }
}
