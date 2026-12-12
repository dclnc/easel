using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace EaselSetup
{
    /// <summary>
    /// Installer and uninstaller for Easel.
    ///
    ///   Easel-Setup.exe             install (or update) with a small window
    ///   Easel-Setup.exe /quiet      install without any window; exit code 0 = done
    ///   Uninstall.exe [/quiet]      remove the app
    ///
    /// Everything is per user: files go to %LOCALAPPDATA%\Programs\Easel and settings to
    /// HKEY_CURRENT_USER, so no administrator rights are involved.
    /// </summary>
    internal static class Product
    {
        public const string Name = "Easel";
        public const string Exe = "Easel.exe";
        public const string Uninstaller = "Uninstall.exe";
        public const string ProgId = "Easel.Project";
        public const string ProjectExt = ".ppee";
        public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Easel";
        public const string AppPathKey = @"Software\Microsoft\Windows\CurrentVersion\App Paths\Easel.exe";
        public const string ClassesKey = @"Software\Classes";

        public static readonly string[] OpenWithTypes =
        {
            ".ppee", ".png", ".jpg", ".jpeg", ".jfif", ".gif", ".webp", ".bmp", ".svg", ".ico", ".tif", ".tiff", ".avif", ".heic", ".heif",
        };

        public static string Version
        {
            get { return Assembly.GetExecutingAssembly().GetName().Version.ToString(3); }
        }

        public static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Name); }
        }

        public static string StartMenuLink
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk"); }
        }

        public static string DesktopLink
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Name + ".lnk"); }
        }
    }

    internal sealed class AppRunningException : Exception
    {
        public AppRunningException() : base("Easel is running. Close it and try again.") { }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool quiet = args.Any(a => Is(a, "/quiet") || Is(a, "/silent") || Is(a, "/S"));
            string uninstallDir = null;
            for (int i = 0; i + 1 < args.Length; i++)
                if (Is(args[i], "/uninstall-dir")) uninstallDir = args[i + 1];

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                if (uninstallDir != null) return Uninstaller.Run(uninstallDir, quiet);
                if (!Installer.HasPayload) return Uninstaller.Relaunch(quiet);
                if (quiet)
                {
                    Installer.Install(new InstallOptions(), null);
                    return 0;
                }
                using (var form = new SetupForm())
                {
                    Application.Run(form);
                    return form.ExitCode;
                }
            }
            catch (Exception ex)
            {
                if (!quiet) MessageBox.Show(ex.Message, Product.Name + " Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        private static bool Is(string arg, string name)
        {
            return string.Equals(arg, name, StringComparison.OrdinalIgnoreCase) || string.Equals(arg, "-" + name.Substring(1), StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class InstallOptions
    {
        public bool DesktopShortcut;
        public bool AssociateProjects = true;
    }

    internal static class Installer
    {
        private const string PayloadName = "payload.zip";

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileTime(SafeFileHandle hFile, IntPtr creationTime, IntPtr lastAccessTime, ref long lastWriteTime);

        public static bool HasPayload
        {
            get { return Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains(PayloadName); }
        }

        public static bool IsInstalled
        {
            get { return File.Exists(Path.Combine(Product.InstallDir, Product.Exe)); }
        }

        /// <summary>Throws if the app's program file is in use, which means the app is open.</summary>
        public static void EnsureNotRunning(string dir)
        {
            string exe = Path.Combine(dir, Product.Exe);
            if (!File.Exists(exe)) return;
            try
            {
                using (File.Open(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
            catch (IOException) { throw new AppRunningException(); }
            catch (UnauthorizedAccessException) { throw new AppRunningException(); }
        }

        private sealed class ExtractItem
        {
            public int Index;
            public string Target;
            public long LastWriteFileTime;
        }

        /// <param name="progress">Called with 0..100 and a short status; may be null.</param>
        public static void Install(InstallOptions options, Action<int, string> progress)
        {
            string dir = Product.InstallDir;
            string root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            EnsureNotRunning(dir);

            // Old copies that an earlier, interrupted update left next to the install folder.
            DeleteStaleOldFolders(dir);

            // An update replaces the previous version's files, so nothing stale is left behind.
            // The old folder is deleted in the background while the new files are copied.
            Task clearing = null;
            if (IsInstalled)
            {
                if (progress != null) progress(0, "Removing the previous version…");
                clearing = ClearDirectory(dir);
            }
            Directory.CreateDirectory(dir);

            Assembly asm = Assembly.GetExecutingAssembly();
            long total = 1;
            var fileItems = new List<ExtractItem>(256);
            var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { dir.TrimEnd(Path.DirectorySeparatorChar) };

            // Validate archive paths and pre-create all directories once on the main thread.
            using (Stream payload = asm.GetManifestResourceStream(PayloadName))
            using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
            {
                long sum = 0;
                for (int i = 0; i < zip.Entries.Count; i++)
                {
                    var entry = zip.Entries[i];
                    string target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
                    // Never write outside the install folder, whatever the archive says.
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The installer package is damaged.");
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                    {
                        string d = target.TrimEnd(Path.DirectorySeparatorChar);
                        if (createdDirs.Add(d)) Directory.CreateDirectory(d);
                        continue;
                    }
                    string parent = Path.GetDirectoryName(target);
                    if (parent != null && createdDirs.Add(parent)) Directory.CreateDirectory(parent);
                    sum += entry.Length;
                    fileItems.Add(new ExtractItem
                    {
                        Index = i,
                        Target = target,
                        LastWriteFileTime = entry.LastWriteTime.UtcDateTime.ToFileTimeUtc(),
                    });
                }
                total = Math.Max(1, sum);
            }

            // Extract files in parallel (<= 8 workers), each with its own zero-copy manifest stream & reusable buffer.
            long installed = 0;
            int lastPct = -1;
            int workerCount = Math.Min(8, Math.Max(1, Math.Min(Environment.ProcessorCount, fileItems.Count)));
            var queue = new ConcurrentQueue<ExtractItem>(fileItems);
            Exception firstError = null;

            var tasks = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                tasks[w] = Task.Run(() =>
                {
                    var buffer = new byte[1 << 18];
                    using (Stream payload = asm.GetManifestResourceStream(PayloadName))
                    using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
                    {
                        ExtractItem item;
                        while (Volatile.Read(ref firstError) == null && queue.TryDequeue(out item))
                        {
                            try
                            {
                                var entry = zip.Entries[item.Index];
                                using (var src = entry.Open())
                                using (var dst = new FileStream(item.Target, FileMode.Create, FileAccess.Write, FileShare.None, 4096))
                                {
                                    int n;
                                    while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                                    {
                                        dst.Write(buffer, 0, n);
                                        long cur = Interlocked.Add(ref installed, n);
                                        if (progress != null)
                                        {
                                            int pct = (int)(cur * 96 / total);
                                            int prev = Volatile.Read(ref lastPct);
                                            if (pct > prev && Interlocked.CompareExchange(ref lastPct, pct, prev) == prev)
                                                progress(pct, "Copying files…");
                                        }
                                    }
                                    dst.Flush();
                                    long ft = item.LastWriteFileTime;
                                    SetFileTime(dst.SafeFileHandle, IntPtr.Zero, IntPtr.Zero, ref ft);
                                }
                            }
                            catch (Exception ex)
                            {
                                Interlocked.CompareExchange(ref firstError, ex, null);
                            }
                        }
                    }
                });
            }
            Task.WaitAll(tasks);
            // Finish removing the previous version before we return: the process may exit right after.
            if (clearing != null) clearing.Wait();
            if (firstError != null) throw firstError;

            if (progress != null) progress(97, "Creating shortcuts…");
            string exe = Path.Combine(dir, Product.Exe);
            Shell.CreateShortcut(Product.StartMenuLink, exe, dir, "Edit images with layers, selections, brushes and filters");
            if (options.DesktopShortcut) Shell.CreateShortcut(Product.DesktopLink, exe, dir, "Edit images with layers, selections, brushes and filters");

            if (progress != null) progress(98, "Registering…");
            Register(dir, exe, installed, options);
            Shell.NotifyAssociationsChanged();
            if (progress != null) progress(100, "Done");
        }

        private static void Register(string dir, string exe, long bytes, InstallOptions options)
        {
            string open = "\"" + exe + "\" \"%1\"";
            string uninstall = "\"" + Path.Combine(dir, Product.Uninstaller) + "\"";

            using (var k = Registry.CurrentUser.CreateSubKey(Product.UninstallKey))
            {
                k.SetValue("DisplayName", Product.Name);
                k.SetValue("DisplayVersion", Product.Version);
                k.SetValue("DisplayIcon", exe + ",0");
                k.SetValue("Publisher", "Easel");
                k.SetValue("InstallLocation", dir);
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                k.SetValue("UninstallString", uninstall);
                k.SetValue("QuietUninstallString", uninstall + " /quiet");
                k.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, bytes / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            using (var k = Registry.CurrentUser.CreateSubKey(Product.AppPathKey))
            {
                k.SetValue("", exe);
                k.SetValue("Path", dir);
            }

            // "Open with › Easel" for images; this does not take over anyone's default image viewer.
            using (var k = Registry.CurrentUser.CreateSubKey(Product.ClassesKey + @"\Applications\" + Product.Exe))
            {
                k.SetValue("FriendlyAppName", Product.Name);
                using (var cmd = k.CreateSubKey(@"shell\open\command")) cmd.SetValue("", open);
                using (var types = k.CreateSubKey("SupportedTypes"))
                    foreach (string ext in Product.OpenWithTypes) types.SetValue(ext, "");
            }

            // Easel's own project files open in Easel.
            using (var k = Registry.CurrentUser.CreateSubKey(Product.ClassesKey + @"\" + Product.ProgId))
            {
                k.SetValue("", "Easel Project");
                using (var icon = k.CreateSubKey("DefaultIcon")) icon.SetValue("", exe + ",0");
                using (var cmd = k.CreateSubKey(@"shell\open\command")) cmd.SetValue("", open);
            }
            using (var k = Registry.CurrentUser.CreateSubKey(Product.ClassesKey + @"\" + Product.ProjectExt))
            {
                using (var with = k.CreateSubKey("OpenWithProgids")) with.SetValue(Product.ProgId, "");
                if (options.AssociateProjects) k.SetValue("", Product.ProgId);
            }
        }

        private const string OldSuffix = ".old-";

        /// <summary>
        /// Remove the previous install. The folder is renamed aside and deleted in the background
        /// (the returned task, which the caller must wait for); if it cannot be renamed, its
        /// contents are deleted in place and the result is null.
        /// </summary>
        public static Task ClearDirectory(string dir)
        {
            string trimmed = dir.TrimEnd(Path.DirectorySeparatorChar);
            string trash = trimmed + OldSuffix + Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                Directory.Move(trimmed, trash);
                return Task.Run(() => DeleteTreeBestEffort(trash));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            foreach (string f in Directory.GetFiles(dir))
            {
                if ((File.GetAttributes(f) & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(f, FileAttributes.Normal);
                File.Delete(f);
            }
            foreach (string d in Directory.GetDirectories(dir)) Directory.Delete(d, true);
            return null;
        }

        /// <summary>Delete "&lt;install folder&gt;.old-xxxxxxxx" siblings left by an update that was cut short.</summary>
        public static void DeleteStaleOldFolders(string dir)
        {
            try
            {
                string trimmed = dir.TrimEnd(Path.DirectorySeparatorChar);
                string parent = Path.GetDirectoryName(trimmed);
                if (parent == null || !Directory.Exists(parent)) return;
                string prefix = Path.GetFileName(trimmed) + OldSuffix;
                foreach (string d in Directory.GetDirectories(parent, prefix + "*"))
                {
                    string tail = Path.GetFileName(d).Substring(prefix.Length);
                    if (tail.Length == 8 && tail.All(Uri.IsHexDigit)) DeleteTreeBestEffort(d);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void DeleteTreeBestEffort(string dir)
        {
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if ((File.GetAttributes(f) & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(f, FileAttributes.Normal);
                    }
                    catch { }
                }
                Directory.Delete(dir, true);
            }
            catch { }
        }
    }

    internal static class Uninstaller
    {
        /// <summary>
        /// A program cannot delete its own folder while it runs from it, so the uninstaller copies
        /// itself to the temp folder and continues from there.
        /// </summary>
        public static int Relaunch(bool quiet)
        {
            string self = Assembly.GetExecutingAssembly().Location;
            string dir = Path.GetDirectoryName(self);
            if (!File.Exists(Path.Combine(dir, Product.Exe)))
                throw new InvalidOperationException("Run this from the folder Easel is installed in.");
            string copy = Path.Combine(Path.GetTempPath(), "Easel-Uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
            File.Copy(self, copy, true);
            Process.Start(new ProcessStartInfo(copy, "/uninstall-dir \"" + dir + "\"" + (quiet ? " /quiet" : "")) { UseShellExecute = false });
            return 0;
        }

        public static int Run(string dir, bool quiet)
        {
            dir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
            // Only ever remove a folder that really is an Easel install.
            bool looksRight = Directory.Exists(dir) && File.Exists(Path.Combine(dir, Product.Exe)) && File.Exists(Path.Combine(dir, Product.Uninstaller)) &&
                              string.Equals(Path.GetFileName(dir), Product.Name, StringComparison.OrdinalIgnoreCase);
            if (!looksRight)
            {
                if (!quiet) MessageBox.Show("Easel was not found in:\n" + dir, "Uninstall Easel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DeleteSelfLater();
                return 1;
            }
            if (!quiet && MessageBox.Show("Remove Easel from this computer?\n\nYour images and projects are not touched.", "Uninstall Easel",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            {
                DeleteSelfLater();
                return 2;
            }

            while (true)
            {
                try
                {
                    Installer.EnsureNotRunning(dir);
                    break;
                }
                catch (AppRunningException ex)
                {
                    if (quiet || MessageBox.Show(ex.Message, "Uninstall Easel", MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry)
                    {
                        DeleteSelfLater();
                        return 2;
                    }
                }
            }

            Remove(Product.StartMenuLink, dir);
            Remove(Product.DesktopLink, dir);
            Unregister();
            Shell.NotifyAssociationsChanged();

            // The copy of the uninstaller that started us may still be closing; give it a moment.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(dir, true);
                    break;
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                    if (attempt >= 20)
                    {
                        if (!quiet) MessageBox.Show("Some files could not be removed:\n" + dir + "\n\n" + ex.Message, "Uninstall Easel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        DeleteSelfLater();
                        return 1;
                    }
                    Thread.Sleep(250);
                }
            }
            Installer.DeleteStaleOldFolders(dir);
            if (!quiet) MessageBox.Show("Easel was removed.", "Uninstall Easel", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DeleteSelfLater();
            return 0;
        }

        /// <summary>Delete a shortcut, but only if it points into the folder being removed.</summary>
        private static void Remove(string link, string dir)
        {
            try
            {
                if (!File.Exists(link)) return;
                string target = Shell.ShortcutTarget(link);
                if (target == null || target.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) File.Delete(link);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void Unregister()
        {
            Registry.CurrentUser.DeleteSubKeyTree(Product.UninstallKey, false);
            Registry.CurrentUser.DeleteSubKeyTree(Product.AppPathKey, false);
            Registry.CurrentUser.DeleteSubKeyTree(Product.ClassesKey + @"\Applications\" + Product.Exe, false);
            Registry.CurrentUser.DeleteSubKeyTree(Product.ClassesKey + @"\" + Product.ProgId, false);
            using (var k = Registry.CurrentUser.OpenSubKey(Product.ClassesKey + @"\" + Product.ProjectExt, true))
            {
                if (k == null) return;
                if (string.Equals(k.GetValue("") as string, Product.ProgId, StringComparison.OrdinalIgnoreCase)) k.DeleteValue("", false);
                using (var with = k.OpenSubKey("OpenWithProgids", true))
                    if (with != null) with.DeleteValue(Product.ProgId, false);
            }
            // Drop the extension key altogether if nothing else is registered under it.
            using (var k = Registry.CurrentUser.OpenSubKey(Product.ClassesKey + @"\" + Product.ProjectExt))
            {
                if (k == null) return;
                bool empty = k.ValueCount == 0 && k.GetSubKeyNames().All(n =>
                {
                    using (var s = k.OpenSubKey(n)) return s != null && s.ValueCount == 0 && s.SubKeyCount == 0;
                });
                if (!empty) return;
            }
            Registry.CurrentUser.DeleteSubKeyTree(Product.ClassesKey + @"\" + Product.ProjectExt, false);
        }

        /// <summary>Remove the temporary copy of the uninstaller a few seconds after it exits.</summary>
        private static void DeleteSelfLater()
        {
            string self = Assembly.GetExecutingAssembly().Location;
            if (!self.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 4 127.0.0.1 >nul & del /f /q \"" + self + "\"")
                {
                    CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    internal static class Shell
    {
        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkCoClass { }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        public static void NotifyAssociationsChanged()
        {
            SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Direct COM IShellLinkW shortcut creation (avoids loading Microsoft.CSharp DLR / WScript.Shell).</summary>
        public static void CreateShortcut(string link, string target, string workDir, string description)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(link));
            var sl = (IShellLinkW)new ShellLinkCoClass();
            try
            {
                sl.SetPath(target);
                sl.SetWorkingDirectory(workDir);
                sl.SetDescription(description);
                sl.SetIconLocation(target, 0);
                ((IPersistFile)sl).Save(link, false);
            }
            finally { Marshal.FinalReleaseComObject(sl); }
        }

        /// <summary>Direct COM IShellLinkW shortcut target read (avoids loading DLR on uninstall).</summary>
        public static string ShortcutTarget(string link)
        {
            try
            {
                var sl = (IShellLinkW)new ShellLinkCoClass();
                try
                {
                    ((IPersistFile)sl).Load(link, 0);
                    var sb = new StringBuilder(1024);
                    sl.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                    return sb.Length > 0 ? sb.ToString() : null;
                }
                finally { Marshal.FinalReleaseComObject(sl); }
            }
            catch (COMException) { return null; }
        }
    }

    internal sealed class SetupForm : Form
    {
        private static readonly Color Back = Color.FromArgb(0x2b, 0x2d, 0x31), Panel = Color.FromArgb(0x1e, 0x1f, 0x22),
            Fore = Color.FromArgb(0xdc, 0xdd, 0xe0), Muted = Color.FromArgb(0x9a, 0x9d, 0xa4), Accent = Color.FromArgb(0x2f, 0x8a, 0xe0);

        private readonly CheckBox _desktop, _associate, _launch;
        private readonly ProgressBar _bar;
        private readonly Label _status;
        private readonly Button _go, _cancel;
        private readonly Font _bodyFont, _titleFont;
        private readonly Icon _appIcon;
        private readonly Bitmap _logoBitmap;
        private bool _busy, _done;

        public int ExitCode = 2;

        public SetupForm()
        {
            bool update = Installer.IsInstalled;
            Text = Product.Name + " Setup";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(500, 330);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Back;
            ForeColor = Fore;
            _bodyFont = new Font("Segoe UI", 9.5F);
            _titleFont = new Font("Segoe UI Semibold", 20F);
            Font = _bodyFont;
            _appIcon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            Icon = _appIcon;

            var logo = new PictureBox { Location = new Point(28, 26), Size = new Size(72, 72), SizeMode = PictureBoxSizeMode.Zoom };
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"))
                if (s != null)
                    using (var img = Image.FromStream(s))
                        logo.Image = _logoBitmap = new Bitmap(img);
            Controls.Add(logo);

            Controls.Add(new Label { Text = Product.Name, Font = _titleFont, Location = new Point(116, 24), AutoSize = true });
            Controls.Add(new Label { Text = "Version " + Product.Version + "  ·  image editor", ForeColor = Muted, Location = new Point(120, 68), AutoSize = true });

            Controls.Add(new Label
            {
                Text = (update ? "This updates the copy of Easel installed for your account in:" : "Easel will be installed for your account only, in:") + "\n" + Product.InstallDir +
                       "\nNo administrator rights are needed.",
                ForeColor = Muted, Location = new Point(28, 118), Size = new Size(446, 58),
            });

            _desktop = Check("Add a shortcut to the desktop", new Point(30, 184), File.Exists(Product.DesktopLink));
            _associate = Check("Open Easel project files (.ppee) with Easel", new Point(30, 210), true);
            _launch = Check("Open Easel when setup finishes", new Point(30, 236), true);

            _bar = new ProgressBar { Location = new Point(28, 188), Size = new Size(444, 14), Visible = false, Style = ProgressBarStyle.Continuous };
            Controls.Add(_bar);
            _status = new Label { Location = new Point(28, 210), Size = new Size(444, 44), ForeColor = Muted, Visible = false };
            Controls.Add(_status);

            var footer = new System.Windows.Forms.Panel { Dock = DockStyle.Bottom, Height = 58, BackColor = Panel };
            Controls.Add(footer);
            _cancel = Button("Cancel", false);
            _cancel.Location = new Point(378, 13);
            _cancel.Click += (s, e) => Close();
            footer.Controls.Add(_cancel);
            _go = Button(update ? "Update" : "Install", true);
            _go.Location = new Point(268, 13);
            _go.Click += OnGo;
            footer.Controls.Add(_go);
            AcceptButton = _go;
            CancelButton = _cancel;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _logoBitmap?.Dispose();
                _appIcon?.Dispose();
                _titleFont?.Dispose();
                _bodyFont?.Dispose();
            }
            base.Dispose(disposing);
        }

        private CheckBox Check(string text, Point at, bool on)
        {
            var c = new CheckBox { Text = text, Location = at, AutoSize = true, Checked = on, FlatStyle = FlatStyle.Standard, ForeColor = Fore };
            Controls.Add(c);
            return c;
        }

        private static Button Button(string text, bool primary)
        {
            var b = new Button
            {
                Text = text, Size = new Size(100, 32), FlatStyle = FlatStyle.Flat, ForeColor = primary ? Color.White : Fore,
                BackColor = primary ? Accent : Color.FromArgb(0x40, 0x42, 0x49), UseVisualStyleBackColor = false,
            };
            b.FlatAppearance.BorderSize = 0;
            return b;
        }

        private async void OnGo(object sender, EventArgs e)
        {
            if (_done)
            {
                if (_launch.Checked) Launch();
                Close();
                return;
            }
            if (_busy) return;
            _busy = true;
            _go.Enabled = _cancel.Enabled = false;
            _desktop.Visible = _associate.Visible = false;
            _launch.Visible = false;
            _bar.Value = 0;
            _status.ForeColor = Muted;
            _status.Text = "";
            _bar.Visible = _status.Visible = true;
            var options = new InstallOptions { DesktopShortcut = _desktop.Checked, AssociateProjects = _associate.Checked };
            int shown = -1;
            Action<int, string> progress = (pct, text) =>
            {
                if (pct == shown) return; // the copy loop reports far more often than the bar can move
                shown = pct;
                BeginInvoke((Action)(() =>
                {
                    _bar.Value = Math.Max(0, Math.Min(100, pct));
                    _status.Text = text;
                }));
            };
            try
            {
                await Task.Run(() => Installer.Install(options, progress));
                _done = true;
                ExitCode = 0;
                _bar.Value = 100;
                _status.Text = "Easel is installed. You can find it in the Start menu.";
                _launch.Location = new Point(30, 252);
                _launch.Visible = true;
                _go.Text = "Finish";
                _go.Enabled = true;
                _cancel.Visible = false;
                _go.Location = new Point(378, 13);
                _go.Focus();
            }
            catch (Exception ex)
            {
                ExitCode = 1;
                _status.ForeColor = Color.FromArgb(0xff, 0x8a, 0x80);
                _status.Text = ex is AppRunningException ? ex.Message : "Setup could not finish: " + ex.Message;
                _go.Text = "Try again";
                _go.Enabled = _cancel.Enabled = true;
            }
            finally { _busy = false; }
        }

        private static void Launch()
        {
            try { Process.Start(new ProcessStartInfo(Path.Combine(Product.InstallDir, Product.Exe)) { UseShellExecute = true, WorkingDirectory = Product.InstallDir }); }
            catch (System.ComponentModel.Win32Exception) { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy) e.Cancel = true; // never leave a half-copied install behind
            base.OnFormClosing(e);
        }
    }
}
