using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class DuckTray : ApplicationContext
{
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Duck Studio", "Tray");
    static readonly string AppPath = Path.Combine(Folder, "DuckStudio-Tray.exe");
    static readonly string SettingsPath = Path.Combine(Folder, "link.bin");
    static readonly string ShortcutPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Duck Studio Tray.lnk");
    readonly HttpClient http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) {
        Timeout = TimeSpan.FromSeconds(12)
    };
    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 15000 };
    Uri link;
    bool busy;

    [STAThread]
    static void Main()
    {
        bool first;
        using (var mutex = new Mutex(true, @"Local\DuckStudioTray", out first)) {
            if (!first) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new DuckTray());
        }
    }

    DuckTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Duck Studio", null, delegate { OpenPlayer(); });
        menu.Items.Add("Join voice", null, async delegate { await Send("join"); });
        menu.Items.Add("Leave voice", null, async delegate { await Send("leave"); });
        menu.Items.Add("Set private link", null, delegate { Configure(); });
        menu.Items.Add("Disable startup", null, delegate {
            try { File.Delete(ShortcutPath); tray.ShowBalloonTip(3000, "Duck Studio", "Automatic startup disabled.", ToolTipIcon.Info); }
            catch (Exception error) { MessageBox.Show(error.Message, "Duck Studio"); }
        });
        menu.Items.Add("Exit", null, delegate { ExitThread(); });
        tray = new NotifyIcon {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application,
            Text = "Duck Studio", ContextMenuStrip = menu, Visible = true
        };
        tray.DoubleClick += delegate { OpenPlayer(); };
        try {
            if (File.Exists(SettingsPath))
                link = ParseLink(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(SettingsPath), null, DataProtectionScope.CurrentUser)));
        } catch (IOException) { }
        catch (CryptographicException) { }
        poll.Tick += async delegate { await Send(null); };
        poll.Start();
        var initial = new System.Windows.Forms.Timer { Interval = 100 };
        initial.Tick += async delegate {
            initial.Dispose();
            if (link == null) Configure();
            else await Send(null);
        };
        initial.Start();
    }

    static Uri ParseLink(string value)
    {
        Uri uri;
        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out uri) && uri.Scheme == "https" &&
            uri.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort &&
            uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" && uri.Query.Length == 0 &&
            Regex.IsMatch(uri.Fragment, "^#[a-f0-9]{64}$", RegexOptions.IgnoreCase) ? uri : null;
    }

    void Configure()
    {
        using (var dialog = new Form { Text = "Duck Studio", ClientSize = new Size(450, 112),
            StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false }) {
            dialog.Controls.Add(new Label { Text = "Paste your private Duck Studio link. The tray app starts with Windows.",
                Bounds = new Rectangle(12, 10, 426, 30) });
            var input = new TextBox { Bounds = new Rectangle(12, 43, 426, 24), UseSystemPasswordChar = true };
            var save = new Button { Text = "Save", DialogResult = DialogResult.OK, Bounds = new Rectangle(348, 74, 90, 28) };
            dialog.Controls.AddRange(new Control[] { input, save });
            dialog.AcceptButton = save;
            if (dialog.ShowDialog() != DialogResult.OK) return;
            var parsed = ParseLink(input.Text);
            if (parsed == null) { MessageBox.Show("Paste the full private Duck Studio link, including the part after #.", "Duck Studio"); return; }
            try {
                Directory.CreateDirectory(Folder);
                if (!Path.GetFullPath(Application.ExecutablePath).Equals(AppPath, StringComparison.OrdinalIgnoreCase))
                    File.Copy(Application.ExecutablePath, AppPath, true);
                File.WriteAllBytes(SettingsPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(parsed.AbsoluteUri),
                    null, DataProtectionScope.CurrentUser));
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                dynamic shortcut = shell.CreateShortcut(ShortcutPath);
                shortcut.TargetPath = AppPath;
                shortcut.WorkingDirectory = Folder;
                shortcut.Save();
                link = parsed;
                tray.ShowBalloonTip(4000, "Duck Studio", "Saved. Duck Studio will start with Windows.", ToolTipIcon.Info);
            } catch (Exception error) {
                MessageBox.Show(error.Message, "Duck Studio");
            }
        }
    }

    void OpenPlayer()
    {
        if (link == null) { Configure(); return; }
        Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
    }

    async Task Send(string action)
    {
        var target = link;
        if (target == null || busy) return;
        busy = true;
        try {
            using (var request = new HttpRequestMessage(action == null ? HttpMethod.Get : HttpMethod.Post, new Uri(target, "/player"))) {
                request.Headers.Add("X-Duck-Invite", target.Fragment.Substring(1));
                if (action != null) {
                    request.Headers.Add("X-Duck-Control", "1");
                    request.Content = new StringContent("{\"action\":\"" + action + "\"}", Encoding.UTF8, "application/json");
                    request.Content.Headers.ContentType.CharSet = null;
                }
                using (var response = await http.SendAsync(request)) {
                    tray.Text = response.IsSuccessStatusCode ? "Duck Studio connected" : "Duck Studio unavailable";
                    if (action != null) {
                        string text = response.IsSuccessStatusCode ? (action == "join" ? "Joined voice." : "Left voice.") :
                            "Could not complete the request. Open Duck Studio for details.";
                        tray.ShowBalloonTip(3500, "Duck Studio", text, ToolTipIcon.Info);
                    }
                }
            }
        } catch (HttpRequestException) { tray.Text = "Duck Studio offline"; }
        catch (TaskCanceledException) { tray.Text = "Duck Studio offline"; }
        finally { busy = false; }
    }

    protected override void ExitThreadCore()
    {
        poll.Dispose();
        tray.Visible = false;
        tray.Dispose();
        http.Dispose();
        base.ExitThreadCore();
    }
}
