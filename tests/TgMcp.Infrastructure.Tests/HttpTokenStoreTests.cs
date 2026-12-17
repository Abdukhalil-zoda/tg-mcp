using System.Buffers.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TgMcp.Server.Cli;
using TgMcp.Server.Http;

namespace TgMcp.Infrastructure.Tests;

public sealed class HttpTokenStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2030, 1, 15, 12, 0, 0, TimeSpan.Zero));

    public void Dispose() => _dir.Dispose();

    private string FilePath => Path.Combine(_dir.Path, "sub", "http-tokens.json");

    private HttpTokenStore Store() => new(FilePath, _time);

    [Fact]
    public void Add_returns_a_32_byte_base64url_token_and_stores_only_its_hash()
    {
        var token = Store().Add("laptop");
        Assert.Equal(43, token.Length);
        Assert.Equal(32, Base64Url.DecodeFromChars(token).Length);
        Assert.DoesNotContain('=', token);

        var text = File.ReadAllText(FilePath);
        Assert.DoesNotContain(token, text, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(text);
        var entry = Assert.Single(doc.RootElement.GetProperty("tokens").EnumerateArray());
        Assert.Equal("laptop", entry.GetProperty("name").GetString());
        Assert.Equal(HttpTokenStore.Hash(token), entry.GetProperty("sha256").GetString());
        Assert.Equal(_time.GetUtcNow(), entry.GetProperty("created_at").GetDateTimeOffset());
        Assert.Equal(3, entry.EnumerateObject().Count());
    }

    [Fact]
    public void Tokens_are_random()
    {
        var s = Store();
        Assert.NotEqual(s.Add("a"), s.Add("b"));
    }

    [Fact]
    public void File_mode_is_0600_and_no_temp_files_remain()
    {
        var s = Store();
        s.Add("a");
        s.Add("b");
        s.Revoke("a");
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(FilePath)!), f => f.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void List_and_revoke()
    {
        var s = Store();
        s.Add("a");
        _time.Advance(TimeSpan.FromMinutes(5));
        s.Add("b");
        Assert.Equal(["a", "b"], s.Load().Select(t => t.Name));
        Assert.True(s.Revoke("a"));
        Assert.False(s.Revoke("a"));
        Assert.Equal("b", Assert.Single(s.Load()).Name);
    }

    [Fact]
    public void Duplicate_and_invalid_names_are_refused()
    {
        var s = Store();
        s.Add("a");
        Assert.Throws<InvalidOperationException>(() => s.Add("a"));
        Assert.Throws<ArgumentException>(() => s.Add("has space"));
        Assert.Throws<ArgumentException>(() => s.Add(""));
        Assert.Throws<ArgumentException>(() => s.Add(new string('x', 65)));
        Assert.Single(s.Load());
    }

    [Fact]
    public void Missing_file_is_empty_and_a_corrupt_file_throws()
    {
        Assert.Empty(Store().Load());
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "{ not json");
        Assert.Throws<InvalidDataException>(() => Store().Load());
        File.WriteAllText(FilePath, """{"tokens":[{"name":"a","sha256":"xyz","created_at":"2030-01-01T00:00:00Z"}]}""");
        Assert.Throws<InvalidDataException>(() => Store().Load());
    }

    [Fact]
    public void Cli_add_prints_the_token_once_on_stdout_list_shows_names_and_dates_only()
    {
        var s = Store();
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, TokenCommandsCli.Run(["add", "phone"], s, output, error));
        var token = output.ToString().Trim();
        Assert.Equal(43, token.Length);
        Assert.DoesNotContain(token, error.ToString(), StringComparison.Ordinal);

        var list = new StringWriter();
        Assert.Equal(0, TokenCommandsCli.Run(["list"], s, list, error));
        Assert.Contains("phone  created 2030-01-15 12:00Z", list.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(HttpTokenStore.Hash(token), list.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(token, list.ToString(), StringComparison.Ordinal);

        Assert.Equal(0, TokenCommandsCli.Run(["revoke", "phone"], s, new StringWriter(), error));
        Assert.Equal(1, TokenCommandsCli.Run(["revoke", "phone"], s, new StringWriter(), new StringWriter()));
        Assert.Equal(2, TokenCommandsCli.Run(["add"], s, new StringWriter(), new StringWriter()));
        Assert.Equal(1, TokenCommandsCli.Run(["add", "bad name"], s, new StringWriter(), new StringWriter()));
    }

    [Fact]
    public void Authenticator_accepts_good_tokens_and_rereads_the_file_after_revoke()
    {
        var s = Store();
        var a = s.Add("a");
        var b = s.Add("b");
        var auth = new TokenAuthenticator(s, NullLogger<TokenAuthenticator>.Instance);
        Assert.Equal("a", auth.Authenticate(a));
        Assert.Equal("b", auth.Authenticate(b));
        Assert.Null(auth.Authenticate(a + "x"));
        Assert.Null(auth.Authenticate(""));
        Assert.Null(auth.Authenticate(null));
        Assert.Null(auth.Authenticate(new string('a', 10_000)));
        Assert.Null(auth.Authenticate(HttpTokenStore.Hash(a))); // the stored hash is not a credential

        s.Revoke("a");
        Assert.Null(auth.Authenticate(a));
        Assert.Equal("b", auth.Authenticate(b));
        var c = s.Add("c");
        Assert.Equal("c", auth.Authenticate(c));
    }

    [Fact]
    public void Authenticator_fails_closed_without_a_readable_file()
    {
        var s = Store();
        var auth = new TokenAuthenticator(s, NullLogger<TokenAuthenticator>.Instance);
        Assert.Equal(0, auth.Count);
        var a = s.Add("a");
        Assert.Equal("a", auth.Authenticate(a));
        File.WriteAllText(FilePath, "garbage");
        Assert.Null(auth.Authenticate(a));
        File.Delete(FilePath);
        Assert.Null(auth.Authenticate(a));
    }
}
