using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

[assembly: AssemblyTitle("Alynt Setup")]
[assembly: AssemblyCompany("Alynt")]
[assembly: AssemblyProduct("Alynt")]
[assembly: AssemblyVersion(Build.Version)]
[assembly: AssemblyFileVersion(Build.Version)]

internal sealed class Setup
{
    const string CameraKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\{8A332858-C89B-4FA9-AB95-90FDBE331D41}\InprocServer32";
    const string Settings = @"HKEY_LOCAL_MACHINE\SOFTWARE\Alynt";
    const string CableHash = "BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90";
    static readonly Version Target = Version.Parse(Build.Version);
    static readonly Brush Good = new SolidColorBrush(Color.FromRgb(125, 221, 193));
    static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(187, 171, 255));
    static readonly Brush Warning = new SolidColorBrush(Color.FromRgb(255, 195, 139));
    readonly Window window;
    readonly Button go, cancel;
    readonly ProgressBar progress;
    readonly TextBox location;
    readonly CheckBox desktopCheck;
    readonly Button browse, back;
    bool busy, done, choosing;
    static readonly string DefaultFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Alynt");

    static string PreviousFolder() =>
        (Registry.GetValue(Settings, "InstallFolder", null) as string ?? DefaultFolder).TrimEnd('\\');

    static string InParent(string selected)
    {
        var path = Path.GetFullPath(selected);
        return string.Equals(Path.GetFileName(path.TrimEnd('\\')), "Alynt", StringComparison.OrdinalIgnoreCase)
            ? path.TrimEnd('\\') : Path.Combine(path, "Alynt");
    }

    static string Normalize(string input)
    {
        var path = input.Trim().Replace('/', '\\');
        if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException(@"Enter a full local folder path, such as D:\Apps\Alynt.");
        path = path.TrimEnd('\\');
        if (path.Length < 4) throw new ArgumentException("Choose a folder inside the drive.");
        foreach (var part in path.Substring(3).Split('\\'))
        {
            if (part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ") ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                System.Text.RegularExpressions.Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new ArgumentException("The selected folder name is invalid.");
        }
        path = Path.GetFullPath(path);
        if (path.Length > 175) throw new ArgumentException("Choose a shorter folder path for the application files.");
        return path;
    }

    static string ValidateFolder(string input, Version current)
    {
        var path = Normalize(input);
        var drive = new DriveInfo(Path.GetPathRoot(path));
        if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
            throw new ArgumentException("Choose an available local fixed drive.");
        if (current != null && !string.Equals(path, PreviousFolder(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("To move Alynt, uninstall the current copy first.");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.Equals(windows, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase) ||
            path.Equals(Path.Combine(DefaultFolder, "Camera"), StringComparison.OrdinalIgnoreCase) ||
            File.Exists(path)) throw new ArgumentException("Choose a dedicated application folder.");
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
        {
            if (File.Exists(dir.FullName)) throw new ArgumentException("A file blocks this folder path.");
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Choose a local folder without directory links.");
        }
        if (current == null && Directory.Exists(path))
        {
            var deviceFolder = Path.Combine(DefaultFolder, "Camera");
            if (Directory.EnumerateFileSystemEntries(path).Any(item =>
                !item.Equals(deviceFolder, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Choose an empty folder or create a new Alynt folder.");
        }
        return path;
    }

    static string Selection(string folder, bool shortcut, bool repair)
    {
        var result = " INSTALLFOLDER=\"" + Normalize(folder) + "\"";
        result += shortcut ? " ADDLOCAL=Main,DesktopLink" : " ADDLOCAL=Main REMOVE=DesktopLink";
        if (repair)
        {
            bool linkInstalled = Equals(Registry.GetValue(Settings, "DesktopShortcut", null), 1);
            result += " REINSTALL=" + (shortcut && linkInstalled ? "Main,DesktopLink" : "Main") +
                      " REINSTALLMODE=vomus";
        }
        return result;
    }

    sealed class DialogOwner : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle { get; }
        public DialogOwner(Window window) { Handle = new System.Windows.Interop.WindowInteropHelper(window).Handle; }
    }

    void PickFolder()
    {
        try
        {
            using (var picker = new System.Windows.Forms.FolderBrowserDialog())
            {
                picker.Description = "Choose a parent folder. Setup will add an Alynt subfolder.";
                picker.ShowNewFolderButton = true;
                var parent = Path.GetDirectoryName(location.Text);
                if (Directory.Exists(parent)) picker.SelectedPath = parent;
                if (picker.ShowDialog(new DialogOwner(window)) == System.Windows.Forms.DialogResult.OK)
                    location.Text = InParent(picker.SelectedPath);
            }
        }
        catch (Exception e) { Text("Message", e.Message, Warning); }
    }

    void ShowOptions(bool show)
    {
        choosing = show;
        ((FrameworkElement)window.FindName("Options")).Visibility = back.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ((FrameworkElement)window.FindName("Overview")).Visibility = ((FrameworkElement)window.FindName("Foot")).Visibility =
            show ? Visibility.Collapsed : Visibility.Visible;
        if (!show) { Refresh(); return; }
        var current = Installed();
        if (current != null) location.Text = PreviousFolder();
        location.IsReadOnly = current != null;
        browse.IsEnabled = current == null;
        Text("FolderHint", current == null ? "Browse adds an Alynt subfolder. You can also type the exact path."
             : "To change the folder, uninstall Alynt first and run Setup again.");
        Text("Headline", "Installation options");
        Text("Summary", current == null ? "Choose where to install Alynt and how to open it."
             : "Setup will keep your installed copy in its current folder.");
        Text("Message", "Windows will ask for administrator approval when you continue.", Accent);
        go.Content = ActionFor(current);
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    static extern int MsiQueryProductState(string product);

    static Stream Resource(string name)
    {
        return typeof(Setup).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
    }

    static string Hash(Stream stream)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    static string Extract(string name, string folder, string expected)
    {
        var path = Path.Combine(folder, name);
        using (var input = Resource(name))
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            input.CopyTo(output);
            output.Position = 0;
            if (Hash(output) != expected) throw new InvalidDataException("Package verification failed. Download Setup again.");
        }
        return path;
    }

    static Version Installed()
    {
        Version value;
        return Version.TryParse(Registry.GetValue(Settings, "InstallVersion", null) as string, out value) ? value : null;
    }

    static bool CameraReady()
    {
        var path = Registry.GetValue(CameraKey, "", null) as string;
        return File.Exists(path) && string.Equals(Path.GetFileName(path), "AlyntCameraSource.dll", StringComparison.OrdinalIgnoreCase);
    }

    static bool Endpoint(string direction, string name)
    {
        using (var devices = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\" + direction))
        {
            if (devices == null) return false;
            foreach (var id in devices.GetSubKeyNames())
            using (var device = devices.OpenSubKey(id))
            {
                if (device == null || !Equals(device.GetValue("DeviceState"), 1)) continue;
                using (var props = device.OpenSubKey("Properties"))
                {
                    if (props == null) continue;
                    var vendor = Convert.ToString(props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6"));
                    var label = Convert.ToString(props.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2"));
                    if (vendor == "VB-Audio Virtual Cable" && label.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
        }
        return false;
    }

    static bool CableReady() => Endpoint("Render", "CABLE Input") && Endpoint("Capture", "CABLE Output");
    static bool CablePresent()
    {
        using (var driver = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VB-Cable"))
            return driver != null || CableReady();
    }

    static string ActionFor(Version current)
    {
        if (current == null) return "Install";
        if (current > Target) return "Newer version installed";
        return current == Target ? "Repair" : "Update";
    }

    Setup()
    {
        using (var reader = new StreamReader(Resource("Setup.xaml")))
            window = (Window)XamlReader.Parse(reader.ReadToEnd());
        window.Width = Math.Min(window.Width, SystemParameters.WorkArea.Width);
        window.Height = Math.Min(window.Height, SystemParameters.WorkArea.Height);
        window.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location).Handle,
            Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        go = (Button)window.FindName("Go");
        cancel = (Button)window.FindName("Cancel");
        location = (TextBox)window.FindName("Location");
        desktopCheck = (CheckBox)window.FindName("DesktopCheck");
        back = (Button)window.FindName("Back");
        browse = (Button)window.FindName("Browse");
        location.Text = PreviousFolder();
        if (Installed() != null && Registry.GetValue(Settings, "InstallFolder", null) != null)
            desktopCheck.IsChecked = Equals(Registry.GetValue(Settings, "DesktopShortcut", null), 1);
        back.Click += (_, e) => ShowOptions(false);
        browse.Click += (_, e) => PickFolder();
        location.TextChanged += (_, e) => { if (choosing && !busy) Text("Message", "Check the folder above before continuing.", Accent); };
        progress = (ProgressBar)window.FindName("Progress");
        ((Grid)window.FindName("Header")).MouseLeftButtonDown += (_, e) => { if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed) window.DragMove(); };
        ((Hyperlink)window.FindName("Donate")).Click += (_, e) => {
            try { Process.Start(new ProcessStartInfo("https://www.vb-cable.com/") { UseShellExecute = true }); }
            catch { Text("Message", "Visit www.vb-cable.com to support VB-Audio."); }
        };
        window.Closing += (_, e) => e.Cancel = busy;
        cancel.Click += (_, e) => window.Close();
        go.Click += async (_, e) => {
            if (done) window.Close();
            else if (!choosing) ShowOptions(true);
            else await Install();
        };
        Refresh();
    }

    void Text(string id, string value, Brush color = null)
    {
        var element = (TextBlock)window.FindName(id);
        element.Text = value;
        if (color != null) element.Foreground = color;
    }

    void Components()
    {
        bool ready = CameraReady();
        Text("Camera", ready ? "Installed" : "Included", ready ? Good : Accent);
        bool cable = CableReady();
        Text("Mic", cable ? "Installed" : CablePresent() ? "Check audio" : "Included", cable ? Good : Accent);
    }

    void Refresh()
    {
        var current = Installed();
        var action = ActionFor(current);
        Text("Build", "v" + Build.Version);
        Text("Headline", current > Target ? action : action + " Alynt");
        Text("Desktop", current == null ? "Included" : "v" + current, Accent);
        Components();
        go.Content = "Next";
        Text("Message", CablePresent() ? "Select Next to review your folder and shortcut options." :
            "The VB-Audio installer will open separately. Choose Install Driver, then restart Windows after setup.");
        Text("Summary", current != null ? "Your settings are kept. Only one version is installed at a time."
            : "Connect your phone and PC over your local network.");
        var build = Convert.ToInt32(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0"));
        if (build < 22000 || current > Target)
        {
            go.IsEnabled = false;
            go.Content = "Unavailable";
            cancel.Content = "Close";
            Text("Message", build < 22000 ? "Alynt requires Windows 11 x64." :
                "Uninstall the newer version in Windows Settings before downgrading.", Warning);
        }
    }

    static int Run(string file, string args, bool elevated)
    {
        using (var process = Process.Start(new ProcessStartInfo(file, args) {
            WorkingDirectory = Path.GetDirectoryName(file), UseShellExecute = true, Verb = elevated ? "runas" : "open"
        }))
        {
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    async Task Install()
    {
        if (busy) return;
        if (Installed() > Target) { ShowOptions(false); return; }
        if (Process.GetProcessesByName("Alynt.Desktop").Length > 0)
        {
            Text("Message", "Quit Alynt from its system tray menu, then try again.", Warning);
            return;
        }
        string destination;
        try { destination = ValidateFolder(location.Text, Installed()); }
        catch (Exception error) { Text("Message", error.Message, Warning); return; }
        var shortcut = desktopCheck.IsChecked == true;
        var dir = Path.Combine(Path.GetTempPath(), "Alynt-" + Guid.NewGuid().ToString("N"));
        busy = true;
        go.IsEnabled = cancel.IsEnabled = back.IsEnabled = false;
        ((FrameworkElement)window.FindName("Options")).IsEnabled = false;
        progress.IsIndeterminate = true;
        try
        {
            Directory.CreateDirectory(dir);
            Text("Message", "Verifying the desktop package…", Accent);
            var file = await Task.Run(() => Extract("Alynt.msi", dir, Build.Hash));
            bool skipCamera = CameraReady() && Registry.GetValue(Settings, "CameraOwned", null) == null;
            bool repair = MsiQueryProductState(Build.Product) == 5;
            var arguments = "/i \"" + file + "\" /passive /norestart" + (skipCamera ? " SKIPCAMERA=1" : "") +
                Selection(destination, shortcut, repair) +
                " /L*V \"" + Path.Combine(Path.GetTempPath(), "Alynt-" + Guid.NewGuid().ToString("N") + ".log") + "\"";
            Text("Message", "Installing Alynt. Approve the Windows permission prompt to continue.");
            int result = await Task.Run(() => Run(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), arguments, true));
            if (result != 0 && result != 3010)
                throw new InvalidOperationException(result == 1602 ? "Installation canceled." : "Windows Installer returned " + result + ". See Alynt-*.log in your temporary folder.");
            if (Installed() != Target) throw new InvalidOperationException("Windows could not confirm installation. Run Setup again.");
            if (!string.Equals(PreviousFolder(), destination, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Path.Combine(destination, "Alynt.Desktop.exe")))
                throw new IOException("Windows could not confirm the selected installation folder.");
            Text("Desktop", "Installed", Good);
            Components();
            bool reboot = result == 3010;
            if (!CablePresent())
            {
                Text("Message", "Choose Install Driver in VB-Audio Setup. You may need to restart Windows.");
                await Task.Run(() => {
                    var pack = Extract("Cable.zip", dir, CableHash);
                    var vendor = Path.Combine(dir, "VB-Audio");
                    ZipFile.ExtractToDirectory(pack, vendor);
                    Run(Path.Combine(vendor, "VBCABLE_Setup_x64.exe"), "", true);
                });
                reboot = true;
                if (!CablePresent()) throw new InvalidOperationException("Alynt is installed. VB-CABLE was not detected. Retry or restart Windows and run Setup again.");
            }
            Components();
            ShowOptions(false);
            Text("Desktop", "Installed", Good);
            Text("Headline", "Alynt installed");
            Text("Summary", "Open Alynt from the Start menu and enter the IP shown on your phone.");
            var commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            bool shortcutMissing = shortcut && !File.Exists(Path.Combine(commonDesktop, "Alynt.lnk"));
            Text("Message", !CameraReady() ? "Camera registration needs attention. Restart Windows and run Repair." :
                shortcutMissing ? "Windows could not confirm the desktop shortcut. Open Alynt from Start or run Repair." :
                reboot ? "Restart Windows to finish setting up your devices." :
                !CableReady() ? "Enable CABLE Input and CABLE Output in Windows Sound settings." :
                "Use CABLE Output as your microphone. Keep your usual speakers as the default output.",
                !CameraReady() || shortcutMissing || !CableReady() ? Warning : Good);
            done = true;
            progress.Value = 100;
            go.Content = "Finish";
            cancel.Visibility = Visibility.Hidden;
        }
        catch (Exception ex)
        {
            ShowOptions(Installed() <= Target);
            Text("Message", ex.Message, Warning);
        }
        finally
        {
            busy = false;
            progress.IsIndeterminate = false;
            go.IsEnabled = done || Installed() <= Target;
            cancel.IsEnabled = back.IsEnabled = true;
            ((FrameworkElement)window.FindName("Options")).IsEnabled = true;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    void Verify(string path)
    {
        using (var msi = Resource("Alynt.msi"))
        using (var cable = Resource("Cable.zip"))
            if (Hash(msi) != Build.Hash || Hash(cable) != CableHash) throw new InvalidDataException();
        if (ActionFor(null) != "Install" || ActionFor(new Version(1,0,0)) != "Update" ||
            ActionFor(Target) != "Repair" || !ActionFor(new Version(255,0,0)).StartsWith("Newer"))
            throw new InvalidDataException("Version comparison failed.");
        if (InParent(@"D:\My Apps") != @"D:\My Apps\Alynt" ||
            InParent(@"D:\Apps\Alynt") != @"D:\Apps\Alynt" ||
            !Selection(@"D:\Apps 2\My Alynt\", true, false).Contains("INSTALLFOLDER=\"D:\\Apps 2\\My Alynt\" ADDLOCAL=Main,DesktopLink") ||
            !Selection(@"D:\Apps\Alynt", false, false).Contains("REMOVE=DesktopLink"))
            throw new InvalidDataException("Setup selection check failed.");
        foreach (var invalid in new [] { @"D:\", @"..\Apps", @"C:\foo\..\bar", @"\\host\share", "D:\\bad\"input", @"D:\nul" })
        {
            try { Normalize(invalid); throw new InvalidDataException("Unsafe path accepted."); }
            catch (ArgumentException) { }
        }
        if (Normalize(@"D:\Games\Capture tools\Alynt\") != @"D:\Games\Capture tools\Alynt" ||
            !Selection(@"D:\Apps\Alynt", false, true).Contains("REMOVE=DesktopLink REINSTALL=Main") ||
            !Selection(@"D:\Apps\Alynt", true, true).Contains("ADDLOCAL=Main,DesktopLink REINSTALL=Main"))
            throw new InvalidDataException("Repair options check failed.");
        if (Installed() == null && desktopCheck.IsChecked != true) throw new InvalidDataException("Missing default shortcut.");
        Render(path);
        ShowOptions(true);
        if (!choosing || back.Visibility != Visibility.Visible) throw new InvalidDataException("Navigation failed.");
        Render(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), "Setup-options.png"));
        ShowOptions(false);
        if (choosing) throw new InvalidDataException("Back navigation failed.");
    }

    void Render(string path)
    {
        var root = (Border)window.FindName("CanvasRoot");
        root.Measure(new Size(560,552));
        root.Arrange(new Rect(0,0,560,552));
        root.UpdateLayout();
        var bmp = new RenderTargetBitmap(560,552,96,96,PixelFormats.Pbgra32);
        bmp.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using (var output = File.Create(path)) png.Save(output);
    }

    [STAThread]
    static int Main(string[] args)
    {
        bool verify = args.Length == 2 && args[0] == "--verify";
        try
        {
            using (var mutex = new Mutex(true, @"Local\Alynt.Setup", out var owns))
            {
                if (!owns) return 2;
                var app = new Application();
                var setup = new Setup();
                if (verify) setup.Verify(args[1]);
                else app.Run(setup.window);
                return 0;
            }
        }
        catch (Exception ex)
        {
            if (verify) Console.Error.WriteLine(ex);
            else MessageBox.Show(ex.Message, "Alynt Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
