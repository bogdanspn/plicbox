using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Google.Apis.Auth;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Json;
using Google.Apis.Util.Store;
using Plicbox.Core;

namespace Plicbox.Auth;

/// <summary>Who signed in, plus the token JSON to store for the account.</summary>
/// <param name="HasMail">Google granted Gmail's mail scope, so IMAP and SMTP can use the token (else mail needs an app password).</param>
public sealed record GoogleSignInResult(string TokenJson, string Email, string? Name, bool HasMail);

/// <summary>Thrown when an account needs the user to sign in again (revoked, expired or missing token).</summary>
public class SignInRequiredException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A Google account needs signing in again.</summary>
public sealed class GoogleSignInRequiredException(string message, Exception? inner = null) : SignInRequiredException(message, inner);

/// <summary>
/// "Sign in with Google" for Gmail and Google Workspace: browser-based OAuth with a loopback redirect
/// (the desktop-app flow), with PKCE and a state check as Google's OAuth best practices ask. Uses the user's own OAuth client (google-client.json) if they set one up, else the one
/// built into Plicbox, so nothing depends on a third-party service. Tokens are stored per account in the
/// credential store and refreshed automatically.
/// </summary>
public sealed class GoogleAuth(ICredentialStore credentials, string clientFilePath)
{
    /// <summary>Gmail's IMAP and SMTP: the only scope they take a token for, and a restricted one.</summary>
    public const string MailScope = "https://mail.google.com/";

    /// <summary>Calendar, contacts and tasks, plus the basic profile so the account can be added without typing anything.</summary>
    public static readonly string[] ApiScopes =
        ["https://www.googleapis.com/auth/calendar", "https://www.googleapis.com/auth/contacts",
         "https://www.googleapis.com/auth/contacts.other.readonly", "https://www.googleapis.com/auth/tasks", "openid", "email", "profile"];

    /// <summary>Everything, mail included.</summary>
    public static readonly string[] Scopes = [MailScope, .. ApiScopes];

    /// <summary>
    /// Google has verified the built-in client for <see cref="MailScope"/>. That scope needs a paid security assessment
    /// (CASA) every year, so until then new Google accounts sign in for calendar, contacts and tasks only and Gmail's mail
    /// uses an app password. Accounts that already signed in with the mail scope keep it.
    /// </summary>
    public static bool MailScopeApproved => false;

    /// <summary>
    /// Until then, the Gmail step still offers Sign in with Google for mail as the other way in. Google lets an unverified
    /// app sign in only a limited number of people with a restricted scope; once it starts refusing, set this to false.
    /// </summary>
    public static bool MailSignInOffered => true;

    /// <summary>A new sign-in asks for the mail scope: once Google approves it, or with the user's own client (their project, their limits).</summary>
    public bool SignsInForMail => MailScopeApproved || HasOwnClient;

    /// <summary>
    /// A client file of the user's own Google project. A copy of the built-in client doesn't count (early setups saved
    /// that one as the file too): it's still the one waiting for Google's verification.
    /// </summary>
    private bool HasOwnClient
    {
        get
        {
            if (!File.Exists(clientFilePath)) return false;
            try
            {
                var own = GoogleClientSecrets.FromFile(clientFilePath).Secrets.ClientId;
                using var builtIn = typeof(GoogleAuth).Assembly.GetManifestResourceStream(BuiltInClient);
                return builtIn is null || own != GoogleClientSecrets.FromStream(builtIn).Secrets.ClientId;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
            {
                return false;
            }
        }
    }

    public static string DefaultClientFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Plicbox", "google-client.json");

    // Browser sign-ins still waiting for the user, with the address each one asked for (null: any account) and whether for mail.
    private readonly List<(string? Email, bool Mail, TaskCompletionSource<GoogleSignInResult> Done)> _waiting = [];

    private const string BuiltInClient = "google-client.json";

    public bool IsConfigured => File.Exists(clientFilePath) || typeof(GoogleAuth).Assembly.GetManifestResourceInfo(BuiltInClient) is not null;

    /// <summary>Validates and installs the OAuth client JSON downloaded from Google Cloud Console.</summary>
    public void ImportClientFile(string path)
    {
        try
        {
            var secrets = GoogleClientSecrets.FromFile(path).Secrets;
            if (string.IsNullOrEmpty(secrets.ClientId)) throw new FormatException();
        }
        catch (Exception ex) when (ex is not IOException)
        {
            throw new FormatException(L.T("That isn't a Google OAuth client file. Download the JSON of a \"Desktop app\" client from Google Cloud Console."), ex);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(clientFilePath)!);
        File.Copy(path, clientFilePath, overwrite: true);
    }

    /// <summary>
    /// Opens the browser for consent. With <paramref name="email"/> null the user picks any Google account;
    /// the address and name come back from Google's verified ID token. Several can wait at once ("Sign in again"
    /// and Add account each open a tab): whichever tab the user finishes also ends the others waiting for that
    /// account, or for any account, instead of leaving them waiting for a tab nobody will use.
    /// </summary>
    /// <param name="mail">Ask for Gmail's mail scope too (an account that reads its mail with the token).</param>
    public async Task<GoogleSignInResult> SignInAsync(string? email, bool mail, CancellationToken ct)
    {
        (string? Email, bool Mail, TaskCompletionSource<GoogleSignInResult> Done) waiting = (email, mail, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_waiting) _waiting.Add(waiting);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var own = BrowserSignInAsync(email, mail, stop.Token);
            if (await Task.WhenAny(own, waiting.Done.Task) == own)
            {
                var result = await own;
                lock (_waiting)
                    foreach (var (wanted, forMail, done) in _waiting)
                        if (forMail == mail && (wanted is null || string.Equals(wanted, result.Email, StringComparison.OrdinalIgnoreCase)))
                            done.TrySetResult(result);
                return result;
            }
            stop.Cancel(); // signed in from another tab: this tab's listener isn't needed any more
            return await waiting.Done.Task;
        }
        finally
        {
            lock (_waiting) _waiting.Remove(waiting);
        }
    }

    /// <summary>Where the browser comes back to on the loopback port (any path works for a desktop client).</summary>
    private const string LoopbackPath = "/authorize/";

    private async Task<GoogleSignInResult> BrowserSignInAsync(string? email, bool mail, CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirectUri = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{LoopbackPath}";
        var flow = CreateFlow(new NullDataStore(), email, mail ? Scopes : ApiScopes);

        // PKCE: only this app, holding the verifier, can turn the code into tokens. State: the answer on the loopback
        // port belongs to this sign-in, not to a page that called it.
        var request = flow.CreateAuthorizationCodeRequest(redirectUri, out var codeVerifier);
        var state = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        request.State = state;
        Process.Start(new ProcessStartInfo(request.Build().AbsoluteUri) { UseShellExecute = true });

        // The browser's request stays unanswered until the sign-in is through, so its tab can say whether it worked.
        var (client, answer) = await Loopback.WaitAsync(listener, LoopbackPath, state, ct);
        using (client)
        {
            var page = BrowserPages.NotFinished;
            try
            {
                if (answer.GetValueOrDefault("error") is { Length: > 0 } error)
                {
                    page = BrowserPages.SignedIn; // shows Google's error itself, from its address
                    // Cancelled on Google's page, or refused there (an unverified app past Google's limit of people).
                    if (error == "access_denied") throw new GoogleSignInRequiredException(L.T("Google didn't give Plicbox access."));
                    throw new TokenResponseException(new TokenErrorResponse
                    {
                        Error = error, ErrorDescription = answer.GetValueOrDefault("error_description"), ErrorUri = answer.GetValueOrDefault("error_uri"),
                    });
                }
                if (answer.GetValueOrDefault("code") is not { Length: > 0 } code)
                    throw new GoogleSignInRequiredException(L.T("Google's answer didn't match this sign-in. Please try again."));
                var token = await flow.ExchangeCodeForTokenAsync(email ?? "new-account", code, codeVerifier, redirectUri, ct);
                if (string.IsNullOrEmpty(token.RefreshToken))
                    throw new GoogleSignInRequiredException(L.T("Google didn't grant offline access. Please try again."));

                var payload = await GoogleJsonWebSignature.ValidateAsync(token.IdToken, new GoogleJsonWebSignature.ValidationSettings
                {
                    Audience = [LoadClient().ClientId],
                });
                if (payload.EmailVerified != true || string.IsNullOrEmpty(payload.Email))
                    throw new GoogleSignInRequiredException(L.T("Google didn't confirm the account's email address."));

                // Each scope has its own box on Google's consent page, so the mail one may not have been granted.
                var hasMail = (token.Scope ?? "").Split(' ').Contains(MailScope);

                // The ID token is only needed once; dropping it keeps the stored secret under Credential Manager's size limit.
                token.IdToken = null;
                var result = new GoogleSignInResult(NewtonsoftJsonSerializer.Instance.Serialize(token), payload.Email, payload.Name, hasMail);
                page = BrowserPages.SignedIn;
                return result;
            }
            finally
            {
                // The tab gets its page however this ended (a closed tab or a cancelled sign-in has nobody to show it to).
                try
                {
                    using var write = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await Loopback.RespondAsync(client.GetStream(), HttpStatusCode.OK, page, write.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
            }
        }
    }

    /// <summary>A valid access token for the account, refreshing (and persisting) it when expired.</summary>
    public async Task<string> GetAccessTokenAsync(long accountId, string email, CancellationToken ct)
    {
        if (!IsConfigured) throw new GoogleSignInRequiredException(L.T("The Google sign-in client file is missing. Set up Google sign-in again."));
        var json = credentials.Get(accountId) ?? throw new GoogleSignInRequiredException(L.F("Sign in to Google again for {0}.", email));

        TokenResponse token;
        try { token = NewtonsoftJsonSerializer.Instance.Deserialize<TokenResponse>(json); }
        catch (Exception ex) { throw new GoogleSignInRequiredException(L.F("Sign in to Google again for {0}.", email), ex); }

        var flow = CreateFlow(new AccountDataStore(credentials, accountId), email);
        var credential = new UserCredential(flow, email, token);
        try
        {
            return await credential.GetAccessTokenForRequestAsync(cancellationToken: ct);
        }
        catch (TokenResponseException ex)
        {
            throw new GoogleSignInRequiredException(
                L.F("Google sign-in for {0} has expired or was revoked. Right-click the account and choose \"Sign in again\".", email), ex);
        }
    }

    /// <summary>
    /// Ends Plicbox's access to the account at Google, as under "Third-party apps" in the Google account: for every
    /// computer Plicbox is signed in on. False when Google couldn't be reached.
    /// </summary>
    public async Task<bool> EndAccessAsync(long accountId, string email, CancellationToken ct = default)
    {
        try
        {
            if (credentials.Get(accountId) is not { } json) return true;
            var token = NewtonsoftJsonSerializer.Instance.Deserialize<TokenResponse>(json);
            if ((token.RefreshToken ?? token.AccessToken) is not { } secret) return true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await CreateFlow(new AccountDataStore(credentials, accountId), email).RevokeTokenAsync(email, secret, timeout.Token);
            return true;
        }
        catch (TokenResponseException ex) when (ex.Error?.Error == "invalid_token")
        {
            return true; // ended already
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    // Refreshing keeps whatever the account was granted, whichever scopes are named here.
    private PkceGoogleAuthorizationCodeFlow CreateFlow(IDataStore store, string? email, string[]? scopes = null) => new(new GoogleAuthorizationCodeFlow.Initializer
    {
        ClientSecrets = LoadClient(),
        Scopes = scopes ?? Scopes,
        DataStore = store,
        LoginHint = email,
        // "consent" guarantees a refresh token even when re-authorising; no hint means let the user pick the account.
        Prompt = email is null ? "select_account consent" : "consent",
    });

    /// <summary>The user's own client wins (its accounts' tokens belong to it); otherwise the one Plicbox was built with.</summary>
    private ClientSecrets LoadClient()
    {
        if (File.Exists(clientFilePath)) return GoogleClientSecrets.FromFile(clientFilePath).Secrets;
        using var builtIn = typeof(GoogleAuth).Assembly.GetManifestResourceStream(BuiltInClient)
            ?? throw new GoogleSignInRequiredException(L.T("The Google sign-in client file is missing. Set up Google sign-in again."));
        return GoogleClientSecrets.FromStream(builtIn).Secrets;
    }

    /// <summary>Lets the Google library persist refreshed tokens straight into the account's credential.</summary>
    private sealed class AccountDataStore(ICredentialStore credentials, long accountId) : IDataStore
    {
        public Task StoreAsync<T>(string key, T value)
        {
            // Google sends a fresh ID token with every refresh; it isn't needed and would bloat the stored secret.
            if (value is TokenResponse token) token.IdToken = null;
            credentials.Save(accountId, NewtonsoftJsonSerializer.Instance.Serialize(value));
            return Task.CompletedTask;
        }

        public Task DeleteAsync<T>(string key)
        {
            credentials.Delete(accountId);
            return Task.CompletedTask;
        }

        public Task<T> GetAsync<T>(string key)
        {
            var json = credentials.Get(accountId);
            return Task.FromResult(json is null ? default! : NewtonsoftJsonSerializer.Instance.Deserialize<T>(json));
        }

        public Task ClearAsync() => DeleteAsync<object>("");
    }
}
