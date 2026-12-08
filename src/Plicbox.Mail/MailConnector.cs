using Plicbox.Auth;
using Plicbox.Core;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Plicbox.Mail;

public sealed record ServerEndpoint(string Host, int Port, TlsMode Security = TlsMode.Auto);

/// <summary>How to sign in: a password (or app password), or an OAuth access token.</summary>
public sealed record MailLogin(string Username, string? Password = null, string? AccessToken = null);

/// <summary>Opens authenticated IMAP/SMTP connections. TLS is always required; certificates are validated by MailKit.</summary>
public sealed class MailConnector(ICredentialStore credentials, GoogleAuth? google = null, MicrosoftAuth? microsoft = null, YahooAuth? yahoo = null)
{
    private const int TimeoutMs = 60_000;

    /// <summary>Tests only: lets the local GreenMail server's self-signed certificate through.</summary>
    internal static System.Net.Security.RemoteCertificateValidationCallback? CertificateValidationOverride { get; set; }

    public async Task<ImapClient> ConnectImapAsync(Account a, CancellationToken ct)
    {
        var server = new ServerEndpoint(a.ImapHost, a.ImapPort, a.ImapSecurity);
        try { return await ConnectImapAsync(server, await LoginForAsync(a, ct), ct); }
        catch (AuthenticationException ex) when (CanRetryFresh(a, ex))
        {
            return await ConnectImapAsync(server, await LoginForAsync(a, ct, fresh: true), ct);
        }
    }

    public async Task<SmtpClient> ConnectSmtpAsync(Account a, CancellationToken ct)
    {
        var server = new ServerEndpoint(a.SmtpHost, a.SmtpPort, a.SmtpSecurity);
        try { return await ConnectSmtpAsync(server, await SmtpLoginForAsync(a, ct), ct); }
        catch (AuthenticationException ex) when (a.SmtpAuth is not (SmtpAuthMode.None or SmtpAuthMode.Separate) && CanRetryFresh(a, ex))
        {
            return await ConnectSmtpAsync(server, await LoginForAsync(a, ct, fresh: true), ct);
        }
    }

    /// <summary>
    /// The mail server turned down a token that the provider had just handed out: the sign-in itself still works.
    /// Outlook.com does this now and then, mostly around its own outages, so it isn't a reason to ask for a new sign-in.
    /// </summary>
    public static bool IsTokenTurnedDown(Account a, Exception ex) =>
        a.Auth is AuthKind.MicrosoftOAuth && ex is AuthenticationException { InnerException: not SignInRequiredException };

    // One more go with a brand-new token: the cached one may be the one the server no longer takes.
    private bool CanRetryFresh(Account a, AuthenticationException ex) => microsoft is not null && IsTokenTurnedDown(a, ex);

    /// <summary>The outgoing sign-in: the incoming one, a login of its own, or none (servers that relay without one).</summary>
    /// Microsoft and Google accounts too: "same as incoming" sends with their sign-in token, the other two are taken as chosen.
    private async Task<MailLogin?> SmtpLoginForAsync(Account a, CancellationToken ct) => a.SmtpAuth switch
    {
        SmtpAuthMode.None => null,
        SmtpAuthMode.Separate => new MailLogin(
            string.IsNullOrWhiteSpace(a.SmtpUsername) ? a.Username : a.SmtpUsername,
            credentials.GetSmtp(a.Id)
            ?? throw new AuthenticationException(L.F("No password is saved for sending from {0}. Enter it under Accounts > SMTP.", a.Email))),
        _ => await LoginForAsync(a, ct),
    };

    /// <param name="protocol">Records the exchange with the server (account setup keeps it for the log when the test fails).</param>
    public static async Task<ImapClient> ConnectImapAsync(ServerEndpoint server, MailLogin? login, CancellationToken ct, IProtocolLogger? protocol = null)
    {
        var client = new ImapClient(protocol ?? new NullProtocolLogger()) { Timeout = TimeoutMs, ServerCertificateValidationCallback = CertificateValidationOverride };
        try
        {
            await client.ConnectAsync(server.Host, server.Port, SecurityFor(server), ct);
            if (login is not null) await AuthenticateAsync(client, login, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static async Task<SmtpClient> ConnectSmtpAsync(ServerEndpoint server, MailLogin? login, CancellationToken ct, IProtocolLogger? protocol = null)
    {
        var client = new SmtpClient(protocol ?? new NullProtocolLogger()) { Timeout = TimeoutMs, ServerCertificateValidationCallback = CertificateValidationOverride };
        try
        {
            await client.ConnectAsync(server.Host, server.Port, SecurityFor(server), ct);
            if (login is not null && client.Capabilities.HasFlag(SmtpCapabilities.Authentication))
                await AuthenticateAsync(client, login, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static Task AuthenticateAsync(IMailService client, MailLogin login, CancellationToken ct) =>
        login.AccessToken is { } token
            ? client.AuthenticateAsync(OAuthMechanism(client.AuthenticationMechanisms, login.Username, token), ct)
            : client.AuthenticateAsync(login.Username, login.Password ?? "", ct);

    /// <summary>XOAUTH2 (Google, Microsoft, and Yahoo too), or the standard OAUTHBEARER for a server that only offers that.</summary>
    internal static SaslMechanism OAuthMechanism(ICollection<string> offered, string username, string token) =>
        !offered.Contains("XOAUTH2") && offered.Contains("OAUTHBEARER")
            ? new SaslMechanismOAuthBearer(username, token)
            : new SaslMechanismOAuth2(username, token);

    public static SecureSocketOptions SecurityFor(ServerEndpoint server) => server.Security switch
    {
        TlsMode.Tls => SecureSocketOptions.SslOnConnect,
        TlsMode.StartTls => SecureSocketOptions.StartTls,
        _ => SecurityFor(server.Port),
    };

    /// <summary>Implicit TLS on the TLS ports, mandatory STARTTLS everywhere else (never plaintext).</summary>
    public static SecureSocketOptions SecurityFor(int port) =>
        (port % 1000) is 993 or 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls; // 3993/3465: local test servers

    /// <summary>Ends Plicbox's access at the account's provider (Google, Yahoo; Microsoft offers no way to). False when it couldn't.</summary>
    public async Task<bool> EndAccessAsync(Account a) => a.Auth switch
    {
        AuthKind.GoogleOAuth or AuthKind.GoogleAppPassword => google is not null && await google.EndAccessAsync(a.Id, a.Email),
        AuthKind.YahooOAuth => yahoo is not null && await yahoo.EndAccessAsync(a.Id),
        _ => false,
    };

    private async Task<MailLogin> LoginForAsync(Account a, CancellationToken ct, bool fresh = false)
    {
        if (a.Auth is AuthKind.GoogleOAuth or AuthKind.MicrosoftOAuth or AuthKind.YahooOAuth)
        {
            try
            {
                var token = a.Auth switch
                {
                    AuthKind.GoogleOAuth => await (google ?? throw new AuthenticationException(L.T("Google sign-in isn't available in this build."))).GetAccessTokenAsync(a.Id, a.Email, ct),
                    AuthKind.MicrosoftOAuth => await (microsoft ?? throw new AuthenticationException(L.T("Microsoft sign-in isn't available in this build."))).GetAccessTokenAsync(a.Id, a.Email, ct, fresh),
                    _ => await (yahoo ?? throw new AuthenticationException(L.T("Yahoo sign-in isn't available in this build."))).GetAccessTokenAsync(a.Id, a.Email, ct),
                };
                return new MailLogin(a.Username, AccessToken: token);
            }
            catch (SignInRequiredException ex)
            {
                // Surfaces through the normal auth-failure path: the worker stops retrying and shows the message.
                throw new AuthenticationException(ex.Message, ex);
            }
        }
        // A Google account with an app password keeps its Google token as the main secret, for calendar, contacts and tasks.
        var password = (a.Auth == AuthKind.GoogleAppPassword ? credentials.GetAppPassword(a.Id) : credentials.Get(a.Id))
            ?? throw new AuthenticationException(L.F("No password is saved for {0}. Right-click the account and choose \"Sign in again\".", a.Email));
        return new MailLogin(a.Username, password);
    }
}
