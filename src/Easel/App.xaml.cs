using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace Easel;

public partial class App : Application
{
    private static Mutex? _instanceMutex;

    private void OnStartup(object sender, StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;

        int check = Array.IndexOf(e.Args, "--selfcheck");
        bool diagnostic = check >= 0 && check + 1 < e.Args.Length;
        var files = e.Args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).Where(a => !diagnostic || a != e.Args[check + 1])
            .Select(ToFullPath).ToArray();

        // One window per user session: a second launch (double-clicking another file, "Open with")
        // hands its files to the window that is already open and exits.
        if (!diagnostic && !e.Args.Contains("--new-instance"))
        {
            _instanceMutex = new Mutex(true, @"Local\Easel.SingleInstance", out bool first);
            if (!first)
            {
                _instanceMutex.Dispose();
                _instanceMutex = null;
                if (SendToRunningInstance(files)) { Shutdown(); return; }
                // The other instance did not answer (still starting, or stuck): carry on as a normal window.
            }
        }

        // Kick off CLI file decode on a background thread in parallel with WPF window construction!
        Task<Easel.MainWindow.PreloadedFile[]>? preload = !diagnostic && files.Length > 0
            ? Task.Run(() => Easel.MainWindow.PreloadFiles(files))
            : null;

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        if (diagnostic)
        {
            // Diagnostic mode: drive the editor through its features, write screenshots and a report, then exit.
            string dir = e.Args[check + 1];
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => window.RunSelfCheck(dir));
            return;
        }
        if (_instanceMutex != null) StartPipeServer(window);
        // Files passed on the command line: double-clicked projects, "Open with", drag onto the exe.
        if (preload != null)
            window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => window.ApplyPreloadedFiles(preload, asLayers: false));
        if (e.Args.Contains("--sample"))
            window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => window.AddDoc(Easel.MainWindow.MakeSampleDoc()));
    }

    private static string ToFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    /// <summary>A bug in one command must not take the user's open documents down with it.</summary>
    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (MainWindow is MainWindow w) w.ReportError(e.Exception);
    }

    /* ---------- single instance ---------- */

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int dwProcessId, out uint pSessionId);

    /// <summary>Unique per user and login session; uses FNV-1a to avoid loading bcrypt.dll / CNG on cold start.</summary>
    private static string PipeName()
    {
        string user = Environment.UserDomainName + "\\" + Environment.UserName;
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < user.Length; i++)
        {
            hash ^= user[i];
            hash *= 1099511628211UL;
        }
        uint sid = ProcessIdToSessionId(Environment.ProcessId, out uint s) ? s : 0;
        return $"Easel.Open.{sid}.{hash:X16}";
    }

    private static bool SendToRunningInstance(string[] files)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName(), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(2000);
            AllowSetForegroundWindow(-1); // let the running window come to the front
            using var w = new StreamWriter(pipe, new UTF8Encoding(false));
            foreach (string f in files) w.WriteLine(f);
            w.Flush();
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void StartPipeServer(MainWindow window)
    {
        var thread = new Thread(() =>
        {
            string name = PipeName();
            while (true)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    pipe.WaitForConnection();
                    using var r = new StreamReader(pipe, Encoding.UTF8);
                    var files = new List<string>();
                    while (r.ReadLine() is { } line && files.Count < 500)
                        if (line.Length > 0) files.Add(line);
                    window.Dispatcher.BeginInvoke(() =>
                    {
                        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                        window.Activate();
                        SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle);
                        if (files.Count > 0) window.OpenPaths(files, asLayers: false);
                    });
                }
                catch (IOException) { /* a client went away mid-message; wait for the next one */ }
                catch (Exception ex) when (ex is UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException)
                {
                    return; // cannot serve the pipe; the app still works, just without hand-over
                }
            }
        }) { IsBackground = true, Name = "Easel hand-over" };
        thread.Start();
    }
}
