using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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
            if (MessageBox.Show("Install Duck Studio and start it automatically when you sign in to Windows?",
                    "Duck Studio Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            using (var window = new Form { Text = "Duck Studio Setup", Width = 445, Height = 148,
                StartPosition = FormStartPosition.CenterScreen, ControlBox = false }) {
                window.Controls.Add(new Label { Text = "Installing Duck Studio…",
                    Left = 20, Top = 19, Width = 388, Height = 25 });
                window.Controls.Add(new ProgressBar { Left = 20, Top = 50, Width = 388, Height = 18,
                    Style = ProgressBarStyle.Marquee });
                window.Shown += async delegate {
                    try {
                        await Task.Run((Action)Install);
                        CreateShortcuts();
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
            using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("runtime.zip"))
            using (var archive = new ZipArchive(input, ZipArchiveMode.Read)) {
                string root = Path.GetFullPath(InstallPath) + Path.DirectorySeparatorChar;
                foreach (var entry in archive.Entries) {
                    if (entry.Name.Length == 0) continue;
                    string destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
                    if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Invalid file path in the installer.");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    using (var source = entry.Open())
                    using (var output = File.Create(destination)) source.CopyTo(output);
                }
            }
        }
    }

    static void CreateShortcuts()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        foreach (string folder in new[] { desktop, startup }) {
            dynamic shortcut = shell.CreateShortcut(Path.Combine(folder, "Duck Studio.lnk"));
            shortcut.TargetPath = Path.Combine(InstallPath, "DuckStudio.exe");
            if (folder == startup) shortcut.Arguments = "--background";
            shortcut.WorkingDirectory = InstallPath;
            shortcut.IconLocation = shortcut.TargetPath + ",0";
            shortcut.Save();
        }
    }
}
