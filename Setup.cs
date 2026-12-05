using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Setup
{
    static readonly string InstallPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Duck Studio", "App");

    [STAThread]
    static void Main()
    {
        bool first;
        using (var setup = new Mutex(true, @"Local\DuckStudioSetup", out first)) {
            if (!first) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (MessageBox.Show("Install Duck Studio for this Windows user? Internet access is needed to download Node.js and the bot dependencies.",
                    "Duck Studio Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            using (var window = new Form { Text = "Duck Studio Setup", Width = 445, Height = 148,
                StartPosition = FormStartPosition.CenterScreen, ControlBox = false }) {
                window.Controls.Add(new Label { Text = "Installing Duck Studio and its dependencies…",
                    Left = 20, Top = 19, Width = 388, Height = 25 });
                window.Controls.Add(new ProgressBar { Left = 20, Top = 50, Width = 388, Height = 18,
                    Style = ProgressBarStyle.Marquee });
                window.Shown += async delegate {
                    try {
                        await Task.Run((Action)Install);
                        CreateShortcut();
                        Process.Start(new ProcessStartInfo(Path.Combine(InstallPath, "DuckStudio.exe")) {
                            WorkingDirectory = InstallPath, UseShellExecute = true,
                        });
                    } catch (Exception error) {
                        MessageBox.Show(window, error.Message, "Duck Studio Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    } finally { window.Close(); }
                };
                Application.Run(window);
            }
        }
    }

    static void Install()
    {
        bool unused;
        using (var appLock = new Mutex(true, @"Local\MusicGangTheGangs", out unused)) {
            if (!unused) throw new InvalidOperationException("Close Duck Studio, then run Setup again.");
            Directory.CreateDirectory(InstallPath);
            foreach (string name in new[] { "DuckStudio.exe", "bot.mjs", "package.json", "start.ps1" }) {
                using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                using (var output = File.Create(Path.Combine(InstallPath, name))) input.CopyTo(output);
            }
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + Path.Combine(InstallPath, "start.ps1") +
                "\" -InstallOnly -RuntimePath \"" + InstallPath + "\"") {
                WorkingDirectory = InstallPath, UseShellExecute = false, CreateNoWindow = true,
            };
            using (var process = Process.Start(info)) {
                process.WaitForExit();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("Could not install the dependencies. Check your internet connection and run Setup again.");
            }
        }
    }

    static void CreateShortcut()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        dynamic shortcut = shell.CreateShortcut(Path.Combine(desktop, "Duck Studio.lnk"));
        shortcut.TargetPath = Path.Combine(InstallPath, "DuckStudio.exe");
        shortcut.WorkingDirectory = InstallPath;
        shortcut.IconLocation = shortcut.TargetPath + ",0";
        shortcut.Save();
    }
}
