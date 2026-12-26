// Written for C# 5 so it also compiles with the csc.exe that ships with Windows.
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Markup;

static class AppStyle
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    /// <summary>
    /// Loads the styles from an embedded resource named AppStyle.xaml. Call before parsing any window.
    /// Apps built with MSBuild can merge AppStyle.xaml in App.xaml instead.
    /// </summary>
    public static void Load(Application app)
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppStyle.xaml"))
        {
            if (stream == null) throw new InvalidOperationException("AppStyle.xaml is not embedded in this app.");
            app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(stream));
        }
    }

    /// <summary>Makes the standard title bar match the window. Call once per window, before showing it.</summary>
    public static void DarkTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        int dark = 1, background = 0x1A1818; // 0x00BBGGRR, the Bg colour
        DwmSetWindowAttribute(handle, 20, ref dark, 4);
        DwmSetWindowAttribute(handle, 35, ref background, 4); // Windows 11 only; ignored on Windows 10
    }
}
