using System.Security.Cryptography;
using System.Text;
using PublishIt.Core.Configuration;
using PublishIt.Storage;
using PublishIt.Storage.Backend;

namespace PublishIt.UnitTests.Storage;

public class ObjectNamesTests
{
    [Theory]
    [InlineData("a.png")]
    [InlineData("user1/photos/cat.png")]
    [InlineData("ünïcødé/文件.txt")]
    [InlineData("with space/and+plus.txt")]
    [InlineData(".hidden/file")]
    public void Valid_names(string name) => Assert.Equal(name, ObjectNames.ValidateName(name));

    [Theory]
    [InlineData("")]
    [InlineData("/leading")]
    [InlineData("trailing/")]
    [InlineData("double//slash")]
    [InlineData("../escape")]
    [InlineData("a/./b")]
    [InlineData("back\\slash")]
    [InlineData("tab\there")]
    [InlineData("nul\0")]
    public void Invalid_names(string name)
    {
        var ex = Assert.Throws<StorageException>(() => ObjectNames.ValidateName(name));
        Assert.Equal(400, ex.Status);
    }

    [Fact]
    public void Names_longer_than_1024_utf8_bytes_are_rejected()
    {
        ObjectNames.ValidateName(new string('a', 1024));
        Assert.Throws<StorageException>(() => ObjectNames.ValidateName(new string('é', 513))); // 1026 bytes
    }

    [Theory]
    [InlineData("avatars")]
    [InlineData("my-bucket.v2_x")]
    public void Valid_bucket_ids(string id) => ObjectNames.ValidateBucketId(id);

    [Theory]
    [InlineData("Avatars")]
    [InlineData("-x")]
    [InlineData("has space")]
    [InlineData("list")]
    [InlineData("public")]
    public void Invalid_or_reserved_bucket_ids(string id) =>
        Assert.Throws<StorageException>(() => ObjectNames.ValidateBucketId(id));

    [Theory]
    [InlineData("image/png", null, true)]
    [InlineData("image/png", new[] { "image/png" }, true)]
    [InlineData("image/png", new[] { "image/*" }, true)]
    [InlineData("image/png", new[] { "IMAGE/PNG" }, true)]
    [InlineData("text/plain", new[] { "image/*" }, false)]
    [InlineData("imagex/png", new[] { "image/*" }, false)]
    public void Mime_allow_list(string mime, string[]? allowed, bool expected) =>
        Assert.Equal(expected, ObjectNames.IsMimeAllowed(mime, allowed));

    [Theory]
    [InlineData("Text/Plain; charset=utf-8", "text/plain")]
    [InlineData(null, "application/octet-stream")]
    [InlineData("", "application/octet-stream")]
    public void Mime_is_normalized(string? input, string expected) => Assert.Equal(expected, ObjectNames.NormalizeMime(input));

    [Fact]
    public void Version_keys_are_random_and_never_contain_the_name()
    {
        var a = ObjectNames.NewVersionKey("avatars");
        var b = ObjectNames.NewVersionKey("avatars");
        Assert.NotEqual(a, b);
        Assert.Matches("^avatars/[0-9a-f]{2}/[0-9a-f]{32}$", a);
    }
}

public class SignedUrlsTests
{
    private static readonly PublishItOptions Options = new() { JwtSecret = new string('s', 40), PublicUrl = "https://api.example.com/" };

    [Fact]
    public void Token_round_trips_for_the_same_object_only()
    {
        var urls = new SignedUrls(Options);
        var token = urls.CreateToken("docs", "a/b.pdf", 60);

        Assert.True(urls.Validate(token, "docs", "a/b.pdf"));
        Assert.False(urls.Validate(token, "docs", "a/c.pdf"));
        Assert.False(urls.Validate(token, "other", "a/b.pdf"));
    }

    [Fact]
    public void Expired_tampered_or_foreign_tokens_fail()
    {
        var time = new ManualClock(DateTimeOffset.UtcNow);
        var urls = new SignedUrls(Options, time);
        var token = urls.CreateToken("docs", "x", 60);

        time.Advance(TimeSpan.FromSeconds(61));
        Assert.False(urls.Validate(token, "docs", "x"));

        var fresh = urls.CreateToken("docs", "x", 60);
        var tampered = fresh[..^2] + (fresh[^2] == 'A' ? "B" : "A") + fresh[^1];
        Assert.False(urls.Validate(tampered, "docs", "x"));
        Assert.False(urls.Validate("garbage", "docs", "x"));
        Assert.False(urls.Validate("", "docs", "x"));

        var otherSecret = new SignedUrls(new PublishItOptions { JwtSecret = new string('t', 40) }, time);
        Assert.False(otherSecret.Validate(fresh, "docs", "x"));
    }

    [Fact]
    public void Url_encodes_each_path_segment()
    {
        var url = SignedUrls.BuildUrl(Options.PublicUrl, "docs", "my folder/ä+b.pdf", "t.k");
        Assert.Equal("https://api.example.com/storage/v1/object/sign/docs/my%20folder/%C3%A4%2Bb.pdf?token=t.k", url);
    }
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public sealed class DiskStorageBackendTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "publishit-test-" + Guid.NewGuid().ToString("N"));
    private readonly DiskStorageBackend _backend;

    public DiskStorageBackendTests() => _backend = new DiskStorageBackend(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Write_read_copy_delete()
    {
        var key = ObjectNames.NewVersionKey("b");
        await using (var w = _backend.OpenWrite(key))
            await w.WriteAsync("hello"u8.ToArray());

        await using (var r = _backend.OpenRead(key)!)
            Assert.Equal("hello", await new StreamReader(r).ReadToEndAsync());

        var copy = ObjectNames.NewVersionKey("b");
        await _backend.CopyAsync(key, copy);
        await _backend.DeleteAsync([key, ObjectNames.NewVersionKey("missing")]);

        Assert.Null(_backend.OpenRead(key));
        Assert.NotNull(_backend.OpenRead(copy));
    }

    [Fact]
    public void Keys_are_never_written_twice()
    {
        var key = ObjectNames.NewVersionKey("b");
        _backend.OpenWrite(key).Dispose();
        Assert.Throws<IOException>(() => _backend.OpenWrite(key));
    }

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("b/../../x")]
    [InlineData("b/aa/not-a-guid")]
    [InlineData("/abs/aa/0123456789abcdef0123456789abcdef")]
    public void Keys_that_are_not_version_keys_are_refused(string key)
    {
        Assert.Throws<ArgumentException>(() => _backend.OpenRead(key));
        Assert.Throws<ArgumentException>(() => _backend.OpenWrite(key));
    }

    [Fact]
    public async Task List_returns_only_old_enough_keys()
    {
        var key = ObjectNames.NewVersionKey("b");
        _backend.OpenWrite(key).Dispose();

        var none = await ToListAsync(_backend.ListKeysAsync(DateTimeOffset.UtcNow.AddMinutes(-5)));
        var all = await ToListAsync(_backend.ListKeysAsync(DateTimeOffset.UtcNow.AddMinutes(5)));

        Assert.Empty(none);
        Assert.Equal([key], all);
    }

    private static async Task<List<string>> ToListAsync(IAsyncEnumerable<string> items)
    {
        var list = new List<string>();
        await foreach (var i in items) list.Add(i);
        return list;
    }
}

public class UploadReaderTests
{
    [Fact]
    public async Task Copy_hashes_and_counts()
    {
        var data = Encoding.UTF8.GetBytes("some file content");
        var target = new MemoryStream();
        var written = await UploadReader.CopyAsync(new MemoryStream(data), target, 1000, CancellationToken.None);

        Assert.Equal(data.Length, written.Size);
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(data)), written.Md5Hex);
        Assert.Equal(data, target.ToArray());
    }

    [Fact]
    public async Task Copy_stops_at_the_limit_with_413()
    {
        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            UploadReader.CopyAsync(new MemoryStream(new byte[101]), new MemoryStream(), 100, CancellationToken.None));
        Assert.Equal(413, ex.Status);
    }

    [Theory]
    [InlineData("52428800", 52428800L)]
    [InlineData("50MB", 52428800L)]
    [InlineData("1 gb", 1073741824L)]
    [InlineData("10KB", 10240L)]
    public void Sizes_parse_with_suffixes(string text, long expected) =>
        Assert.Equal(expected, PublishItOptions.ParseSize("X", text));

    [Fact]
    public void Bad_size_throws() =>
        Assert.Throws<InvalidOperationException>(() => PublishItOptions.ParseSize("X", "lots"));
}
