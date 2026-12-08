using System.Diagnostics;
using System.IO;
using System.Windows;
using Plicbox.Auth;
using Plicbox.Core;
using Plicbox.Mail;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using MimeKit;

namespace Plicbox.App.Services;

/// <summary>Window-level UI the view models need without referencing windows directly.</summary>
public sealed class Dialogs(IServiceProvider services)
{
    private static Window? Owner => Application.Current.MainWindow;

    /// <summary>The Add account window, again for each "Add another account"; true if any account was added.</summary>
    public bool ShowAddAccount()
    {
        var added = false;
        AccountSetupWindow dialog;
        do
        {
            dialog = services.GetRequiredService<AccountSetupWindow>();
            dialog.Owner = Owner;
            dialog.ShowDialog();
            added |= dialog.Added;
        } while (dialog.AddAnother);
        return added;
    }

    /// <param name="page">"general", "mail" or "calendar".</param>
    public bool ShowSettings(string? page = null)
    {
        var window = services.GetRequiredService<SettingsWindow>();
        window.Owner = Owner;
        window.StartPage = page;
        return window.ShowDialog() == true;
    }

    /// <summary>The contact window (new, edit, or save someone from your mail); an open one for the same contact comes forward.</summary>
    public void EditContact(ViewModels.ContactEditor editor)
    {
        var id = editor.Original is { IsSaved: true } c ? c.Id : (long?)null;
        if (id is not null && Application.Current.Windows.OfType<ContactWindow>().FirstOrDefault(w => w.ContactId == id) is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        new ContactWindow(editor).Show();
    }

    /// <summary>The new-task window (New > Task…, or Create Task on a message).</summary>
    public void EditTask(ViewModels.TaskEditor editor) => new TaskWindow(editor).Show();

    /// <summary>The Rules window; <paramref name="start"/> is a new rule to begin with (made from a message). True if saved.</summary>
    public bool ShowRules(MailRule? start = null)
    {
        var vm = services.GetRequiredService<ViewModels.RulesViewModel>();
        vm.StartWith = start;
        var window = new RulesWindow(vm) { Owner = Owner };
        return window.ShowDialog() == true;
    }

    /// <summary>The live Operations window; an open one comes forward.</summary>
    public void ShowOperations(IReadOnlyList<Account> accounts, Func<IReadOnlyList<PendingOp>, string> describeOps)
    {
        if (Application.Current.Windows.OfType<OperationsWindow>().FirstOrDefault() is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        new OperationsWindow(accounts, services.GetRequiredService<MailEngine>(), services.GetRequiredService<Dav.CalendarEngine>(),
            services.GetRequiredService<Dav.ContactsEngine>(), services.GetRequiredService<Dav.TasksEngine>(), describeOps) { Owner = Owner }.Show();
    }

    public void ShowAccounts()
    {
        var window = services.GetRequiredService<AccountsWindow>();
        window.Owner = Owner;
        window.ShowDialog();
    }

    /// <summary>Re-authenticates an account: Google and Microsoft open the browser, password accounts ask for the new password.</summary>
    /// <param name="googleServices">For calendar, contacts or tasks: a Google account whose mail uses an app password signs in
    /// with Google again; otherwise it's its mail that needs a new app password.</param>
    /// <returns>True when a new sign-in was saved.</returns>
    public async Task<bool> SignInAgainAsync(Account account, bool googleServices = false)
    {
        try
        {
            // As saved now: the caller's copy may predate the account signing in with Google for calendar, contacts and tasks.
            account = await services.GetRequiredService<IAccountRepository>().GetAsync(account.Id) ?? account;
            string? secret;
            string email;
            switch (account.Auth)
            {
                case AuthKind.GoogleOAuth when !GoogleAuth.MailSignInOffered && !services.GetRequiredService<GoogleAuth>().SignsInForMail:
                    // Google no longer lets Plicbox sign in for mail: an app password takes over, the sign-in stays for the rest.
                    if (AskAppPassword(account.Email, switching: true) is not { } replacement) return false;
                    await services.GetRequiredService<MailEngine>().UseAppPasswordForMailAsync(account, replacement);
                    return true;
                case AuthKind.GoogleOAuth:
                    // It reads its mail with the token, so the mail scope is asked for again even while new accounts go without it.
                    var google = await services.GetRequiredService<GoogleAuth>().SignInAsync(account.Email, mail: true, CancellationToken.None);
                    (secret, email) = (google.TokenJson, google.Email);
                    if (!google.HasMail && string.Equals(email, account.Email, StringComparison.OrdinalIgnoreCase))
                    {
                        // The mail box was left unticked on Google's page: mail by app password from now on.
                        if (AskAppPassword(account.Email, switching: true) is not { } instead) return false;
                        await services.GetRequiredService<MailEngine>().UseAppPasswordForMailAsync(account, instead, google.TokenJson);
                        return true;
                    }
                    break;
                case AuthKind.GoogleAppPassword when googleServices:
                    var forServices = await services.GetRequiredService<GoogleAuth>().SignInAsync(account.Email, mail: false, CancellationToken.None);
                    (secret, email) = (forServices.TokenJson, forServices.Email);
                    break;
                case AuthKind.GoogleAppPassword:
                    if (AskAppPassword(account.Email) is not { } appPassword) return false;
                    services.GetRequiredService<MailEngine>().UpdateAppPassword(account.Id, appPassword);
                    return true;
                case AuthKind.MicrosoftOAuth:
                    var microsoft = await services.GetRequiredService<MicrosoftAuth>().SignInAsync(account.Email, CancellationToken.None);
                    (secret, email) = (microsoft.AccountKey, microsoft.Email);
                    break;
                case AuthKind.YahooOAuth:
                    var yahoo = await services.GetRequiredService<YahooAuth>().SignInAsync(account.Email, CancellationToken.None);
                    (secret, email) = (yahoo.TokenJson, yahoo.Email);
                    break;
                default:
                    // Gmail takes only an app password from mail apps: offer Google's page for a new one.
                    var gmail = account.Provider == ProviderKind.Gmail;
                    (secret, email) = (gmail ? AskAppPassword(account.Email) : AskPassword(account.Email), account.Email);
                    break;
            }
            if (!string.Equals(email, account.Email, StringComparison.OrdinalIgnoreCase))
            {
                Error(L.F("You signed in as {0}, but this account is {1}.", email, account.Email));
                return false;
            }
            if (secret is null) return false;
            services.GetRequiredService<MailEngine>().UpdateSecret(account.Id, secret);
            return true;
        }
        catch (Exception ex)
        {
            Error(L.F("Signing in failed: {0}", ex.Message));
            return false;
        }
    }

    /// <summary>Opens a message in its own window.</summary>
    public void OpenMessage(ViewModels.MessageItemViewModel item, MimeMessage mime, Account account, bool allowRemoteContent)
    {
        var window = ActivatorUtilities.CreateInstance<MessageWindow>(services, item, mime, account, allowRemoteContent);
        window.Show();
    }

    /// <summary>Asks for a target folder; null when cancelled.</summary>
    public Folder? PickFolder(string heading, string action, IEnumerable<Folder> folders, Func<long, string>? accountName = null)
    {
        var window = new FolderPickerWindow(heading, action, folders, accountName) { Owner = Owner };
        return window.ShowDialog() == true ? window.Selected : null;
    }

    /// <summary>Read-only text viewer (mail source, headers) with a monospace font.</summary>
    public void ShowText(string title, string text)
    {
        var box = new System.Windows.Controls.TextBox
        {
            Text = text, IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), FontSize = 13,
            HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0), Padding = new Thickness(12),
        };
        new Window
        {
            Title = title, Icon = WindowIcons.Source, Content = box, Owner = Owner, Width = 900, Height = 700,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        }.Show();
    }

    /// <summary>Save As…: writes the original message as an .eml file.</summary>
    public void SaveMessage(Stream eml, string subject)
    {
        var dialog = new SaveFileDialog { FileName = SafeFileName(string.IsNullOrWhiteSpace(subject) ? L.T("message") : subject) + ".eml", Filter = L.T("Email message (*.eml)") + "|*.eml" };
        if (dialog.ShowDialog(Owner) != true) return;
        using (var file = File.Create(dialog.FileName)) eml.CopyTo(file);
        // Opened elsewhere later, its attachments come out marked too.
        if (AttachmentQuarantine.Mark(dialog.FileName) == QuarantineResult.Blocked) ReportBlocked(Path.GetFileName(dialog.FileName));
    }

    /// <summary>Opens the event editor (new event, or an existing one).</summary>
    public void EditEvent(CalendarEvent? existing, DateTime start, DateTime end, bool allDay, string? title, long? calendarId, bool videoCall = false,
        string? guests = null)
    {
        var window = ActivatorUtilities.CreateInstance<EventWindow>(services,
            new EventEditRequest(existing, start, end, allDay, title, calendarId, videoCall, guests));
        window.Show();
    }

    public void Compose(ComposeDraft draft, Account account)
    {
        // A saved draft that's already open is brought forward rather than opened twice.
        if (draft.MessageId is { } id
            && Application.Current.Windows.OfType<ComposeWindow>().FirstOrDefault(w => w.DraftMessageId == id) is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = ActivatorUtilities.CreateInstance<ComposeWindow>(services, draft, account);
        window.Show();
    }

    /// <summary>
    /// A Gmail account that reads its mail with an app password signs in with Google too, for calendar, contacts and
    /// tasks. Opens the browser; throws with a message to show when it doesn't work out.
    /// </summary>
    public async Task ConnectGoogleServicesAsync(Account account, CancellationToken ct = default)
    {
        var signIn = await services.GetRequiredService<GoogleAuth>().SignInAsync(account.Email, mail: false, ct);
        if (!string.Equals(signIn.Email, account.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.F("You signed in as {0}, but this account is {1}.", signIn.Email, account.Email));
        await services.GetRequiredService<MailEngine>().ConnectGoogleServicesAsync(account, signIn.TokenJson, ct);
        services.GetRequiredService<Dav.CalendarEngine>().RequestSync(account.Id);
        services.GetRequiredService<Dav.ContactsEngine>().RequestSync(account.Id);
        services.GetRequiredService<Dav.TasksEngine>().RequestSync(account.Id);
    }

    /// <summary>
    /// Asks for a new Google app password: one button opens Google's page for making one, as this account, and the
    /// password is taken as soon as it's copied there (or pasted here). Null when cancelled.
    /// </summary>
    /// <param name="switching">The account read its mail with Google sign-in until now, so 2-Step Verification may still be off.</param>
    public string? AskAppPassword(string email, bool switching = false)
    {
        var box = new System.Windows.Controls.PasswordBox { Margin = new Thickness(0, 6, 0, 0) };
        var ok = new System.Windows.Controls.Button { Content = L.T("Save"), IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 5, 12, 5) };
        var cancel = new System.Windows.Controls.Button { Content = L.T("Cancel"), IsCancel = true, MinWidth = 90, Padding = new Thickness(12, 5, 12, 5) };
        var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var create = new System.Windows.Controls.Button
        {
            Content = new System.Windows.Controls.TextBlock { Text = L.F("Create an app password for {0}", email), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 9, 14, 9), Cursor = System.Windows.Input.Cursors.Hand,
        };
        create.Click += (_, _) => Process.Start(new ProcessStartInfo(GoogleAppPasswords.PageUrl(email)) { UseShellExecute = true });
        System.Windows.Controls.TextBlock Text(string text, double size, double top, bool muted = false)
        {
            var block = new System.Windows.Controls.TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, Margin = new Thickness(0, top, 0, 0) };
            if (muted) block.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MutedTextBrush");
            return block;
        }
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(24) };
        if (switching)
        {
            panel.Children.Add(Text(L.F("{0} reads its mail with an app password from now on, Gmail's own option for mail apps.", email), 14, 0));
            panel.Children.Add(Text(L.T("Google offers app passwords only with 2-Step Verification on. Already on? Go straight to the app password."), 13, 10));
            var twoStep = new System.Windows.Controls.Button
            {
                Content = L.T("Turn on 2-Step Verification"), HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12, 6, 12, 6), Cursor = System.Windows.Input.Cursors.Hand,
            };
            twoStep.Click += (_, _) => Process.Start(new ProcessStartInfo(GoogleAppPasswords.TwoStepUrl(email)) { UseShellExecute = true });
            panel.Children.Add(twoStep);
        }
        else panel.Children.Add(Text(L.F("{0} needs a new app password for mail.", email), 14, 0));
        panel.Children.Add(create);
        panel.Children.Add(Text(L.T("On Google's page, type Plicbox as the app name and select Create. Then copy the 16-letter password: Plicbox picks it up by itself and finishes."), 13, 10));
        panel.Children.Add(Text(L.T("Not signed in to that account in your browser? Google asks you to sign in first, then shows the page."), 12, 4, muted: true));
        panel.Children.Add(Text(L.T("App password (or paste it here)"), 14, 14));
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var window = new Window
        {
            Title = L.T("Sign in again"), Icon = WindowIcons.SignIn, Content = panel, Owner = Owner, Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            FontFamily = (System.Windows.Media.FontFamily)Application.Current.Resources["UiFont"], FontSize = 14,
        };
        string Typed() => new(box.Password.Where(c => !char.IsWhiteSpace(c)).ToArray());
        ok.Click += (_, _) => window.DialogResult = Typed().Length > 0;
        ClipboardWatch? watch = null;
        window.Loaded += (_, _) =>
        {
            create.Focus();
            // Copied on Google's page: take it and close, nothing to type or click.
            watch = new ClipboardWatch(window, text =>
            {
                if (GoogleAppPasswords.Read(text) is not { } copied || !window.IsVisible) return;
                box.Password = copied;
                window.DialogResult = true;
            });
        };
        window.Closed += (_, _) => watch?.Dispose();
        if (window.ShowDialog() != true) return null;
        var appPassword = Typed();
        ClipboardWatch.ClearIf(text => GoogleAppPasswords.Read(text) == appPassword);
        if (Owner is { IsActive: false } owner) Foreground.Bring(owner); // copied in the browser: back to Plicbox
        return appPassword;
    }

    /// <summary>Asks for a new password; null when cancelled.</summary>
    public string? AskPassword(string email)
    {
        var box = new System.Windows.Controls.PasswordBox { Margin = new Thickness(0, 8, 0, 0) };
        var ok = new System.Windows.Controls.Button { Content = L.T("Save"), IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 5, 12, 5) };
        var cancel = new System.Windows.Controls.Button { Content = L.T("Cancel"), IsCancel = true, MinWidth = 90, Padding = new Thickness(12, 5, 12, 5) };
        var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = L.F("New password for {0}", email), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var window = new Window
        {
            Title = L.T("Sign in again"), Icon = WindowIcons.SignIn, Content = panel, Owner = Owner, Width = 420, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            FontFamily = (System.Windows.Media.FontFamily)Application.Current.Resources["UiFont"], FontSize = 14,
        };
        ok.Click += (_, _) => window.DialogResult = box.Password.Length > 0;
        window.Loaded += (_, _) => box.Focus();
        return window.ShowDialog() == true ? box.Password : null;
    }

    /// <summary>Asks for a short piece of text (a folder name, …); null when cancelled or left empty.</summary>
    public string? AskText(string title, string prompt, string action, string initial = "")
    {
        var box = new System.Windows.Controls.TextBox { Text = initial, Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(4, 3, 4, 3) };
        var ok = new System.Windows.Controls.Button { Content = action, IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 5, 12, 5) };
        var cancel = new System.Windows.Controls.Button { Content = L.T("Cancel"), IsCancel = true, MinWidth = 90, Padding = new Thickness(12, 5, 12, 5) };
        var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var window = new Window
        {
            Title = title, Icon = WindowIcons.Source, Content = panel, Owner = Owner, Width = 420, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            FontFamily = (System.Windows.Media.FontFamily)Application.Current.Resources["UiFont"], FontSize = 14,
        };
        ok.Click += (_, _) => window.DialogResult = box.Text.Trim().Length > 0;
        window.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return window.ShowDialog() == true ? box.Text.Trim() : null;
    }

    /// <summary>Asks before doing something; <paramref name="action"/> names the button ("Delete", "Remove", ...).</summary>
    public bool Confirm(string title, string message, string action, DialogKind kind = DialogKind.Question) =>
        MessageDialog.Ask(null, title, message, action, L.T("Cancel"), kind);

    /// <summary>Asks before removing an account: null when it stays, otherwise whether to also end Plicbox's access at Google.</summary>
    /// <param name="provider">Google or Yahoo, whose access can be ended from here too; null for any other account.</param>
    public bool? ConfirmRemoveAccount(string name, string? provider)
    {
        var title = L.F("Remove {0}?", name);
        var text = L.T("Plicbox deletes its local copy and the saved sign-in. Nothing is deleted on the server.");
        if (provider is null) return Confirm(title, text, L.T("Remove"), DialogKind.Danger) ? false : null;
        return MessageDialog.AskWithOption(title, text, L.T("Remove"), L.F("Also end Plicbox's access at {0}", provider),
            L.T("Signs this account out of Plicbox on your other computers too."), DialogKind.Danger);
    }

    /// <summary>The account is gone from here, but Google or Yahoo couldn't be told.</summary>
    public void AccessNotEnded(string provider) => Info(L.F("{0} couldn't be reached", provider), provider == "Yahoo"
        ? L.T("The account is removed from Plicbox, but Yahoo still lists Plicbox's access. You can end it on Yahoo's Account Security page, under Sign in with Yahoo.")
        : L.T("The account is removed from Plicbox, but Google still lists Plicbox's access. You can end it at myaccount.google.com/connections."));

    public void Error(string message) =>
        MessageDialog.Show(null, L.T("Something didn't work"), message, DialogKind.Warning);

    public void Info(string title, string message) => MessageDialog.Show(null, title, message);

    public void OpenAttachment(MimePart part)
    {
        if (part.Content is null) throw new InvalidOperationException(L.T("The attachment is empty."));
        var name = SafeFileName(part.FileName ?? L.T("attachment"));
        var safety = AttachmentSafety.Assess(part);
        if (safety.Risk == AttachmentRisk.Danger
            && !Confirm(L.F("Open {0}?", safety.Stem + safety.Extension), safety.Warning ?? "", L.T("Open anyway"), DialogKind.Warning))
            return;

        var dir = Path.Combine(Path.GetTempPath(), "Plicbox", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        using (var file = File.Create(path)) part.Content.DecodeTo(file);
        // Marked as from the internet (and scanned) before anything opens it.
        if (AttachmentQuarantine.Mark(path, part.FileName) == QuarantineResult.Blocked)
        {
            ReportBlocked(name);
            return;
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public void SaveAttachment(MimePart part)
    {
        if (part.Content is null) throw new InvalidOperationException(L.T("The attachment is empty."));
        var dialog = new SaveFileDialog { FileName = SafeFileName(part.FileName ?? L.T("attachment")) };
        if (dialog.ShowDialog(Owner) != true) return;
        using (var file = File.Create(dialog.FileName)) part.Content.DecodeTo(file);
        if (AttachmentQuarantine.Mark(dialog.FileName, part.FileName) == QuarantineResult.Blocked) ReportBlocked(Path.GetFileName(dialog.FileName));
    }

    /// <summary>The antivirus (or a Windows policy) removed a file as it was saved.</summary>
    public void ReportBlocked(string name) =>
        MessageDialog.Show(null, L.F("{0} was blocked", name),
            L.T("Your antivirus or a Windows security policy removed it as it was being saved, because it may be harmful."), DialogKind.Danger);

    /// <summary>Save Attachments…: every attachment into one chosen folder (names made unique). Returns the folder, or null if cancelled.</summary>
    public string? SaveAttachments(IReadOnlyList<MimePart> parts)
    {
        var dialog = new OpenFolderDialog { Title = L.T("Save attachments to") };
        if (dialog.ShowDialog(Owner) != true) return null;
        var blocked = new List<string>();
        foreach (var part in parts.Where(p => p.Content is not null))
        {
            var name = SafeFileName(part.FileName ?? L.T("attachment"));
            var path = Path.Combine(dialog.FolderName, name);
            for (var n = 2; File.Exists(path); n++)
                path = Path.Combine(dialog.FolderName, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
            using (var file = File.Create(path)) part.Content!.DecodeTo(file);
            if (AttachmentQuarantine.Mark(path, part.FileName) == QuarantineResult.Blocked) blocked.Add(Path.GetFileName(path));
        }
        if (blocked.Count > 0) ReportBlocked(string.Join(", ", blocked));
        return dialog.FolderName;
    }

    internal static string SafeFileName(string name)
    {
        name = Path.GetFileName(name);
        // Hidden direction marks would make Explorer show "invoice‮fdp.exe" as "invoiceexe.pdf".
        name = System.Text.RegularExpressions.Regex.Replace(name, "[\u200E\u200F\u202A-\u202E\u2066-\u2069]", "");
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? L.T("attachment") : name;
    }
}
