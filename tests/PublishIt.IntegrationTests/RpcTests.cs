using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PublishIt.Rest.Schema;

namespace PublishIt.IntegrationTests;

/// <summary>/rest/v1/rpc/{function} and the OpenAPI document, end to end.</summary>
[Collection(AppCollection.Name)]
public class RpcTests(PublishItAppFixture app) : IAsyncLifetime
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private readonly string _s = Guid.NewGuid().ToString("N")[..8];

    private string Items => "items_" + _s;
    private string F(string name) => $"{name}_{_s}";

    public async Task InitializeAsync()
    {
        await app.ExecAdminAsync($"""
            CREATE TABLE public.{Items} (id int PRIMARY KEY, user_id uuid NOT NULL, title text NOT NULL, done boolean NOT NULL DEFAULT false);
            CREATE POLICY own ON public.{Items} FOR ALL TO authenticated USING (user_id = auth.uid());
            INSERT INTO public.{Items} VALUES (1, '{Alice}', 'milk', false), (2, '{Alice}', 'bread', true), (3, '{Bob}', 'bob', false);

            CREATE FUNCTION public.{F("add")}(a int, b int) RETURNS int LANGUAGE sql IMMUTABLE AS 'SELECT a + b';
            CREATE FUNCTION public.{F("greet")}(name text DEFAULT 'world') RETURNS text LANGUAGE sql STABLE AS $$SELECT 'hello ' || name$$;
            CREATE FUNCTION public.{F("my_items")}() RETURNS SETOF public.{Items} LANGUAGE sql STABLE AS $$SELECT * FROM public.{Items} ORDER BY id$$;
            CREATE FUNCTION public.{F("search")}(q text) RETURNS TABLE(id int, title text) LANGUAGE sql STABLE
              AS $$SELECT id, title FROM public.{Items} WHERE title ILIKE '%' || q || '%' ORDER BY id$$;
            CREATE FUNCTION public.{F("complete")}(item_id int) RETURNS void LANGUAGE sql
              AS $$UPDATE public.{Items} SET done = true WHERE id = item_id$$;
            CREATE FUNCTION public.{F("count_json")}(jsonb) RETURNS int LANGUAGE sql IMMUTABLE AS 'SELECT jsonb_array_length($1)';
            CREATE FUNCTION public.{F("whoami")}() RETURNS text LANGUAGE sql STABLE AS 'SELECT auth.uid()::text';
            CREATE FUNCTION public.{F("sum_all")}(nums int[]) RETURNS int LANGUAGE sql IMMUTABLE AS 'SELECT sum(n)::int FROM unnest(nums) n';
            CREATE FUNCTION public.{F("stats")}(OUT total int, OUT open int) LANGUAGE sql STABLE
              AS $$SELECT count(*)::int, count(*) FILTER (WHERE NOT done)::int FROM public.{Items}$$;
            CREATE FUNCTION public.{F("series")}(n int) RETURNS SETOF int LANGUAGE sql IMMUTABLE AS 'SELECT generate_series(1, n)';
            CREATE FUNCTION public.{F("fail")}() RETURNS int LANGUAGE plpgsql AS $$BEGIN RAISE EXCEPTION 'nope' USING HINT = 'try again'; END$$;
            """);
        await app.Factory.Services.GetRequiredService<SchemaCache>().ReloadAsync();
    }

    public Task DisposeAsync() => app.ExecAdminAsync($"""
        DROP TABLE IF EXISTS public.{Items} CASCADE;
        DROP FUNCTION IF EXISTS public.{F("add")}, public.{F("greet")}, public.{F("search")}, public.{F("complete")},
          public.{F("count_json")}, public.{F("whoami")}, public.{F("sum_all")}, public.{F("stats")},
          public.{F("series")}, public.{F("fail")};
        """);

    private async Task<HttpResponseMessage> Post(string fn, string json, string? bearer = null, string query = "")
    {
        var req = app.Request(HttpMethod.Post, $"/rest/v1/rpc/{F(fn)}{query}", app.Keys.AnonKey, bearer);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await app.Client.SendAsync(req);
    }

    private Task<HttpResponseMessage> Get(string fnAndQuery, string? bearer = null) =>
        app.Client.SendAsync(app.Request(HttpMethod.Get, $"/rest/v1/rpc/{fnAndQuery}", app.Keys.AnonKey, bearer));

    private static async Task<string> Body(HttpResponseMessage res) => await res.Content.ReadAsStringAsync();

    private static async Task<JsonElement> Json(HttpResponseMessage res) => JsonDocument.Parse(await Body(res)).RootElement;

    [Fact]
    public async Task Scalar_function_with_named_arguments()
    {
        var res = await Post("add", """{"a":2,"b":3}""");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("5", await Body(res));
    }

    [Fact]
    public async Task Stable_function_via_get_with_query_arguments_and_defaults()
    {
        Assert.Equal("\"hello ana\"", await Body(await Get($"{F("greet")}?name=ana")));
        Assert.Equal("\"hello world\"", await Body(await Get(F("greet"))));
        Assert.Equal("7", await Body(await Get($"{F("add")}?a=3&b=4")));
    }

    [Fact]
    public async Task Volatile_function_cannot_be_called_with_get()
    {
        var res = await Get($"{F("complete")}?item_id=1", app.UserToken(Alice));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
        Assert.Equal("PI-REST-405", (await Json(res)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Void_function_returns_204_and_runs_under_rls()
    {
        Assert.Equal(HttpStatusCode.NoContent, (await Post("complete", """{"item_id":1}""", app.UserToken(Alice))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post("complete", """{"item_id":3}""", app.UserToken(Alice))).StatusCode);

        Assert.True(await app.ScalarAdminAsync<bool>($"SELECT done FROM public.{Items} WHERE id = 1"));
        // SECURITY INVOKER: Alice's update could not see Bob's row.
        Assert.False(await app.ScalarAdminAsync<bool>($"SELECT done FROM public.{Items} WHERE id = 3"));
    }

    [Fact]
    public async Task Setof_table_function_respects_rls_and_accepts_select_filters_and_order()
    {
        var res = await Get($"{F("my_items")}?select=id,title&done=eq.false&order=id.desc", app.UserToken(Alice));
        var rows = await Json(res);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal("milk", rows[0].GetProperty("title").GetString());
        Assert.False(rows[0].TryGetProperty("done", out _));
    }

    [Fact]
    public async Task Returns_table_function_with_argument_and_count()
    {
        var req = app.Request(HttpMethod.Get, $"/rest/v1/rpc/{F("search")}?q=r&limit=1", app.Keys.AnonKey, app.Keys.ServiceRoleKey);
        req.Headers.Add("Prefer", "count=exact");
        var res = await app.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("""[{"id":2,"title":"bread"}]""", (await Body(res)).Replace(" ", ""));
        Assert.Equal("0-0/1", res.Content.Headers.GetValues("Content-Range").Single());
    }

    [Fact]
    public async Task Out_arguments_return_one_object()
    {
        var res = await Post("stats", "{}", app.Keys.ServiceRoleKey);
        var obj = await Json(res);
        Assert.Equal(3, obj.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Setof_scalar_and_arrays()
    {
        Assert.Equal("[1,2,3]", (await Body(await Get($"{F("series")}?n=3"))).Replace(" ", ""));
        Assert.Equal("6", await Body(await Post("sum_all", """{"nums":[1,2,3]}""")));
        Assert.Equal("6", await Body(await Get($"{F("sum_all")}?nums={{1,2,3}}")));
    }

    [Fact]
    public async Task Unnamed_jsonb_argument_receives_the_whole_body()
    {
        Assert.Equal("3", await Body(await Post("count_json", """[{"a":1},{"a":2},{"a":3}]""")));
    }

    [Fact]
    public async Task Function_sees_the_callers_claims()
    {
        Assert.Equal($"\"{Alice}\"", await Body(await Post("whoami", "{}", app.UserToken(Alice))));
        Assert.Equal("null", await Body(await Post("whoami", "{}")));
    }

    [Fact]
    public async Task Errors_are_mapped()
    {
        var unknown = await Post("add", """{"x":1}""");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("a integer, b integer", (await Json(unknown)).GetProperty("details").GetString());

        var missing = await app.Client.SendAsync(app.Request(HttpMethod.Post, "/rest/v1/rpc/no_such_fn", app.Keys.AnonKey));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var raised = await Post("fail", "{}");
        var error = await Json(raised);
        Assert.Equal(HttpStatusCode.BadRequest, raised.StatusCode);
        Assert.Equal("P0001", error.GetProperty("code").GetString());
        Assert.Equal("try again", error.GetProperty("hint").GetString());

        var badType = await Post("add", """{"a":"x","b":1}""");
        Assert.Equal("22P02", (await Json(badType)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task OpenApi_is_service_role_only_and_lists_tables_and_functions()
    {
        var anon = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/rest/v1/", app.Keys.AnonKey));
        Assert.Equal(HttpStatusCode.Forbidden, anon.StatusCode);

        var res = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/rest/v1/", app.Keys.ServiceRoleKey));
        var doc = await Json(res);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("3.0.3", doc.GetProperty("openapi").GetString());
        var paths = doc.GetProperty("paths");
        Assert.True(paths.TryGetProperty($"/{Items}", out var items));
        Assert.True(items.TryGetProperty("patch", out _));
        Assert.True(paths.GetProperty($"/rpc/{F("greet")}").TryGetProperty("get", out _));
        Assert.False(paths.GetProperty($"/rpc/{F("complete")}").TryGetProperty("get", out _));
    }
}
