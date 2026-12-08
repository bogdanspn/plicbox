using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Plicbox.Core;
using Plicbox.Mail;
using Plicbox.Storage;

namespace Plicbox.Tests;

/// <summary>
/// A Gmail account added with an app password, then signed in with Google for calendar, contacts and tasks: mail keeps
/// its app password, the Google token takes the main place, and the account says it has both.
/// </summary>
public sealed class GmailConnectTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "plicbox-gmailconnect", Guid.NewGuid().ToString("N"));
    private Database _db = null!;
    private AccountRepository _accounts = null!;
    private MailEngine _engine = null!;
    private readonly Credentials _creds = new();

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _db = new Database(Path.Combine(_dir, "t.db"));
        _db.Migrate();
        _accounts = new AccountRepository(_db);
        _engine = new MailEngine(_accounts, new FolderRepository(_db), new MessageRepository(_db), new PendingOpRepository(_db),
            new FileBodyStore(Path.Combine(_dir, "bodies")), _creds, new MailConnector(_creds), NullLoggerFactory.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Connecting_moves_the_app_password_aside_and_keeps_the_token()
    {
        // Port 1: nothing answers, so the account's background sync just fails quietly.
        var id = await _engine.AddAccountAsync(new Account
        {
            DisplayName = "Ana", Email = "ana@gmail.com", Username = "ana@gmail.com", Provider = ProviderKind.Gmail, Auth = AuthKind.Password,
            ImapHost = "127.0.0.1", ImapPort = 1, SmtpHost = "127.0.0.1", SmtpPort = 1,
        }, "abcdefghijklmnop");

        await _engine.ConnectGoogleServicesAsync((await _accounts.GetAsync(id))!, "{\"refresh_token\":\"r1\"}");

        Assert.Equal(AuthKind.GoogleAppPassword, (await _accounts.GetAsync(id))!.Auth);
        Assert.Equal("abcdefghijklmnop", _creds.GetAppPassword(id));
        Assert.Equal("{\"refresh_token\":\"r1\"}", _creds.Get(id));

        // Signing in with Google again later only renews the token.
        await _engine.ConnectGoogleServicesAsync((await _accounts.GetAsync(id))!, "{\"refresh_token\":\"r2\"}");
        Assert.Equal("abcdefghijklmnop", _creds.GetAppPassword(id));
        Assert.Equal("{\"refresh_token\":\"r2\"}", _creds.Get(id));

        // Removing the account forgets all of it.
        await _engine.RemoveAccountAsync(id);
        Assert.Null(_creds.Get(id));
        Assert.Null(_creds.GetAppPassword(id));
    }

    [Fact]
    public async Task A_signed_in_account_moves_its_mail_to_an_app_password_and_keeps_the_sign_in()
    {
        var id = await _engine.AddAccountAsync(new Account
        {
            DisplayName = "Ana", Email = "ana@gmail.com", Username = "ana@gmail.com", Provider = ProviderKind.Gmail, Auth = AuthKind.GoogleOAuth,
            ImapHost = "127.0.0.1", ImapPort = 1, SmtpHost = "127.0.0.1", SmtpPort = 1,
        }, "{\"refresh_token\":\"r1\"}");

        await _engine.UseAppPasswordForMailAsync((await _accounts.GetAsync(id))!, "abcdefghijklmnop");

        Assert.Equal(AuthKind.GoogleAppPassword, (await _accounts.GetAsync(id))!.Auth);
        Assert.Equal("abcdefghijklmnop", _creds.GetAppPassword(id));
        Assert.Equal("{\"refresh_token\":\"r1\"}", _creds.Get(id)); // still there for calendar, contacts and tasks

        // Only once: an account already on an app password isn't switched again.
        var switched = (await _accounts.GetAsync(id))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.UseAppPasswordForMailAsync(switched, "qrstuvwxyzabcdef"));
    }

    [Fact]
    public async Task A_new_sign_in_without_mail_replaces_the_token_while_switching()
    {
        var id = await _engine.AddAccountAsync(new Account
        {
            DisplayName = "Ana", Email = "ana@gmail.com", Username = "ana@gmail.com", Provider = ProviderKind.Gmail, Auth = AuthKind.GoogleOAuth,
            ImapHost = "127.0.0.1", ImapPort = 1, SmtpHost = "127.0.0.1", SmtpPort = 1,
        }, "{\"refresh_token\":\"r1\"}");

        await _engine.UseAppPasswordForMailAsync((await _accounts.GetAsync(id))!, "abcdefghijklmnop", "{\"refresh_token\":\"r2\"}");

        Assert.Equal("{\"refresh_token\":\"r2\"}", _creds.Get(id));
        Assert.Equal("abcdefghijklmnop", _creds.GetAppPassword(id));
    }

    private sealed class Credentials : ICredentialStore
    {
        private readonly Dictionary<string, string> _secrets = [];
        public void Save(long accountId, string secret) => _secrets[$"{accountId}"] = secret;
        public string? Get(long accountId) => _secrets.GetValueOrDefault($"{accountId}");
        public void Delete(long accountId) => _secrets.Remove($"{accountId}");
        public void SaveSmtp(long accountId, string secret) => _secrets[$"{accountId}/smtp"] = secret;
        public string? GetSmtp(long accountId) => _secrets.GetValueOrDefault($"{accountId}/smtp");
        public void DeleteSmtp(long accountId) => _secrets.Remove($"{accountId}/smtp");
        public void SaveAppPassword(long accountId, string secret) => _secrets[$"{accountId}/app-password"] = secret;
        public string? GetAppPassword(long accountId) => _secrets.GetValueOrDefault($"{accountId}/app-password");
        public void DeleteAppPassword(long accountId) => _secrets.Remove($"{accountId}/app-password");
    }
}
