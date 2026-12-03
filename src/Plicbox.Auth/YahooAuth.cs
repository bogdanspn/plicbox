using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plicbox.Core;

namespace Plicbox.Auth;

/// <summary>Who signed in, the token JSON to store for the account, and an access token to test the servers with.</summary>
public sealed record YahooSignInResult(string TokenJson, string Email, string? Name, string AccessToken);

/// <summary>A Yahoo account needs signing in again.</summary>
public sealed class YahooSignInRequiredException(string message, Exception? inner = null) : SignInRequiredException(message, inner);

/// <summary>
/// "Sign in with Yahoo" (Yahoo and AOL mail): the system browser, through Plicbox's own Yahoo app, a public client
/// with PKCE, so there's no secret to keep. Yahoo only sends the browser back to an https address, so it goes to
/// plicbox.bogdanrosu.net/signin/yahoo.html, a static page that passes the answer on to the loopback port this PC is
/// listening on (named in the state). Whoever sees the code can't use it: only this app holds the PKCE verifier.
/// Tokens are stored per account in the credential store and refreshed here.
/// </summary>
public sealed class YahooAuth(ICredentialStore credentials, HttpClient? http = null)
{
    /// <summary>Plicbox's app in the Yahoo Developer Network (App ID 2KmtCR1X).</summary>
    public const string ClientId = "dj0yJmk9eEprbzl3bFViQ3dzJmQ9WVdrOU1rdHRkRU5TTVZnbWNHbzlNQT09JnM9Y29uc3VtZXJzZWNyZXQmc3Y9MCZ4PWFk";

    /// <summary>Must match the app's redirect URI at Yahoo exactly.</summary>
    public const string RedirectUri = "https://plicbox.bogdanrosu.net/signin/yahoo.html";

    /// <summary>
    /// Whether Yahoo has given Plicbox's app mail access (mail-w, for IMAP and SMTP). It isn't self-serve: Yahoo approves
    /// it on request. Until then the sign-in only proves who the user is, so the app keeps offering app passwords.
    /// </summary>
    public static bool MailAccessApproved => false;

    /// <summary>The address and name, plus read/write mail once Yahoo allows it.</summary>
    public static string Scope => MailAccessApproved ? "openid email profile mail-w" : "openid email profile";

    private const string Issuer = "https://api.login.yahoo.com";
    private const string AuthorizeEndpoint = Issuer + "/oauth2/request_auth";
    private const string TokenEndpoint = Issuer + "/oauth2/get_token";
    private const string RevokeEndpoint = Issuer + "/oauth2/revoke";
    private const string UserInfoEndpoint = Issuer + "/openid/v1/userinfo";

    /// <summary>Path the page on the website sends the browser to, on the loopback port.</summary>
    internal const string LoopbackPath = "/yahoo";

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private HttpClient Http => http ?? SharedHttp;

    // Yahoo may hand out a new refresh token and then revoke the old one, so two refreshes at once would lock the
    // account out: one at a time per account.
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _refreshing = new();
    private CancellationTokenSource? _signingIn; // the browser sign-in waiting, if any: a new one replaces it

    /// <summary>
    /// Opens the browser for sign-in and consent. With <paramref name="email"/> the account is suggested; the address
    /// and name come back from Yahoo's ID token.
    /// </summary>
    public async Task<YahooSignInResult> SignInAsync(string? email, CancellationToken ct)
    {
        var mine = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Interlocked.Exchange(ref _signingIn, mine)?.Cancel(); // an earlier tab nobody finished: stop waiting for it
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var state = $"{port}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            Process.Start(new ProcessStartInfo(AuthorizeUrl(state, challenge, nonce, email)) { UseShellExecute = true });

            var answer = await ReceiveAsync(listener, state, mine.Token);
            if (answer.GetValueOrDefault("error") is { } error)
                throw new YahooSignInRequiredException(error == "access_denied"
                    ? L.T("Yahoo didn't give Plicbox access.")
                    : L.F("Yahoo turned down the sign-in: {0}", answer.GetValueOrDefault("error_description") ?? error));
            if (answer.GetValueOrDefault("code") is not { Length: > 0 } code)
                throw new YahooSignInRequiredException(L.T("Yahoo's answer didn't match this sign-in. Please try again."));

            var token = await PostTokenAsync(new()
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = ClientId,
            }, email, mine.Token);
            if (string.IsNullOrEmpty(token.RefreshToken))
                throw new YahooSignInRequiredException(L.T("Yahoo didn't grant offline access. Please try again."));

            var who = token.IdToken is { Length: > 0 } idToken ? ReadIdToken(idToken, nonce) : await UserInfoAsync(token.AccessToken!, mine.Token);
            if (who.EmailVerified == false || string.IsNullOrEmpty(who.Email))
                throw new YahooSignInRequiredException(L.T("Yahoo didn't confirm the account's email address."));
            return new YahooSignInResult(Stored.From(token, null).ToJson(), who.Email, who.Name, token.AccessToken!);
        }
        finally
        {
            Interlocked.CompareExchange(ref _signingIn, null, mine);
            mine.Dispose();
        }
    }

    /// <summary>A valid access token for the account, refreshed (and saved) when it has run out.</summary>
    public async Task<string> GetAccessTokenAsync(long accountId, string email, CancellationToken ct)
    {
        var gate = _refreshing.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var stored = Load(accountId) ?? throw new YahooSignInRequiredException(L.F("Sign in to Yahoo again for {0}.", email));
            if (stored.AccessToken is { Length: > 0 } access && stored.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds())
                return access;

            var token = await PostTokenAsync(new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = stored.RefreshToken,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = ClientId,
            }, email, ct);
            credentials.Save(accountId, Stored.From(token, stored.RefreshToken).ToJson());
            return token.AccessToken!;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Ends Plicbox's access at Yahoo, as removing it from the account's "Sign in with Yahoo" list does. False when Yahoo couldn't be reached.</summary>
    public async Task<bool> EndAccessAsync(long accountId, CancellationToken ct = default)
    {
        try
        {
            if (Load(accountId) is not { } stored) return true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await Http.PostAsync(RevokeEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = stored.RefreshToken,
                ["token_type_hint"] = "refresh_token",
                ["client_id"] = ClientId,
            }), timeout.Token);
            return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.BadRequest; // 400: ended already
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>Where the browser goes to sign in.</summary>
    internal static string AuthorizeUrl(string state, string challenge, string nonce, string? email)
    {
        var query = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["response_type"] = "code",
            ["scope"] = Scope,
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        if (email is not null) query["login_hint"] = email;
        return AuthorizeEndpoint + "?" + string.Join("&", query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    /// <summary>
    /// Waits for the browser to come back to the loopback port with this sign-in's state, and shows it the "signed in"
    /// page (which turns into "didn't finish" by itself when the address carries an error). Anything else that
    /// knocks (a favicon, a stale tab) gets a 404 and is ignored.
    /// </summary>
    private static async Task<Dictionary<string, string>> ReceiveAsync(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            read.CancelAfter(TimeSpan.FromSeconds(10));
            var stream = client.GetStream();
            string? target;
            try
            {
                target = await ReadRequestTargetAsync(stream, read.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                continue;
            }
            var answer = target is not null && ParseCallback(target) is { } query && query.GetValueOrDefault("state") == state ? query : null;
            await RespondAsync(stream, answer is null ? HttpStatusCode.NotFound : HttpStatusCode.OK, answer is null ? "" : BrowserPages.SignedIn, ct);
            if (answer is not null) return answer;
        }
    }

    /// <summary>The query of a request to <see cref="LoopbackPath"/>, or null for any other path.</summary>
    internal static Dictionary<string, string>? ParseCallback(string target)
    {
        var q = target.IndexOf('?');
        var path = q < 0 ? target : target[..q];
        if (path != LoopbackPath) return null;
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (q < 0) return query;
        foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            query[key] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }
        return query;
    }

    /// <summary>"GET /yahoo?code=… HTTP/1.1": the middle part. Reads only the request line (the headers aren't needed).</summary>
    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var length = 0;
        while (length < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (n == 0) break;
            length += n;
            if (Array.IndexOf(buffer, (byte)'\n', 0, length) >= 0) break;
        }
        var line = Encoding.ASCII.GetString(buffer, 0, length).Split('\n')[0].TrimEnd('\r');
        var parts = line.Split(' ');
        return parts.Length == 3 && parts[0] == "GET" ? parts[1] : null;
    }

    private static async Task RespondAsync(NetworkStream stream, HttpStatusCode status, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, ct);
        await stream.WriteAsync(body, ct);
    }

    private async Task<TokenResponse> PostTokenAsync(Dictionary<string, string> form, string? email, CancellationToken ct)
    {
        using var response = await Http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        TokenResponse? token = null;
        try { token = JsonSerializer.Deserialize<TokenResponse>(json); }
        catch (JsonException) { }

        if (response.IsSuccessStatusCode && token?.AccessToken is { Length: > 0 }) return token;
        // A refused grant (revoked, expired, or a code already used) means signing in again; anything else is Yahoo
        // having a bad moment, and the next try may work.
        if (token?.Error is "invalid_grant" or "invalid_request" or "unauthorized_client" or "invalid_client")
            throw new YahooSignInRequiredException(email is null
                ? L.F("Yahoo turned down the sign-in: {0}", token.ErrorDescription ?? token.Error)
                : L.F("Yahoo sign-in for {0} has expired or was revoked. Right-click the account and choose \"Sign in again\".", email));
        throw new HttpRequestException($"Yahoo's token endpoint answered {(int)response.StatusCode}: {token?.Error ?? json[..Math.Min(json.Length, 200)]}");
    }

    private async Task<Identity> UserInfoAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await Http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return Identity.From(doc.RootElement);
    }

    /// <summary>
    /// The address and name in the ID token. It came straight from Yahoo's token endpoint over TLS, which OpenID
    /// Connect accepts in place of checking the signature; the issuer, audience, expiry and nonce are still checked.
    /// </summary>
    internal static Identity ReadIdToken(string idToken, string nonce)
    {
        var parts = idToken.Split('.');
        if (parts.Length < 2) throw new YahooSignInRequiredException(L.T("Yahoo's answer didn't match this sign-in. Please try again."));
        var padded = parts[1].Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        using var doc = JsonDocument.Parse(Convert.FromBase64String(padded));
        var claims = doc.RootElement;

        string? Text(string name) => claims.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var audience = claims.TryGetProperty("aud", out var aud)
            ? aud.ValueKind == JsonValueKind.Array ? aud.EnumerateArray().Select(a => a.GetString()).ToList() : [aud.GetString()]
            : [];
        var expires = claims.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var e) ? e : 0;
        if (Text("iss") != Issuer || !audience.Contains(ClientId) || expires < DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds()
            || (Text("nonce") is { } said && said != nonce))
            throw new YahooSignInRequiredException(L.T("Yahoo's answer didn't match this sign-in. Please try again."));
        return Identity.From(claims);
    }

    private Stored? Load(long accountId)
    {
        if (credentials.Get(accountId) is not { } json) return null;
        try { return JsonSerializer.Deserialize<Stored>(json) is { RefreshToken.Length: > 0 } s ? s : null; }
        catch (JsonException) { return null; }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal sealed record Identity(string? Email, bool? EmailVerified, string? Name)
    {
        public static Identity From(JsonElement claims)
        {
            string? Text(string name) => claims.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool? verified = claims.TryGetProperty("email_verified", out var ev) && ev.ValueKind is JsonValueKind.True or JsonValueKind.False ? ev.GetBoolean() : null;
            var name = Text("name") ?? string.Join(" ", new[] { Text("given_name"), Text("family_name") }.Where(n => !string.IsNullOrWhiteSpace(n)));
            return new Identity(Text("email"), verified, string.IsNullOrWhiteSpace(name) ? null : name);
        }
    }

    internal sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("expires_in")] public long ExpiresIn { get; set; }
        [JsonPropertyName("id_token")] public string? IdToken { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
    }

    /// <summary>What's kept for the account: the refresh token, and the access token with when it runs out.</summary>
    internal sealed record Stored(
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_at")] long ExpiresAt)
    {
        /// <param name="previousRefresh">Kept when Yahoo doesn't send a new refresh token with the access token.</param>
        public static Stored From(TokenResponse token, string? previousRefresh) => new(
            token.RefreshToken is { Length: > 0 } fresh ? fresh : previousRefresh ?? "",
            token.AccessToken,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (token.ExpiresIn > 0 ? token.ExpiresIn : 3600));

        public string ToJson() => JsonSerializer.Serialize(this);
    }
}
