using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using PublishIt.Studio;

namespace PublishIt.IntegrationTests;

/// <summary>
/// Studio login, the session → service_role bridge (meta + proxy), CSRF header, the Meta API and static files.
/// Each test uses its own HttpClient, so the Studio cookie never reaches other test classes.
/// </summary>
[Collection(AppCollection.Name)]
public class StudioTests(PublishItAppFixture app) : IAsyncLifetime
{
    private readonly string _s = Guid.NewGuid().ToString("N")[..8];
    private string T => "st_" + _s;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => app.ExecAdminAsync($"""
        DROP TABLE IF EXISTS public.{T}_child, public.{T}, public.{T}_renamed CASCADE;
        DROP TYPE IF EXISTS public.{T}_mood;
        DROP FUNCTION IF EXISTS public.{T}_fn(int);
        """);

    // ---------- helpers ----------

    private HttpClient NewClient() => app.Factory.CreateClient();

    private async Task<HttpClient> LoggedIn()
    {
        var c = NewClient();
        var res = await c.PostAsync("/studio/api/login", Json(new JsonObject
        {
            ["username"] = PublishItAppFixture.StudioUser, ["password"] = PublishItAppFixture.StudioPassword,
        }));
        await Expect(res, HttpStatusCode.OK);
        c.DefaultRequestHeaders.Add(StudioMiddleware.HeaderName, "1");
        return c;
    }

    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static async Task<JsonNode?> Expect(HttpResponseMessage res, HttpStatusCode status, string? code = null)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(status == res.StatusCode, $"Expected {status}, got {res.StatusCode}: {text}");
        var json = text.Length > 0 && text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[') ? JsonNode.Parse(text) : null;
        if (code is not null) Assert.Equal(code, json!["code"]!.GetValue<string>());
        return json;
    }

    private static Task<HttpResponseMessage> Send(HttpClient c, HttpMethod method, string path, JsonNode? body = null) =>
        c.SendAsync(new HttpRequestMessage(method, path) { Content = body is null ? null : Json(body) });

    // ---------- login & access ----------

    [Fact]
    public async Task Login_sets_a_strict_httponly_cookie_and_logout_clears_it()
    {
        var c = NewClient();
        await Expect(await c.PostAsync("/studio/api/login", Json(new JsonObject { ["username"] = "admin", ["password"] = "wrong" })),
            HttpStatusCode.Unauthorized, "PI-STUDIO-401");
        await Expect(await c.GetAsync("/studio/api/session"), HttpStatusCode.Unauthorized);

        var res = await c.PostAsync("/studio/api/login", Json(new JsonObject
        {
            ["username"] = PublishItAppFixture.StudioUser, ["password"] = PublishItAppFixture.StudioPassword,
        }));
        await Expect(res, HttpStatusCode.OK);
        var cookie = res.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith(StudioSessions.CookieName + "=", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);

        var session = await Expect(await c.GetAsync("/studio/api/session"), HttpStatusCode.OK);
        Assert.Equal("admin", session!["username"]!.GetValue<string>());

        await Expect(await c.PostAsync("/studio/api/logout", null), HttpStatusCode.NoContent);
        await Expect(await c.GetAsync("/studio/api/session"), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Meta_needs_a_studio_session_or_the_service_role_key()
    {
        var c = NewClient();
        await Expect(await c.GetAsync("/meta/v1/schemas"), HttpStatusCode.Unauthorized, "PI-KEY-401");
        await Expect(await c.SendAsync(app.Request(HttpMethod.Get, "/meta/v1/schemas", app.Keys.AnonKey)),
            HttpStatusCode.Forbidden, "PI-META-403");
        // A user token is not enough either.
        await Expect(await c.SendAsync(app.Request(HttpMethod.Get, "/meta/v1/schemas", app.Keys.AnonKey, app.UserToken(Guid.NewGuid()))),
            HttpStatusCode.Forbidden, "PI-META-403");

        var schemas = await Expect(await c.SendAsync(app.Request(HttpMethod.Get, "/meta/v1/schemas", app.Keys.ServiceRoleKey)), HttpStatusCode.OK);
        var names = schemas!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("public", names);
        Assert.True(schemas.AsArray().Single(s => s!["name"]!.GetValue<string>() == "auth")!["system"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Cookie_without_the_studio_header_is_refused()
    {
        var c = await LoggedIn();
        c.DefaultRequestHeaders.Remove(StudioMiddleware.HeaderName);
        await Expect(await c.GetAsync("/meta/v1/schemas"), HttpStatusCode.Forbidden, "PI-STUDIO-403");
        await Expect(await c.GetAsync("/studio/api/proxy/auth/v1/admin/users"), HttpStatusCode.Forbidden, "PI-STUDIO-403");
    }

    [Fact]
    public async Task Proxy_runs_public_apis_as_service_role_without_exposing_the_key()
    {
        await app.ExecAdminAsync($"""
            CREATE TABLE public.{T} (id int PRIMARY KEY, secret text);
            ALTER TABLE public.{T} ENABLE ROW LEVEL SECURITY;
            INSERT INTO public.{T} VALUES (1, 'only service_role sees this');
            NOTIFY pgrst, 'reload schema';
            """);

        await Expect(await NewClient().GetAsync("/studio/api/proxy/auth/v1/admin/users"), HttpStatusCode.Unauthorized, "PI-STUDIO-401");

        var c = await LoggedIn();
        await Expect(await c.GetAsync("/studio/api/proxy/auth/v1/admin/users"), HttpStatusCode.OK);
        await Expect(await c.GetAsync("/studio/api/proxy/system/v1/whoami"), HttpStatusCode.NotFound, "PI-STUDIO-404");

        // RLS on with no policy: only service_role (BYPASSRLS) can read the row. The schema cache reloads async.
        JsonNode? rows = null;
        for (var i = 0; i < 50; i++)
        {
            var res = await c.GetAsync($"/studio/api/proxy/rest/v1/{T}?select=secret");
            if (res.StatusCode == HttpStatusCode.OK) { rows = await Expect(res, HttpStatusCode.OK); break; }
            await Task.Delay(100);
        }
        Assert.Equal("only service_role sees this", rows!.AsArray().Single()!["secret"]!.GetValue<string>());

        // An Authorization header sent by the browser is dropped: the session decides, not a smuggled token.
        var req = new HttpRequestMessage(HttpMethod.Get, $"/studio/api/proxy/rest/v1/{T}?select=secret");
        req.Headers.Authorization = new("Bearer", app.UserToken(Guid.NewGuid()));
        Assert.Single((await Expect(await c.SendAsync(req), HttpStatusCode.OK))!.AsArray());
    }

    // ---------- tables & columns ----------

    [Fact]
    public async Task Table_and_column_ddl_round_trip()
    {
        var c = await LoggedIn();
        var created = await Expect(await Send(c, HttpMethod.Post, "/meta/v1/tables", new JsonObject
        {
            ["schema"] = "public",
            ["name"] = T,
            ["comment"] = "it's a test",
            ["realtime"] = true,
            ["columns"] = new JsonArray(
                new JsonObject { ["name"] = "id", ["type"] = "int8", ["identity"] = "always", ["primary_key"] = true },
                new JsonObject { ["name"] = "title", ["type"] = "text", ["nullable"] = false },
                new JsonObject { ["name"] = "owner", ["type"] = "uuid", ["default"] = "auth.uid()" },
                new JsonObject { ["name"] = "price", ["type"] = "numeric(10,2)" }),
        }), HttpStatusCode.Created);

        Assert.Equal(T, created!["name"]!.GetValue<string>());
        Assert.Equal("it's a test", created["comment"]!.GetValue<string>());
        Assert.True(created["realtime"]!.GetValue<bool>());
        Assert.True(created["rls_enabled"]!.GetValue<bool>()); // auto-enabled by the event trigger (D-007)
        Assert.Equal(["id"], created["primary_key"]!.AsArray().Select(x => x!.GetValue<string>()));
        var cols = created["columns"]!.AsArray();
        Assert.Equal("always", cols[0]!["identity"]!.GetValue<string>());
        Assert.False(cols[1]!["nullable"]!.GetValue<bool>());
        Assert.Equal("auth.uid()", cols[2]!["default"]!.GetValue<string>());
        Assert.Equal("numeric(10,2)", cols[3]!["type"]!.GetValue<string>());

        var patched = await Expect(await Send(c, HttpMethod.Patch, $"/meta/v1/tables/public/{T}", new JsonObject
        {
            ["rls_enabled"] = false, ["replica_identity"] = "full", ["realtime"] = false,
        }), HttpStatusCode.OK);
        Assert.False(patched!["rls_enabled"]!.GetValue<bool>());
        Assert.False(patched["realtime"]!.GetValue<bool>());
        Assert.Equal("full", patched["replica_identity"]!.GetValue<string>());

        var withDone = await Expect(await Send(c, HttpMethod.Post, $"/meta/v1/tables/public/{T}/columns", new JsonObject
        {
            ["name"] = "done", ["type"] = "boolean", ["default"] = "false", ["nullable"] = false,
        }), HttpStatusCode.Created);
        Assert.Equal("false", withDone!["columns"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "done")!["default"]!.GetValue<string>());

        var altered = await Expect(await Send(c, HttpMethod.Patch, $"/meta/v1/tables/public/{T}/columns/title", new JsonObject
        {
            ["name"] = "headline", ["type"] = "varchar(200)", ["nullable"] = true,
        }), HttpStatusCode.OK);
        var headline = altered!["columns"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "headline")!;
        Assert.Equal("character varying(200)", headline["type"]!.GetValue<string>());
        Assert.True(headline["nullable"]!.GetValue<bool>());

        await Expect(await Send(c, HttpMethod.Delete, $"/meta/v1/tables/public/{T}/columns/done"), HttpStatusCode.NoContent);

        // Strict type validation: no SQL can ride along in a type name.
        await Expect(await Send(c, HttpMethod.Post, $"/meta/v1/tables/public/{T}/columns", new JsonObject
        {
            ["name"] = "x", ["type"] = "text; DROP TABLE users",
        }), HttpStatusCode.BadRequest, "PI-META-400");

        // A Postgres error keeps its SQLSTATE: unknown type.
        await Expect(await Send(c, HttpMethod.Post, $"/meta/v1/tables/public/{T}/columns", new JsonObject
        {
            ["name"] = "x", ["type"] = "no_such_type",
        }), HttpStatusCode.BadRequest, "42704");

        var renamed = await Expect(await Send(c, HttpMethod.Patch, $"/meta/v1/tables/public/{T}", new JsonObject { ["name"] = T + "_renamed" }),
            HttpStatusCode.OK);
        Assert.Equal(T + "_renamed", renamed!["name"]!.GetValue<string>());

        await Expect(await Send(c, HttpMethod.Delete, $"/meta/v1/tables/public/{T}_renamed"), HttpStatusCode.NoContent);
        await Expect(await c.GetAsync($"/meta/v1/tables/public/{T}_renamed"), HttpStatusCode.NotFound, "PI-META-404");
    }

    [Fact]
    public async Task Tables_list_foreign_keys_and_names_needing_quotes()
    {
        var c = await LoggedIn();
        await Expect(await Send(c, HttpMethod.Post, "/meta/v1/tables", new JsonObject
        {
            ["name"] = T, ["columns"] = new JsonArray(new JsonObject { ["name"] = "id", ["type"] = "int4", ["primary_key"] = true }),
        }), HttpStatusCode.Created);
        var child = await Expect(await Send(c, HttpMethod.Post, "/meta/v1/tables", new JsonObject
        {
            ["name"] = T + "_child",
            ["columns"] = new JsonArray(
                new JsonObject { ["name"] = "Weird \"Name\"", ["type"] = "text" },
                new JsonObject { ["name"] = "parent_id", ["type"] = "int4", ["references"] = $"public.{T}(id)" }),
        }), HttpStatusCode.Created);

        Assert.Equal("Weird \"Name\"", child!["columns"]![0]!["name"]!.GetValue<string>());
        var fk = child["foreign_keys"]!.AsArray().Single()!;
        Assert.Equal(T, fk["ref_table"]!.GetValue<string>());
        Assert.Equal(["parent_id"], fk["columns"]!.AsArray().Select(x => x!.GetValue<string>()));

        var list = await Expect(await c.GetAsync("/meta/v1/tables?schema=public"), HttpStatusCode.OK);
        Assert.Contains(list!.AsArray(), t => t!["name"]!.GetValue<string>() == T + "_child");
    }

    // ---------- policies ----------

    [Fact]
    public async Task Policy_crud()
    {
        await app.ExecAdminAsync($"CREATE TABLE public.{T} (id int PRIMARY KEY, owner uuid)");
        var c = await LoggedIn();

        var created = await Expect(await Send(c, HttpMethod.Post, "/meta/v1/policies", new JsonObject
        {
            ["schema"] = "public", ["table"] = T, ["name"] = "Own rows", ["command"] = "select",
            ["roles"] = new JsonArray("authenticated"), ["using"] = "owner = auth.uid()",
        }), HttpStatusCode.Created);
        Assert.Equal("SELECT", created!["command"]!.GetValue<string>());
        Assert.True(created["permissive"]!.GetValue<bool>());
        Assert.Equal(["authenticated"], created["roles"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("auth.uid()", created["using"]!.GetValue<string>());

        await Expect(await Send(c, HttpMethod.Post, "/meta/v1/policies", new JsonObject
        {
            ["table"] = T, ["name"] = "bad", ["command"] = "INSERT", ["using"] = "true",
        }), HttpStatusCode.BadRequest, "PI-META-400");

        var updated = await Expect(await Send(c, HttpMethod.Patch, $"/meta/v1/policies/public/{T}/Own rows", new JsonObject
        {
            ["name"] = "Everyone", ["roles"] = new JsonArray("anon", "authenticated"), ["using"] = "true",
        }), HttpStatusCode.OK);
        Assert.Equal("Everyone", updated!["name"]!.GetValue<string>());
        Assert.Equal("true", updated["using"]!.GetValue<string>());

        var list = await Expect(await c.GetAsync($"/meta/v1/policies?schema=public&table={T}"), HttpStatusCode.OK);
        Assert.Single(list!.AsArray());

        await Expect(await Send(c, HttpMethod.Delete, $"/meta/v1/policies/public/{T}/Everyone"), HttpStatusCode.NoContent);
        Assert.Empty((await Expect(await c.GetAsync($"/meta/v1/policies?table={T}"), HttpStatusCode.OK))!.AsArray());
    }

    // ---------- functions, types, config ----------

    [Fact]
    public async Task Functions_types_and_config()
    {
        await app.ExecAdminAsync($"""
            CREATE TYPE public.{T}_mood AS ENUM ('happy', 'sad');
            CREATE FUNCTION public.{T}_fn(n int) RETURNS int LANGUAGE sql STABLE AS 'SELECT n * 2';
            """);
        var c = await LoggedIn();

        var fns = await Expect(await c.GetAsync("/meta/v1/functions?schema=public"), HttpStatusCode.OK);
        var fn = fns!.AsArray().Single(f => f!["name"]!.GetValue<string>() == T + "_fn")!;
        Assert.Equal("n integer", fn["arguments"]!.GetValue<string>());
        Assert.Equal("stable", fn["volatility"]!.GetValue<string>());
        Assert.Contains("CREATE OR REPLACE FUNCTION", fn["definition"]!.GetValue<string>());

        var types = await Expect(await c.GetAsync("/meta/v1/types"), HttpStatusCode.OK);
        var mood = types!["enums"]!.AsArray().Single(e => e!["name"]!.GetValue<string>() == T + "_mood")!;
        Assert.Equal(["happy", "sad"], mood["values"]!.AsArray().Select(x => x!.GetValue<string>()));

        var config = await Expect(await c.GetAsync("/meta/v1/config"), HttpStatusCode.OK);
        Assert.Equal(app.Keys.AnonKey, config!["anon_key"]!.GetValue<string>());
        Assert.Equal(app.Keys.ServiceRoleKey, config["service_role_key"]!.GetValue<string>());
        Assert.Equal("publishit_realtime", config["realtime"]!["publication"]!.GetValue<string>());
        Assert.Equal("admin", config["studio_user"]!.GetValue<string>());
    }

    // ---------- SQL editor ----------

    [Fact]
    public async Task Query_returns_text_results_with_limits()
    {
        var c = await LoggedIn();
        var res = await Expect(await Send(c, HttpMethod.Post, "/meta/v1/query", new JsonObject
        {
            ["query"] = "SELECT 1 AS a, 'x' AS b, NULL::text AS c, '{\"k\":1}'::jsonb AS d; SELECT generate_series(1, 1500) AS n;",
        }), HttpStatusCode.OK);

        var sets = res!["result_sets"]!.AsArray();
        Assert.Equal(2, sets.Count);
        Assert.Equal(["a", "b", "c", "d"], sets[0]!["columns"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
        Assert.Equal("integer", sets[0]!["columns"]![0]!["type"]!.GetValue<string>());
        var row = sets[0]!["rows"]![0]!.AsArray();
        Assert.Equal("1", row[0]!.GetValue<string>());
        Assert.Null(row[2]);
        Assert.Equal("{\"k\": 1}", row[3]!.GetValue<string>());

        Assert.Equal(1500, sets[1]!["row_count"]!.GetValue<int>());
        Assert.Equal(1000, sets[1]!["rows"]!.AsArray().Count);
        Assert.True(sets[1]!["truncated"]!.GetValue<bool>());

        var dml = await Expect(await Send(c, HttpMethod.Post, "/meta/v1/query", new JsonObject
        {
            ["query"] = $"CREATE TABLE public.{T} (x int); INSERT INTO public.{T} VALUES (1), (2), (3);",
        }), HttpStatusCode.OK);
        Assert.Empty(dml!["result_sets"]!.AsArray());
        Assert.Equal(3, dml["rows_affected"]!.GetValue<int>());

        var error = await Expect(await Send(c, HttpMethod.Post, "/meta/v1/query", new JsonObject { ["query"] = "SELEC 1" }),
            HttpStatusCode.BadRequest, "42601");
        Assert.Contains("syntax error", error!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Query_session_state_does_not_leak()
    {
        var c = await LoggedIn();
        await Expect(await Send(c, HttpMethod.Post, "/meta/v1/query", new JsonObject
        {
            ["query"] = "SET search_path = nothing_here; SET ROLE anon; BEGIN;",
        }), HttpStatusCode.OK);

        var res = await Expect(await Send(c, HttpMethod.Post, "/meta/v1/query", new JsonObject
        {
            ["query"] = "SELECT current_user, current_setting('search_path')",
        }), HttpStatusCode.OK);
        var row = res!["result_sets"]![0]!["rows"]![0]!.AsArray();
        Assert.NotEqual("anon", row[0]!.GetValue<string>());
        Assert.DoesNotContain("nothing_here", row[1]!.GetValue<string>());
    }

    [Fact]
    public async Task Snippet_crud()
    {
        var c = await LoggedIn();
        var created = await Expect(await Send(c, HttpMethod.Post, "/meta/v1/snippets", new JsonObject
        {
            ["name"] = "Count users " + _s, ["query"] = "select count(*) from auth.users",
        }), HttpStatusCode.Created);
        var id = created!["id"]!.GetValue<string>();

        var updated = await Expect(await Send(c, HttpMethod.Patch, $"/meta/v1/snippets/{id}", new JsonObject { ["query"] = "select 1" }),
            HttpStatusCode.OK);
        Assert.Equal("select 1", updated!["query"]!.GetValue<string>());
        Assert.Equal("Count users " + _s, updated["name"]!.GetValue<string>());

        var list = await Expect(await c.GetAsync("/meta/v1/snippets"), HttpStatusCode.OK);
        Assert.Contains(list!.AsArray(), s => s!["id"]!.GetValue<string>() == id);

        await Expect(await Send(c, HttpMethod.Delete, $"/meta/v1/snippets/{id}"), HttpStatusCode.NoContent);
        await Expect(await Send(c, HttpMethod.Delete, $"/meta/v1/snippets/{id}"), HttpStatusCode.NotFound, "PI-META-404");
        await Expect(await Send(c, HttpMethod.Post, "/meta/v1/snippets", new JsonObject { ["name"] = "" }),
            HttpStatusCode.BadRequest, "PI-META-400");
    }

    // ---------- static app ----------

    [Fact]
    public async Task Static_app_is_served_with_spa_fallback_and_security_headers()
    {
        var c = NewClient();
        var noRedirect = app.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var root = await noRedirect.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, root.StatusCode);
        Assert.Equal("/studio/", root.Headers.Location!.OriginalString);

        var index = await c.GetAsync("/studio/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Contains("<title>Studio</title>", await index.Content.ReadAsStringAsync());
        Assert.Contains("frame-ancestors 'none'", index.Headers.GetValues("Content-Security-Policy").Single());
        Assert.True(index.Headers.CacheControl!.NoCache);

        var deepLink = await c.GetAsync("/studio/tables/public/todos");
        Assert.Contains("<title>Studio</title>", await deepLink.Content.ReadAsStringAsync());

        var asset = await c.GetAsync("/studio/assets/app-abc123.js");
        Assert.Equal("console.log('studio')", await asset.Content.ReadAsStringAsync());
        Assert.Equal("text/javascript", asset.Content.Headers.ContentType!.MediaType);
        Assert.Contains("immutable", asset.Headers.CacheControl!.ToString());

        // Leaving the dist folder is impossible: the app shell comes back instead of the file.
        var traversal = await c.GetAsync("/studio/%2e%2e/secret.txt");
        Assert.DoesNotContain("must not be served", await traversal.Content.ReadAsStringAsync());
        var encoded = await c.GetAsync("/studio/..%2fsecret.txt");
        Assert.DoesNotContain("must not be served", await encoded.Content.ReadAsStringAsync());

        await Expect(await c.GetAsync("/studio/api/unknown"), HttpStatusCode.NotFound, "PI-STUDIO-404");
    }
}
