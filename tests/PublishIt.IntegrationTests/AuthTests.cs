using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.Tokens;

namespace PublishIt.IntegrationTests;

/// <summary>Auth end to end (docs/06-auth.md): signup → confirm → login → refresh → logout, recovery, admin.</summary>
[Collection(AppCollection.Name)]
public class AuthTests(PublishItAppFixture app)
{
    private const string Password = "correct-horse-battery";

    // ---------- helpers ----------

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private async Task<HttpResponseMessage> Post(string path, object? body, string? bearer = null,
        string? apiKey = null, HttpClient? client = null)
    {
        var req = app.Request(HttpMethod.Post, path, apiKey ?? app.Keys.AnonKey, bearer);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await (client ?? app.Client).SendAsync(req);
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null,
        string? bearer = null, string? apiKey = null)
    {
        var req = app.Request(method, path, apiKey ?? app.Keys.AnonKey, bearer);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await app.Client.SendAsync(req);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text.Length == 0 ? "{}" : text).RootElement;
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {body}");
        return JsonDocument.Parse(body.Length == 0 ? "{}" : body).RootElement;
    }

    private Task<HttpResponseMessage> Login(string email, string password = Password, HttpClient? client = null) =>
        Post("/auth/v1/token?grant_type=password", new { email, password }, client: client);

    private Task<HttpResponseMessage> Refresh(string refreshToken, HttpClient? client = null) =>
        Post("/auth/v1/token?grant_type=refresh_token", new { refresh_token = refreshToken }, client: client);

    /// <summary>Creates a confirmed user through the admin API and returns (email, session JSON).</summary>
    private async Task<(string Email, JsonElement Session)> ConfirmedUserWithSession(object? userMetadata = null)
    {
        var email = NewEmail();
        await Ok(await Post("/auth/v1/admin/users",
            new { email, password = Password, email_confirm = true, user_metadata = userMetadata },
            apiKey: app.Keys.ServiceRoleKey));
        return (email, await Ok(await Login(email)));
    }

    private static string Access(JsonElement session) => session.GetProperty("access_token").GetString()!;
    private static string RefreshOf(JsonElement session) => session.GetProperty("refresh_token").GetString()!;

    private HttpClient NoRedirectClient(WebApplicationFactory<Program>? factory = null) =>
        (factory ?? app.Factory).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static System.Collections.Specialized.NameValueCollection FragmentOf(HttpResponseMessage res)
    {
        var location = res.Headers.Location!.ToString();
        return HttpUtility.ParseQueryString(location[(location.IndexOf('#') + 1)..]);
    }

    private static JsonElement JwtPayload(string jwt) =>
        JsonDocument.Parse(Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(jwt.Split('.')[1]))).RootElement;

    // ---------- settings ----------

    [Fact]
    public async Task Settings_are_public_with_anon_key()
    {
        var s = await Ok(await Send(HttpMethod.Get, "/auth/v1/settings"));

        Assert.True(s.GetProperty("signup_enabled").GetBoolean());
        Assert.False(s.GetProperty("autoconfirm").GetBoolean());
    }

    // ---------- signup & confirmation ----------

    [Fact]
    public async Task Signup_sends_confirmation_and_verify_link_signs_in()
    {
        var email = NewEmail();
        var signup = await Ok(await Post("/auth/v1/signup?redirect_to=" + Uri.EscapeDataString(PublishItAppFixture.SiteUrl + "/welcome"),
            new { email, password = Password, data = new { name = "Ana" } }));
        Assert.True(signup.GetProperty("confirmation_required").GetBoolean());

        // Not confirmed yet → can't log in.
        var early = await Login(email);
        Assert.Equal(HttpStatusCode.Forbidden, early.StatusCode);
        Assert.Equal("Email not confirmed", (await Json(early)).GetProperty("message").GetString());

        // Open the link from the email, like a browser would (no apikey).
        var mail = app.Emails.LastTo(email);
        Assert.Equal("Confirm your email", mail.Subject);
        var link = CapturingEmailSender.Link(mail);
        using var browser = NoRedirectClient();
        var res = await browser.GetAsync(link.PathAndQuery);

        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
        Assert.StartsWith(PublishItAppFixture.SiteUrl + "/welcome#", res.Headers.Location!.ToString());
        var fragment = FragmentOf(res);
        Assert.Equal("signup", fragment["type"]);
        var accessToken = fragment["access_token"]!;

        // The token works against the database as that user.
        var user = await Ok(await Send(HttpMethod.Get, "/auth/v1/user", bearer: accessToken));
        Assert.Equal(email, user.GetProperty("email").GetString());
        Assert.Equal("Ana", user.GetProperty("user_metadata").GetProperty("name").GetString());
        Assert.NotEqual(JsonValueKind.Null, user.GetProperty("email_confirmed_at").ValueKind);

        var who = await Ok(await Send(HttpMethod.Get, "/system/v1/whoami", bearer: accessToken));
        Assert.Equal("authenticated", who.GetProperty("dbRole").GetString());
        Assert.Equal(user.GetProperty("id").GetString(), who.GetProperty("authUid").GetString());

        // Now the password login works too.
        await Ok(await Login(email));
    }

    [Fact]
    public async Task Verify_link_is_single_use_and_bad_tokens_redirect_with_error()
    {
        var email = NewEmail();
        await Ok(await Post("/auth/v1/signup", new { email, password = Password }));
        var link = CapturingEmailSender.Link(app.Emails.LastTo(email));
        using var browser = NoRedirectClient();

        Assert.Null(FragmentOf(await browser.GetAsync(link.PathAndQuery))["error"]);

        var second = FragmentOf(await browser.GetAsync(link.PathAndQuery));
        Assert.Equal("access_denied", second["error"]);
        Assert.Equal("PI-AUTH-401", second["error_code"]);

        var post = await Post("/auth/v1/verify", new { token = "nope", type = "signup" });
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
    }

    [Fact]
    public async Task Disallowed_redirect_falls_back_to_site_url()
    {
        var email = NewEmail();
        await Ok(await Post("/auth/v1/signup?redirect_to=" + Uri.EscapeDataString("https://evil.example/steal"),
            new { email, password = Password }));
        var link = CapturingEmailSender.Link(app.Emails.LastTo(email));
        Assert.DoesNotContain("evil", link.ToString());

        using var browser = NoRedirectClient();
        var res = await browser.GetAsync(link.PathAndQuery + "&redirect_to=" + Uri.EscapeDataString("https://evil.example"));
        var location = res.Headers.Location!;
        Assert.Equal("app.test", location.Host);       // fell back to the site URL
        Assert.Equal("/", location.AbsolutePath);
    }

    [Fact]
    public async Task Signup_with_existing_email_looks_identical_and_resends_if_unconfirmed()
    {
        var email = NewEmail();
        var first = await Ok(await Post("/auth/v1/signup", new { email, password = Password }));
        var second = await Ok(await Post("/auth/v1/signup", new { email, password = "another-password" }));

        Assert.Equal(first.GetRawText(), second.GetRawText());
        Assert.Equal(2, app.Emails.To(email).Count);
        // Only the newest link works.
        var tokens = app.Emails.To(email).Select(CapturingEmailSender.Token).ToList();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Post("/auth/v1/verify", new { token = tokens[0], type = "signup" })).StatusCode);
        await Ok(await Post("/auth/v1/verify", new { token = tokens[1], type = "signup" }));
    }

    [Theory]
    [InlineData("not-an-email", Password, 400)]
    [InlineData("valid@example.com", "short", 422)]
    public async Task Signup_validates_input(string email, string password, int status)
    {
        var res = await Post("/auth/v1/signup", new { email, password });
        Assert.Equal(status, (int)res.StatusCode);
    }

    [Fact]
    public async Task Signup_rejects_non_object_metadata_and_bad_json()
    {
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Post("/auth/v1/signup", new { email = NewEmail(), password = Password, data = new[] { 1 } })).StatusCode);

        var req = app.Request(HttpMethod.Post, "/auth/v1/signup", app.Keys.AnonKey);
        req.Content = new StringContent("{not json", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Client.SendAsync(req)).StatusCode);
    }

    // ---------- login ----------

    [Fact]
    public async Task Wrong_password_and_unknown_email_get_the_same_answer()
    {
        var (email, _) = await ConfirmedUserWithSession();

        var wrong = await Login(email, "wrong-password");
        var unknown = await Login(NewEmail());

        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal((await Json(wrong)).GetRawText(), (await Json(unknown)).GetRawText());
    }

    [Fact]
    public async Task Login_is_case_insensitive_on_email()
    {
        var (email, _) = await ConfirmedUserWithSession();
        await Ok(await Login(email.ToUpperInvariant()));
    }

    [Fact]
    public async Task Access_token_has_documented_claims()
    {
        var (email, session) = await ConfirmedUserWithSession(new { theme = "dark" });
        var claims = JwtPayload(Access(session));

        Assert.Equal("authenticated", claims.GetProperty("role").GetString());
        Assert.Equal("authenticated", claims.GetProperty("aud").GetString());
        Assert.Equal(email, claims.GetProperty("email").GetString());
        Assert.Equal("dark", claims.GetProperty("user_metadata").GetProperty("theme").GetString());
        Assert.Equal("email", claims.GetProperty("app_metadata").GetProperty("provider").GetString());
        Assert.True(Guid.TryParse(claims.GetProperty("session_id").GetString(), out _));
    }

    [Fact]
    public async Task Unknown_grant_type_is_400()
    {
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Post("/auth/v1/token?grant_type=magic", new { })).StatusCode);
    }

    // ---------- refresh ----------

    [Fact]
    public async Task Refresh_rotates_and_reuse_revokes_the_session()
    {
        var (_, session) = await ConfirmedUserWithSession();
        var rt1 = RefreshOf(session);

        var second = await Ok(await Refresh(rt1));
        var rt2 = RefreshOf(second);
        Assert.NotEqual(rt1, rt2);
        Assert.Equal(JwtPayload(Access(session)).GetProperty("session_id").GetString(),
            JwtPayload(Access(second)).GetProperty("session_id").GetString());

        // rt1 again (grace is 0 in tests) → theft assumed → whole session revoked.
        var reuse = await Refresh(rt1);
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
        Assert.Equal("Refresh token already used", (await Json(reuse)).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(rt2)).StatusCode);
    }

    [Fact]
    public async Task Refresh_reuse_within_grace_period_is_allowed()
    {
        await using var factory = app.Factory.WithWebHostBuilder(b =>
            b.UseSetting("PUBLISHIT_AUTH_REFRESH_REUSE_GRACE_SECONDS", "60"));
        using var client = factory.CreateClient();
        var (_, session) = await ConfirmedUserWithSession();
        var rt1 = RefreshOf(session);

        await Ok(await Refresh(rt1, client));
        var again = await Ok(await Refresh(rt1, client)); // e.g. a second browser tab
        await Ok(await Refresh(RefreshOf(again), client));
    }

    [Fact]
    public async Task Invalid_refresh_token_is_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh("not-a-token")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Post("/auth/v1/token?grant_type=refresh_token", new { })).StatusCode);
    }

    // ---------- logout ----------

    [Fact]
    public async Task Logout_local_ends_only_the_current_session()
    {
        var (email, s1) = await ConfirmedUserWithSession();
        var s2 = await Ok(await Login(email));

        var res = await Post("/auth/v1/logout", null, bearer: Access(s1));
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(RefreshOf(s1))).StatusCode);
        await Ok(await Refresh(RefreshOf(s2)));
    }

    [Fact]
    public async Task Logout_global_ends_all_sessions()
    {
        var (email, s1) = await ConfirmedUserWithSession();
        var s2 = await Ok(await Login(email));

        await Post("/auth/v1/logout?scope=global", null, bearer: Access(s1));

        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(RefreshOf(s1))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(RefreshOf(s2))).StatusCode);
    }

    [Fact]
    public async Task User_endpoints_require_a_user_token()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/auth/v1/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/auth/v1/user")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Send(HttpMethod.Get, "/auth/v1/user", apiKey: app.Keys.ServiceRoleKey)).StatusCode);
    }

    // ---------- update user ----------

    [Fact]
    public async Task Update_metadata_merges()
    {
        var (_, session) = await ConfirmedUserWithSession(new { theme = "dark", lang = "en" });

        var user = await Ok(await Send(HttpMethod.Put, "/auth/v1/user", new { data = new { lang = "mk" } },
            bearer: Access(session)));

        Assert.Equal("dark", user.GetProperty("user_metadata").GetProperty("theme").GetString());
        Assert.Equal("mk", user.GetProperty("user_metadata").GetProperty("lang").GetString());
    }

    [Fact]
    public async Task Password_change_signs_out_other_sessions_but_keeps_this_one()
    {
        var (email, current) = await ConfirmedUserWithSession();
        var other = await Ok(await Login(email));

        await Ok(await Send(HttpMethod.Put, "/auth/v1/user", new { password = "brand-new-password" },
            bearer: Access(current)));

        Assert.Equal(HttpStatusCode.BadRequest, (await Login(email)).StatusCode);
        await Ok(await Login(email, "brand-new-password"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(RefreshOf(other))).StatusCode);
        await Ok(await Refresh(RefreshOf(current)));
    }

    [Fact]
    public async Task Email_change_needs_confirmation_from_the_new_address()
    {
        var (email, session) = await ConfirmedUserWithSession();
        var newEmail = NewEmail();

        var pending = await Ok(await Send(HttpMethod.Put, "/auth/v1/user", new { email = newEmail },
            bearer: Access(session)));
        Assert.Equal(email, pending.GetProperty("email").GetString());
        Assert.Equal(newEmail, pending.GetProperty("new_email").GetString());

        var token = CapturingEmailSender.Token(app.Emails.LastTo(newEmail));
        var verified = await Ok(await Post("/auth/v1/verify", new { token, type = "email_change" }));

        Assert.Equal(newEmail, verified.GetProperty("user").GetProperty("email").GetString());
        await Ok(await Login(newEmail));
        Assert.Equal(HttpStatusCode.BadRequest, (await Login(email)).StatusCode);
    }

    [Fact]
    public async Task Email_change_to_taken_address_is_409()
    {
        var (taken, _) = await ConfirmedUserWithSession();
        var (_, session) = await ConfirmedUserWithSession();

        var res = await Send(HttpMethod.Put, "/auth/v1/user", new { email = taken }, bearer: Access(session));
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    // ---------- recovery ----------

    [Fact]
    public async Task Recovery_link_signs_in_and_allows_password_reset()
    {
        var (email, _) = await ConfirmedUserWithSession();

        await Ok(await Post("/auth/v1/recover", new { email }));
        var mail = app.Emails.LastTo(email);
        Assert.Equal("Reset your password", mail.Subject);

        var session = await Ok(await Post("/auth/v1/verify",
            new { token = CapturingEmailSender.Token(mail), type = "recovery" }));
        await Ok(await Send(HttpMethod.Put, "/auth/v1/user", new { password = "recovered-password" },
            bearer: Access(session)));

        await Ok(await Login(email, "recovered-password"));
    }

    [Fact]
    public async Task Recovery_for_unknown_email_looks_successful_and_sends_nothing()
    {
        var email = NewEmail();
        var res = await Ok(await Post("/auth/v1/recover", new { email }));

        Assert.Equal("{}", res.GetRawText());
        Assert.Empty(app.Emails.To(email));
    }

    // ---------- admin ----------

    [Fact]
    public async Task Admin_endpoints_require_service_role()
    {
        var (_, session) = await ConfirmedUserWithSession();

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/auth/v1/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(HttpMethod.Get, "/auth/v1/admin/users", bearer: Access(session))).StatusCode);
    }

    [Fact]
    public async Task Admin_can_list_get_update_ban_and_delete_users()
    {
        var service = app.Keys.ServiceRoleKey;
        var email = NewEmail();
        var created = await Ok(await Post("/auth/v1/admin/users",
            new { email, password = Password, email_confirm = true, app_metadata = new { plan = "pro" } },
            apiKey: service));
        var id = created.GetProperty("id").GetString();
        Assert.Equal("pro", created.GetProperty("app_metadata").GetProperty("plan").GetString());
        Assert.Equal("email", created.GetProperty("app_metadata").GetProperty("provider").GetString());

        var list = await Ok(await Send(HttpMethod.Get, "/auth/v1/admin/users?per_page=1000", apiKey: service));
        Assert.Contains(list.GetProperty("users").EnumerateArray(), u => u.GetProperty("id").GetString() == id);

        var fetched = await Ok(await Send(HttpMethod.Get, $"/auth/v1/admin/users/{id}", apiKey: service));
        Assert.Equal(email, fetched.GetProperty("email").GetString());

        // app_metadata ends up in the JWT, where RLS policies can read it via auth.jwt().
        var session = await Ok(await Login(email));
        Assert.Equal("pro", JwtPayload(Access(session)).GetProperty("app_metadata").GetProperty("plan").GetString());

        // Ban: login refused and existing sessions revoked.
        await Ok(await Send(HttpMethod.Put, $"/auth/v1/admin/users/{id}", new { ban_duration = "24h" }, apiKey: service));
        var banned = await Login(email);
        Assert.Equal(HttpStatusCode.Forbidden, banned.StatusCode);
        Assert.Equal("PI-AUTH-423", (await Json(banned)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(RefreshOf(session))).StatusCode);

        await Ok(await Send(HttpMethod.Put, $"/auth/v1/admin/users/{id}", new { ban_duration = "none" }, apiKey: service));
        var again = await Ok(await Login(email));

        var deleted = await Send(HttpMethod.Delete, $"/auth/v1/admin/users/{id}", apiKey: service);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Send(HttpMethod.Get, $"/auth/v1/admin/users/{id}", apiKey: service)).StatusCode);
        // The still-valid access token of a deleted user no longer resolves to a user.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Send(HttpMethod.Get, "/auth/v1/user", bearer: Access(again))).StatusCode);
    }

    [Fact]
    public async Task Admin_create_with_existing_email_is_409()
    {
        var (email, _) = await ConfirmedUserWithSession();
        var res = await Post("/auth/v1/admin/users", new { email, password = Password },
            apiKey: app.Keys.ServiceRoleKey);
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    // ---------- autoconfirm & rate limiting (separate hosts with other settings) ----------

    [Fact]
    public async Task Autoconfirm_signup_returns_a_session_and_duplicates_are_409()
    {
        await using var factory = app.Factory.WithWebHostBuilder(b => b.UseSetting("PUBLISHIT_AUTH_AUTOCONFIRM", "true"));
        using var client = factory.CreateClient();
        var email = NewEmail();

        var session = await Ok(await Post("/auth/v1/signup", new { email, password = Password }, client: client));
        Assert.False(string.IsNullOrEmpty(Access(session)));
        Assert.Empty(app.Emails.To(email));

        var dup = await Post("/auth/v1/signup", new { email, password = Password }, client: client);
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        Assert.Equal("PI-AUTH-409", (await Json(dup)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Token_endpoint_is_rate_limited()
    {
        await using var factory = app.Factory.WithWebHostBuilder(b =>
            b.UseSetting("PUBLISHIT_AUTH_RATE_LIMIT_PER_MINUTE", "3"));
        using var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            statuses.Add((await Login(NewEmail(), client: client)).StatusCode);

        Assert.Equal([HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest,
            HttpStatusCode.TooManyRequests], statuses);
    }

    [Fact]
    public async Task Auth_tables_are_not_reachable_through_rest()
    {
        var res = await Send(HttpMethod.Get, "/rest/v1/users", apiKey: app.Keys.ServiceRoleKey);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }
}
