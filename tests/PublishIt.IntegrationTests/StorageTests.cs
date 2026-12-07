using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PublishIt.Storage;
using PublishIt.Storage.Backend;

namespace PublishIt.IntegrationTests;

/// <summary>
/// /storage/v1 end to end with the disk backend. A private bucket where each user owns the folder named after
/// their id (the usual Supabase policy), and a public bucket that only accepts small images.
/// </summary>
[Collection(AppCollection.Name)]
public class StorageTests(PublishItAppFixture app) : IAsyncLifetime
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private readonly string _s = Guid.NewGuid().ToString("N")[..8];

    private string Priv => "priv-" + _s;
    private string Pub => "pub-" + _s;
    private string AsAlice => app.UserToken(Alice);
    private string AsBob => app.UserToken(Bob);
    private string AsService => app.Keys.ServiceRoleKey;

    public async Task InitializeAsync()
    {
        await app.ExecAdminAsync($"""
            INSERT INTO storage.buckets (id, name, public) VALUES ('{Priv}', '{Priv}', false);
            INSERT INTO storage.buckets (id, name, public, file_size_limit, allowed_mime_types)
              VALUES ('{Pub}', '{Pub}', true, 1024, ARRAY['image/*']);
            CREATE POLICY "own_{_s}" ON storage.objects FOR ALL TO authenticated
              USING (bucket_id = '{Priv}' AND (storage.foldername(name))[1] = auth.uid()::text)
              WITH CHECK (bucket_id = '{Priv}' AND (storage.foldername(name))[1] = auth.uid()::text);
            CREATE POLICY "pub_upload_{_s}" ON storage.objects FOR INSERT TO authenticated WITH CHECK (bucket_id = '{Pub}');
            """);
    }

    public Task DisposeAsync() => app.ExecAdminAsync($"""
        DROP POLICY "own_{_s}" ON storage.objects;
        DROP POLICY "pub_upload_{_s}" ON storage.objects;
        DELETE FROM storage.objects WHERE bucket_id IN ('{Priv}', '{Pub}');
        DELETE FROM storage.buckets WHERE id IN ('{Priv}', '{Pub}');
        """);

    // ---------- helpers ----------

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? bearer,
        HttpContent? content = null, Action<HttpRequestMessage>? configure = null, bool apiKey = true)
    {
        var req = app.Request(method, "/storage/v1/" + path, apiKey ? app.Keys.AnonKey : null, bearer);
        req.Content = content;
        configure?.Invoke(req);
        return await app.Client.SendAsync(req);
    }

    private Task<HttpResponseMessage> Upload(string bucket, string name, string text, string? bearer,
        string contentType = "text/plain", bool upsert = false, HttpMethod? method = null) =>
        Send(method ?? HttpMethod.Post, $"object/{bucket}/{name}", bearer,
            new StringContent(text, Encoding.UTF8, contentType),
            r => { if (upsert) r.Headers.Add("x-upsert", "true"); });

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Json(HttpResponseMessage res) =>
        JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

    private static async Task AssertStatus(HttpResponseMessage res, HttpStatusCode expected, string? code = null)
    {
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(expected == res.StatusCode, $"Expected {expected}, got {res.StatusCode}: {body}");
        if (code is not null) Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }

    private int FilesIn(string bucket)
    {
        var dir = Path.Combine(app.StoragePath, bucket);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length : 0;
    }

    // ---------- buckets ----------

    [Fact]
    public async Task Bucket_lifecycle_is_service_role_only()
    {
        var id = "tmp-" + _s;
        await AssertStatus(await Send(HttpMethod.Post, "bucket", AsAlice, JsonBody($$"""{"id":"{{id}}"}""")), HttpStatusCode.Forbidden, "PI-STORAGE-403");

        var created = await Send(HttpMethod.Post, "bucket", AsService,
            JsonBody($$"""{"id":"{{id}}","public":false,"file_size_limit":"2MB","allowed_mime_types":["image/*"]}"""));
        await AssertStatus(created, HttpStatusCode.Created);
        Assert.Equal(2 * 1024 * 1024, (await Json(created)).GetProperty("file_size_limit").GetInt64());

        await AssertStatus(await Send(HttpMethod.Post, "bucket", AsService, JsonBody($$"""{"id":"{{id}}"}""")), HttpStatusCode.Conflict);
        await AssertStatus(await Send(HttpMethod.Post, "bucket", AsService, JsonBody("""{"id":"list"}""")), HttpStatusCode.BadRequest);

        var updated = await Json(await Send(HttpMethod.Put, $"bucket/{id}", AsService, JsonBody("""{"public":true,"allowed_mime_types":null}""")));
        Assert.True(updated.GetProperty("public").GetBoolean());
        Assert.Equal(JsonValueKind.Null, updated.GetProperty("allowed_mime_types").ValueKind);
        Assert.Equal(2 * 1024 * 1024, updated.GetProperty("file_size_limit").GetInt64()); // untouched

        // Users see no buckets without a SELECT policy on storage.buckets; service_role sees all.
        Assert.Equal(0, (await Json(await Send(HttpMethod.Get, "bucket", AsAlice))).GetArrayLength());
        Assert.Contains((await Json(await Send(HttpMethod.Get, "bucket", AsService))).EnumerateArray(),
            b => b.GetProperty("id").GetString() == id);

        await app.ExecAdminAsync($"INSERT INTO storage.objects (bucket_id, name, version) VALUES ('{id}', 'x', 'none')");
        await AssertStatus(await Send(HttpMethod.Delete, $"bucket/{id}", AsService), HttpStatusCode.Conflict);
        var emptied = await Json(await Send(HttpMethod.Post, $"bucket/{id}/empty", AsService));
        Assert.Equal(1, emptied.GetProperty("deleted").GetInt32());
        await AssertStatus(await Send(HttpMethod.Delete, $"bucket/{id}", AsService), HttpStatusCode.OK);
        await AssertStatus(await Send(HttpMethod.Get, $"bucket/{id}", AsService), HttpStatusCode.NotFound);
    }

    // ---------- upload / download with RLS ----------

    [Fact]
    public async Task Owner_uploads_and_downloads_others_get_404()
    {
        var res = await Upload(Priv, $"{Alice}/notes.txt", "hello storage", AsAlice);
        await AssertStatus(res, HttpStatusCode.OK);
        Assert.Equal($"{Priv}/{Alice}/notes.txt", (await Json(res)).GetProperty("key").GetString());

        var download = await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/notes.txt", AsAlice);
        await AssertStatus(download, HttpStatusCode.OK);
        Assert.Equal("hello storage", await download.Content.ReadAsStringAsync());
        Assert.Equal("text/plain", download.Content.Headers.ContentType!.MediaType);
        Assert.NotNull(download.Headers.ETag);
        Assert.True(download.Headers.CacheControl!.Private);
        Assert.Contains("sandbox", download.Headers.GetValues("Content-Security-Policy").Single());

        await AssertStatus(await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/notes.txt", AsBob), HttpStatusCode.NotFound);
        await AssertStatus(await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/notes.txt", null), HttpStatusCode.NotFound);
        await AssertStatus(await Send(HttpMethod.Get, $"object/authenticated/{Priv}/{Alice}/notes.txt", AsService), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Upload_into_someone_elses_folder_is_refused_and_leaves_no_file()
    {
        await AssertStatus(await Upload(Priv, $"{Bob}/evil.txt", "x", AsAlice), HttpStatusCode.Forbidden, "42501");
        await AssertStatus(await Upload(Priv, $"{Alice}/anon.txt", "x", null), HttpStatusCode.Unauthorized, "42501");
        Assert.Equal(0, FilesIn(Priv));
    }

    [Fact]
    public async Task Duplicate_needs_upsert_and_replacing_deletes_old_bytes()
    {
        var name = $"{Alice}/v.txt";
        await AssertStatus(await Upload(Priv, name, "v1", AsAlice), HttpStatusCode.OK);
        await AssertStatus(await Upload(Priv, name, "v2", AsAlice), HttpStatusCode.Conflict, "PI-STORAGE-409");

        var upserted = await Upload(Priv, name, "v2", AsAlice, upsert: true);
        await AssertStatus(upserted, HttpStatusCode.OK);
        await AssertStatus(await Upload(Priv, name, "v3", AsAlice, method: HttpMethod.Put), HttpStatusCode.OK);
        await AssertStatus(await Upload(Priv, $"{Alice}/missing.txt", "x", AsAlice, method: HttpMethod.Put), HttpStatusCode.NotFound);

        Assert.Equal("v3", await (await Send(HttpMethod.Get, $"object/{Priv}/{name}", AsAlice)).Content.ReadAsStringAsync());
        Assert.Equal(1, FilesIn(Priv));
    }

    [Fact]
    public async Task Multipart_upload_uses_the_file_parts_content_type()
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent("no-cache"), "cache_control");
        var file = new ByteArrayContent("{\"a\":1}"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        form.Add(file, "file", "data.json");

        await AssertStatus(await Send(HttpMethod.Post, $"object/{Priv}/{Alice}/data.json", AsAlice, form), HttpStatusCode.OK);

        var info = await Json(await Send(HttpMethod.Get, $"object/info/{Priv}/{Alice}/data.json", AsAlice));
        var meta = info.GetProperty("metadata");
        Assert.Equal("application/json", meta.GetProperty("mimetype").GetString());
        Assert.Equal(7, meta.GetProperty("size").GetInt32());
        Assert.Equal("no-cache", meta.GetProperty("cache_control").GetString());
        Assert.Equal(Alice.ToString(), info.GetProperty("owner").GetString());
    }

    [Fact]
    public async Task Public_bucket_serves_without_api_key_and_enforces_type_and_size()
    {
        await AssertStatus(await Upload(Pub, "logo.png", "PNGDATA", AsAlice, "image/png"), HttpStatusCode.OK);
        await AssertStatus(await Upload(Pub, "notes.txt", "text", AsAlice, "text/plain"), HttpStatusCode.UnsupportedMediaType, "PI-STORAGE-415");
        await AssertStatus(await Upload(Pub, "big.png", new string('x', 2000), AsAlice, "image/png"), HttpStatusCode.RequestEntityTooLarge, "PI-STORAGE-413");
        Assert.Equal(1, FilesIn(Pub));

        var res = await Send(HttpMethod.Get, $"object/public/{Pub}/logo.png", null, apiKey: false);
        await AssertStatus(res, HttpStatusCode.OK);
        Assert.Equal("PNGDATA", await res.Content.ReadAsStringAsync());
        Assert.False(res.Headers.CacheControl!.Private);
        Assert.Equal(TimeSpan.FromHours(1), res.Headers.CacheControl.MaxAge);

        // The private bucket is not reachable through the public route.
        await Upload(Priv, $"{Alice}/secret.txt", "s", AsAlice);
        await AssertStatus(await Send(HttpMethod.Get, $"object/public/{Priv}/{Alice}/secret.txt", null, apiKey: false), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Range_and_conditional_requests()
    {
        await Upload(Priv, $"{Alice}/r.txt", "0123456789", AsAlice);

        var partial = await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/r.txt", AsAlice,
            configure: r => r.Headers.Range = new RangeHeaderValue(2, 5));
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("2345", await partial.Content.ReadAsStringAsync());

        var full = await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/r.txt", AsAlice);
        var notModified = await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/r.txt", AsAlice,
            configure: r => r.Headers.IfNoneMatch.Add(full.Headers.ETag!));
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);

        var download = await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/r.txt?download", AsAlice);
        Assert.Equal("r.txt", download.Content.Headers.ContentDisposition!.FileName);
    }

    // ---------- signed URLs ----------

    [Fact]
    public async Task Signed_urls_work_without_auth_until_they_expire()
    {
        await Upload(Priv, $"{Alice}/shared doc.txt", "shared", AsAlice);

        var signed = await Send(HttpMethod.Post, $"object/sign/{Priv}/{Alice}/shared doc.txt", AsAlice, JsonBody("""{"expires_in":60}"""));
        await AssertStatus(signed, HttpStatusCode.OK);
        var url = new Uri((await Json(signed)).GetProperty("signed_url").GetString()!);
        Assert.Contains("shared%20doc.txt", url.AbsoluteUri);

        var res = await app.Client.GetAsync(url.PathAndQuery);
        await AssertStatus(res, HttpStatusCode.OK);
        Assert.Equal("shared", await res.Content.ReadAsStringAsync());

        await AssertStatus(await app.Client.GetAsync(url.AbsolutePath + "?token=forged.token"), HttpStatusCode.Forbidden);
        var otherPath = url.PathAndQuery.Replace("shared%20doc.txt", "other.txt");
        await AssertStatus(await app.Client.GetAsync(otherPath), HttpStatusCode.Forbidden);

        // Bob cannot sign Alice's file: signing needs read access.
        await AssertStatus(await Send(HttpMethod.Post, $"object/sign/{Priv}/{Alice}/shared doc.txt", AsBob, JsonBody("""{"expires_in":60}""")), HttpStatusCode.NotFound);
        await AssertStatus(await Send(HttpMethod.Post, $"object/sign/{Priv}/{Alice}/shared doc.txt", AsAlice, JsonBody("""{"expires_in":0}""")), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Signed_url_token_is_not_an_api_token()
    {
        var token = app.Factory.Services.GetRequiredService<SignedUrls>().CreateToken(Priv, "x", 60);
        var res = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/rest/v1/anything", app.Keys.AnonKey, token));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // ---------- list / move / copy / delete ----------

    [Fact]
    public async Task List_shows_one_folder_level_under_rls()
    {
        foreach (var n in new[] { "a.txt", "docs/b.txt", "docs/c.txt", "docs/deep/d.txt" })
            await AssertStatus(await Upload(Priv, $"{Alice}/{n}", n, AsAlice), HttpStatusCode.OK);

        async Task<string[]> Names(string body, string bearer) =>
            (await Json(await Send(HttpMethod.Post, $"object/list/{Priv}", bearer, JsonBody(body))))
            .EnumerateArray().Select(e => e.GetProperty("name").GetString()!).ToArray();

        Assert.Equal(["a.txt", "docs"], await Names($$"""{"prefix":"{{Alice}}"}""", AsAlice));
        Assert.Equal(["b.txt", "c.txt", "deep"], await Names($$"""{"prefix":"{{Alice}}/docs/"}""", AsAlice));
        Assert.Equal(["deep", "c.txt", "b.txt"], await Names($$$"""{"prefix":"{{{Alice}}}/docs","sort_by":{"column":"name","order":"desc"}}""", AsAlice));
        Assert.Equal(["c.txt"], await Names($$"""{"prefix":"{{Alice}}/docs","search":"C."}""", AsAlice));
        Assert.Equal(["b.txt"], await Names($$"""{"prefix":"{{Alice}}/docs","limit":1}""", AsAlice));
        Assert.Empty(await Names($$"""{"prefix":"{{Alice}}"}""", AsBob));

        var folder = (await Json(await Send(HttpMethod.Post, $"object/list/{Priv}", AsAlice, JsonBody($$"""{"prefix":"{{Alice}}"}"""))))[1];
        Assert.Equal(JsonValueKind.Null, folder.GetProperty("id").ValueKind);
    }

    [Fact]
    public async Task Move_is_metadata_only_and_checked_by_rls()
    {
        await Upload(Priv, $"{Alice}/old.txt", "content", AsAlice);

        var move = JsonBody($$"""{"bucket_id":"{{Priv}}","source_key":"{{Alice}}/old.txt","destination_key":"{{Alice}}/new.txt"}""");
        await AssertStatus(await Send(HttpMethod.Post, "object/move", AsAlice, move), HttpStatusCode.OK);
        await AssertStatus(await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/old.txt", AsAlice), HttpStatusCode.NotFound);
        Assert.Equal("content", await (await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/new.txt", AsAlice)).Content.ReadAsStringAsync());

        var steal = JsonBody($$"""{"bucket_id":"{{Priv}}","source_key":"{{Alice}}/new.txt","destination_key":"{{Bob}}/new.txt"}""");
        await AssertStatus(await Send(HttpMethod.Post, "object/move", AsAlice, steal), HttpStatusCode.Forbidden, "42501");
        var missing = JsonBody($$"""{"bucket_id":"{{Priv}}","source_key":"{{Alice}}/nope.txt","destination_key":"{{Alice}}/x.txt"}""");
        await AssertStatus(await Send(HttpMethod.Post, "object/move", AsAlice, missing), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Copy_creates_an_independent_object()
    {
        await Upload(Priv, $"{Alice}/orig.txt", "original", AsAlice);
        var copy = JsonBody($$"""{"bucket_id":"{{Priv}}","source_key":"{{Alice}}/orig.txt","destination_key":"{{Alice}}/copy.txt"}""");
        await AssertStatus(await Send(HttpMethod.Post, "object/copy", AsAlice, copy), HttpStatusCode.OK);

        await AssertStatus(await Send(HttpMethod.Delete, $"object/{Priv}/{Alice}/orig.txt", AsAlice), HttpStatusCode.OK);
        Assert.Equal("original", await (await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/copy.txt", AsAlice)).Content.ReadAsStringAsync());
        Assert.Equal(1, FilesIn(Priv));

        var intoBob = JsonBody($$"""{"bucket_id":"{{Priv}}","source_key":"{{Alice}}/copy.txt","destination_key":"{{Bob}}/copy.txt"}""");
        await AssertStatus(await Send(HttpMethod.Post, "object/copy", AsAlice, intoBob), HttpStatusCode.Forbidden);
        Assert.Equal(1, FilesIn(Priv));
    }

    [Fact]
    public async Task Delete_many_only_deletes_what_rls_allows()
    {
        await Upload(Priv, $"{Alice}/1.txt", "1", AsAlice);
        await Upload(Priv, $"{Bob}/2.txt", "2", AsBob);

        var res = await Send(HttpMethod.Delete, $"object/{Priv}", AsAlice,
            JsonBody($$"""{"names":["{{Alice}}/1.txt","{{Bob}}/2.txt","{{Alice}}/missing.txt"]}"""));
        var deleted = await Json(res);

        await AssertStatus(res, HttpStatusCode.OK);
        Assert.Equal([$"{Alice}/1.txt"], deleted.EnumerateArray().Select(d => d.GetProperty("name").GetString()));
        Assert.Equal(1, FilesIn(Priv));
        await AssertStatus(await Send(HttpMethod.Delete, $"object/{Priv}/{Alice}/1.txt", AsAlice), HttpStatusCode.NotFound);
    }

    // ---------- housekeeping ----------

    [Fact]
    public async Task Orphan_cleanup_removes_only_unreferenced_files()
    {
        await Upload(Priv, $"{Alice}/keep.txt", "keep", AsAlice);
        var backend = app.Factory.Services.GetRequiredService<IStorageBackend>();
        var stray = ObjectNames.NewVersionKey(Priv);
        backend.OpenWrite(stray).Dispose();
        Assert.Equal(2, FilesIn(Priv));

        var deleted = await app.Factory.Services.GetRequiredService<OrphanCleanup>().RunOnceAsync(TimeSpan.FromSeconds(-1));

        Assert.True(deleted >= 1);
        Assert.Equal(1, FilesIn(Priv));
        Assert.Equal("keep", await (await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/keep.txt", AsAlice)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Path_helpers_match_supabase()
    {
        Assert.Equal(["a", "b"], await app.ScalarAdminAsync<string[]>("SELECT storage.foldername('a/b/c.png')"));
        Assert.Equal("c.png", await app.ScalarAdminAsync<string>("SELECT storage.filename('a/b/c.png')"));
        Assert.Equal("png", await app.ScalarAdminAsync<string>("SELECT storage.extension('a/b/c.PNG')"));
        Assert.Equal("", await app.ScalarAdminAsync<string>("SELECT storage.extension('README')"));
    }

    [Fact]
    public async Task Unknown_bucket_and_missing_api_key()
    {
        await AssertStatus(await Upload("nope-" + _s, "a.txt", "x", AsService), HttpStatusCode.NotFound, "PI-STORAGE-404");
        await AssertStatus(await Send(HttpMethod.Get, $"object/{Priv}/{Alice}/a.txt", null, apiKey: false), HttpStatusCode.Unauthorized, "PI-KEY-401");
    }
}
