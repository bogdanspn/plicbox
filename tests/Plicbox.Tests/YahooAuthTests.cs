using System.Net;
using System.Text;
using System.Text.Json;
using Plicbox.Auth;
using Plicbox.Core;

namespace Plicbox.Tests;

/// <summary>"Sign in with Yahoo": the address the browser goes to, the answer coming back, the ID token, and refreshing.</summary>
public sealed class YahooAuthTests
{
    [Fact]
    public void The_sign_in_asks_with_PKCE_for_the_website_page_and_the_typed_address()
    {
        var url = new Uri(YahooAuth.AuthorizeUrl("51234.ABC", "challenge", "nonce", "you@yahoo.com"));
        var query = YahooAuth.ParseCallback(YahooAuth.LoopbackPath + url.Query)!;
        Assert.Equal("https://api.login.yahoo.com/oauth2/request_auth", url.GetLeftPart(UriPartial.Path));
        Assert.Equal(YahooAuth.ClientId, query["client_id"]);
        Assert.Equal(YahooAuth.RedirectUri, query["redirect_uri"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal(("challenge", "S256"), (query["code_challenge"], query["code_challenge_method"]));
        Assert.Equal("51234.ABC", query["state"]);
        Assert.Equal("you@yahoo.com", query["login_hint"]);
        Assert.Contains("openid", query["scope"]);
        Assert.Equal(YahooAuth.MailAccessApproved, query["scope"].Contains("mail-w"));
    }

    [Fact]
    public void Only_the_sign_in_path_is_an_answer()
    {
        var answer = YahooAuth.ParseCallback("/yahoo?code=a%2Bb%3D&state=51234.ABC")!;
        Assert.Equal(("a+b=", "51234.ABC"), (answer["code"], answer["state"]));
        Assert.Equal("access_denied", YahooAuth.ParseCallback("/yahoo?error=access_denied&state=1")!["error"]);
        Assert.Null(YahooAuth.ParseCallback("/favicon.ico"));
        Assert.Null(YahooAuth.ParseCallback("/yahoo/other?code=1"));
    }

    [Fact]
    public void The_website_page_passes_the_answer_to_the_loopback_port()
    {
        // The redirect URI registered at Yahoo is this page; it must send the browser on to where SignInAsync listens.
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "site", new Uri(YahooAuth.RedirectUri).AbsolutePath.TrimStart('/')));
        Assert.Contains("\"http://127.0.0.1:\" + port + \"" + YahooAuth.LoopbackPath + "\" + location.search", page);
        Assert.Contains(@"/^(\d{4,5})\.[0-9A-F]{32}$/", page); // the state SignInAsync makes: port, dot, 16 random bytes in hex
    }

    [Fact]
    public void The_ID_token_gives_the_address_and_name()
    {
        var who = YahooAuth.ReadIdToken(IdToken(new { iss = "https://api.login.yahoo.com", aud = YahooAuth.ClientId, exp = Later(), nonce = "n1",
            email = "you@yahoo.com", email_verified = true, given_name = "Ana", family_name = "Pop" }), "n1");
        Assert.Equal(new YahooAuth.Identity("you@yahoo.com", true, "Ana Pop"), who);
    }

    [Theory]
    [InlineData("https://evil.example", null, "n1")]
    [InlineData(null, "someone-else", "n1")]
    [InlineData(null, null, "other-nonce")]
    public void An_ID_token_for_another_sign_in_is_refused(string? iss, string? aud, string nonce)
    {
        var token = IdToken(new { iss = iss ?? "https://api.login.yahoo.com", aud = aud ?? YahooAuth.ClientId, exp = Later(), nonce, email = "you@yahoo.com" });
        Assert.Throws<YahooSignInRequiredException>(() => YahooAuth.ReadIdToken(token, "n1"));
    }

    [Fact]
    public async Task A_token_still_valid_is_used_without_asking_Yahoo()
    {
        var credentials = new MemoryCredentials();
        credentials.Save(1, Stored("refresh-1", "access-1", Later()));
        var yahoo = new YahooAuth(credentials, new HttpClient(new Answers(_ => throw new InvalidOperationException("no call expected"))));
        Assert.Equal("access-1", await yahoo.GetAccessTokenAsync(1, "you@yahoo.com", CancellationToken.None));
    }

    [Fact]
    public async Task An_expired_token_is_refreshed_and_the_new_refresh_token_kept()
    {
        var credentials = new MemoryCredentials();
        credentials.Save(1, Stored("refresh-1", "old", DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds()));
        string? sent = null;
        var yahoo = new YahooAuth(credentials, new HttpClient(new Answers(body =>
        {
            sent = body;
            return (HttpStatusCode.OK, """{"access_token":"access-2","refresh_token":"refresh-2","expires_in":3600}""");
        })));

        Assert.Equal("access-2", await yahoo.GetAccessTokenAsync(1, "you@yahoo.com", CancellationToken.None));
        Assert.Contains("grant_type=refresh_token", sent);
        Assert.Contains("refresh_token=refresh-1", sent);
        Assert.DoesNotContain("client_secret", sent); // a public client: there's no secret
        using var saved = JsonDocument.Parse(credentials.Get(1)!);
        Assert.Equal(("refresh-2", "access-2"), (saved.RootElement.GetProperty("refresh_token").GetString(), saved.RootElement.GetProperty("access_token").GetString()));
    }

    [Fact]
    public async Task A_refused_refresh_asks_to_sign_in_again_and_a_bad_moment_does_not()
    {
        var credentials = new MemoryCredentials();
        credentials.Save(1, Stored("refresh-1", null, 0));
        var revoked = new YahooAuth(credentials, new HttpClient(new Answers(_ => (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""))));
        var ex = await Assert.ThrowsAsync<YahooSignInRequiredException>(() => revoked.GetAccessTokenAsync(1, "you@yahoo.com", CancellationToken.None));
        Assert.Contains("you@yahoo.com", ex.Message);

        var down = new YahooAuth(credentials, new HttpClient(new Answers(_ => (HttpStatusCode.ServiceUnavailable, "busy"))));
        await Assert.ThrowsAsync<HttpRequestException>(() => down.GetAccessTokenAsync(1, "you@yahoo.com", CancellationToken.None));
    }

    [Fact]
    public async Task No_stored_sign_in_asks_to_sign_in_again()
    {
        var yahoo = new YahooAuth(new MemoryCredentials(), new HttpClient(new Answers(_ => throw new InvalidOperationException())));
        await Assert.ThrowsAsync<YahooSignInRequiredException>(() => yahoo.GetAccessTokenAsync(1, "you@yahoo.com", CancellationToken.None));
    }

    private static long Later() => DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();

    private static string Stored(string refresh, string? access, long expiresAt) =>
        JsonSerializer.Serialize(new { refresh_token = refresh, access_token = access, expires_at = expiresAt });

    private static string IdToken(object claims)
    {
        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return Part("""{"alg":"ES256","typ":"JWT"}""") + "." + Part(JsonSerializer.Serialize(claims)) + ".signature";
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Plicbox.Core"))) return dir.FullName;
        throw new DirectoryNotFoundException("Couldn't find the repository from " + AppContext.BaseDirectory);
    }

    /// <summary>Yahoo's token endpoint, as the test says: gets the form sent, gives the status and JSON back.</summary>
    private sealed class Answers(Func<string, (HttpStatusCode Status, string Json)> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, json) = answer(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class MemoryCredentials : ICredentialStore
    {
        private readonly Dictionary<long, string> _secrets = [];
        public void Save(long accountId, string secret) => _secrets[accountId] = secret;
        public string? Get(long accountId) => _secrets.GetValueOrDefault(accountId);
        public void Delete(long accountId) => _secrets.Remove(accountId);
        public void SaveSmtp(long accountId, string secret) => _secrets[-accountId] = secret;
        public string? GetSmtp(long accountId) => _secrets.GetValueOrDefault(-accountId);
        public void DeleteSmtp(long accountId) => _secrets.Remove(-accountId);
        private readonly Dictionary<long, string> _appPasswords = [];
        public void SaveAppPassword(long accountId, string secret) => _appPasswords[accountId] = secret;
        public string? GetAppPassword(long accountId) => _appPasswords.GetValueOrDefault(accountId);
        public void DeleteAppPassword(long accountId) => _appPasswords.Remove(accountId);
    }
}
