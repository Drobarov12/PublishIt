using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace PublishIt.IntegrationTests;

[Collection(AppCollection.Name)]
public class PipelineTests(PublishItAppFixture app)
{
    private const string WhoAmI = "/system/v1/whoami";

    private sealed record WhoAmIResponse(string Role, string DbRole, string? AuthUid, string? AuthRole, string? Email);
    private sealed record ErrorResponse(string Code, string Message, string? Details, string? Hint);

    private async Task<(HttpStatusCode Status, string Body)> Send(string? apiKey, string? bearer = null)
    {
        var res = await app.Client.SendAsync(app.Request(HttpMethod.Get, WhoAmI, apiKey, bearer));
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private static T Parse<T>(string body) =>
        JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public async Task Missing_api_key_is_401()
    {
        var (status, body) = await Send(apiKey: null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("PI-KEY-401", Parse<ErrorResponse>(body).Code);
    }

    [Fact]
    public async Task Unknown_api_key_is_401()
    {
        var (status, _) = await Send(apiKey: "not-a-key");
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Anon_key_runs_as_anon()
    {
        var (status, body) = await Send(app.Keys.AnonKey);
        var who = Parse<WhoAmIResponse>(body);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("anon", who.Role);
        Assert.Equal("anon", who.DbRole);
        Assert.Null(who.AuthUid);
    }

    [Fact]
    public async Task Service_key_runs_as_service_role()
    {
        var (status, body) = await Send(app.Keys.ServiceRoleKey);
        var who = Parse<WhoAmIResponse>(body);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("service_role", who.DbRole);
    }

    [Fact]
    public async Task User_token_runs_as_authenticated_with_auth_uid()
    {
        var userId = Guid.NewGuid();

        var (status, body) = await Send(app.Keys.AnonKey, app.UserToken(userId, "ana@example.com"));
        var who = Parse<WhoAmIResponse>(body);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("authenticated", who.DbRole);
        Assert.Equal(userId.ToString(), who.AuthUid);
        Assert.Equal("authenticated", who.AuthRole);
        Assert.Equal("ana@example.com", who.Email);
    }

    [Fact]
    public async Task Expired_user_token_is_401()
    {
        var token = app.UserToken(Guid.NewGuid(), lifetime: TimeSpan.FromMinutes(-5));

        var (status, body) = await Send(app.Keys.AnonKey, token);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("JWT expired", Parse<ErrorResponse>(body).Message);
    }

    [Fact]
    public async Task User_token_signed_with_another_secret_is_401()
    {
        var foreign = new PublishIt.Core.Security.JwtService("some-other-secret-some-other-secret-012345");
        var token = foreign.CreateToken(new Dictionary<string, object>
        {
            ["sub"] = Guid.NewGuid().ToString(),
            ["role"] = "service_role",
            ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        });

        var (status, _) = await Send(app.Keys.AnonKey, token);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Token_with_non_api_role_is_403()
    {
        var token = app.Jwt.CreateToken(new Dictionary<string, object>
        {
            ["role"] = "postgres",
            ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        });

        var (status, _) = await Send(app.Keys.AnonKey, token);

        Assert.Equal(HttpStatusCode.Forbidden, status);
    }

    [Fact]
    public async Task Non_bearer_authorization_is_401()
    {
        var req = app.Request(HttpMethod.Get, WhoAmI, app.Keys.AnonKey);
        req.Headers.TryAddWithoutValidation("Authorization", "Basic abc");

        var res = await app.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Api_key_in_query_string_is_accepted()
    {
        var res = await app.Client.GetAsync($"{WhoAmI}?apikey={app.Keys.AnonKey}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Health_does_not_need_an_api_key()
    {
        var res = await app.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Cors_preflight_is_answered_without_api_key()
    {
        var req = new HttpRequestMessage(HttpMethod.Options, WhoAmI);
        req.Headers.Add("Origin", "http://example.com");
        req.Headers.Add("Access-Control-Request-Method", "GET");
        req.Headers.Add("Access-Control-Request-Headers", "apikey,authorization");

        var res = await app.Client.SendAsync(req);

        Assert.True(res.IsSuccessStatusCode, $"Preflight returned {(int)res.StatusCode}");
        Assert.True(res.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Concurrent_requests_with_different_roles_never_mix()
    {
        var users = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToList();

        var tasks = users.SelectMany(u => new[]
        {
            Send(app.Keys.AnonKey, app.UserToken(u)).ContinueWith(t => (Expected: u.ToString(), t.Result)),
            Send(app.Keys.AnonKey).ContinueWith(t => (Expected: (string?)null, t.Result))!,
        });
        var results = await Task.WhenAll(tasks);

        foreach (var (expected, (status, body)) in results)
        {
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(expected, Parse<WhoAmIResponse>(body).AuthUid);
        }
    }
}
