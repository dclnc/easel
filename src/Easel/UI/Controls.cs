using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Easel.Core;

namespace Easel.UI;

public static class AppInfo
{
    /// <summary>The product name shown in the UI. Tentative, so it lives in exactly one place.</summary>
    public const string Name = "Easel";
    public static readonly string Version = typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "2.1.1";
}

public sealed record SelectChoice(string Value, string Label)
{
    /// <summary>What a closed drop-down shows.</summary>
    public override string ToString() => Label;
}

public static class UiKit
{
    private static readonly Dictionary<string, Brush> BrushCache = [];
    private static readonly Dictionary<string, Style> StyleCache = [];

    public static Brush Brush(string key)
    {
        if (BrushCache.TryGetValue(key, out var b)) return b;
        b = (Brush)Application.Current.Resources[key];
        BrushCache[key] = b;
        return b;
    }

    public static Style Style(string key)
    {
        if (StyleCache.TryGetValue(key, out var s)) return s;
        s = (Style)Application.Current.Resources[key];
        StyleCache[key] = s;
        return s;
    }

    /// <summary>The label column of a row. It grows to fit, and all rows of a dialog share the widest, so they stay lined up.</summary>
    internal static ColumnDefinition LabelColumn() => new() { Width = GridLength.Auto, MinWidth = 96, SharedSizeGroup = "Label" };

    public static TextBlock Label(string text, bool muted = true) => new()
    {
        Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush(muted ? "Muted" : "Text"),
    };

    /// <summary>Virtualized ComboBox bound via ItemsSource + DisplayMemberPath (keeps VirtualizingStackPanel active).</summary>
    public static ComboBox Select((string Value, string Label)[] options, string value, Action<string>? onChange = null)
    {
        var items = new SelectChoice[options.Length];
        for (int i = 0; i < options.Length; i++) items[i] = new SelectChoice(options[i].Value, options[i].Label);
        var cb = new ComboBox { ItemsSource = items, DisplayMemberPath = nameof(SelectChoice.Label) };
        SetValue(cb, value);
        if (onChange != null) cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is SelectChoice c) onChange(c.Value); };
        return cb;
    }

    public static string Value(ComboBox cb) => (cb.SelectedItem as SelectChoice)?.Value ?? "";

    public static void SetValue(ComboBox cb, string value)
    {
        if (cb.ItemsSource is SelectChoice[] arr)
        {
            for (int i = 0; i < arr.Length; i++)
                if (arr[i].Value == value) { cb.SelectedIndex = i; return; }
            return;
        }
        foreach (var item in cb.Items)
            if (item is SelectChoice c && c.Value == value) { cb.SelectedItem = c; return; }
    }

    public static CheckBox Check(string label, bool on, Action<bool>? onChange = null)
    {
        var c = new CheckBox { Content = label, IsChecked = on };
        if (onChange != null) { c.Checked += (_, _) => onChange(true); c.Unchecked += (_, _) => onChange(false); }
        return c;
    }

    public static Button Button(string label, Action onClick, string? style = null)
    {
        var b = new Button { Content = label };
        if (style != null) b.Style = Style(style);
        b.Click += (_, _) => onClick();
        return b;
    }

    public static Button IconButton(string icon, string tip, Action onClick, double size = 16)
    {
        var b = new Button { Content = Icons.Make(icon, size), ToolTip = tip, Style = Style("IconButton"), Focusable = false };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => onClick();
        return b;
    }

    public static string Num(double v) => Math.Abs(v - Math.Round(v)) < 1e-9
        ? Math.Round(v).ToString(CultureInfo.InvariantCulture)
        : v.ToString("0.##", CultureInfo.InvariantCulture);

    public static bool TryNum(string? s, out double v) =>
        double.TryParse((s ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);
}

/// <summary>A labelled slider with a number box: drag anywhere on the track, type a value, or use the wheel.</summary>
public sealed class RangeRow : Grid
{
    /// <summary>Let the number box reach the right edge when nothing in the group has a unit.</summary>
    internal void HideUnit() => ColumnDefinitions[3].Width = new GridLength(0);

    internal void SetCompactWidth(double track)
    {
        ColumnDefinitions[1].Width = new GridLength(track);
        Margin = new Thickness(0, 0, track < 64 ? 6 : 14, 0);
    }

    private readonly Slider _slider;
    private readonly TextBox _box;
    private readonly double _min, _max, _step;
    private bool _setting, _dirty;

    /// <summary>Fires continuously while the value changes.</summary>
    public event Action<double>? Input;
    /// <summary>Fires once when a change is finished (mouse released, value typed).</summary>
    public event Action<double>? Committed;

    public RangeRow(string label, double min, double max, double step, double value, string unit = "", bool compact = false)
    {
        _min = min; _max = max; _step = step <= 0 ? 1 : step;
        ColumnDefinitions.Add(compact ? new ColumnDefinition { Width = GridLength.Auto } : UiKit.LabelColumn());
        ColumnDefinitions.Add(new ColumnDefinition { Width = compact ? new GridLength(96) : new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = compact ? GridLength.Auto : new GridLength(22) });
        Margin = compact ? new Thickness(0, 0, 14, 0) : new Thickness(0, 4, 0, 4);
        VerticalAlignment = VerticalAlignment.Center;

        var text = UiKit.Label(label);
        text.Margin = new Thickness(0, 0, 8, 0);
        Children.Add(text);

        _slider = new Slider { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Focusable = false };
        SetColumn(_slider, 1);
        Children.Add(_slider);

        _box = new TextBox
        {
            Width = 52, Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(8, 0, 0, 0), Text = UiKit.Num(value),
            HorizontalContentAlignment = HorizontalAlignment.Right, IsUndoEnabled = false,
        };
        SetColumn(_box, 2);
        Children.Add(_box);

        System.Windows.Automation.AutomationProperties.SetName(_slider, label);
        System.Windows.Automation.AutomationProperties.SetName(_box, label);

        var u = UiKit.Label(unit);
        u.Margin = new Thickness(4, 0, 0, 0);
        SetColumn(u, 3);
        Children.Add(u);

        _slider.ValueChanged += (_, e) =>
        {
            if (_setting) return;
            SetBoxText(UiKit.Num(e.NewValue));
            _dirty = true;
            Input?.Invoke(e.NewValue);
        };
        // Direct track handling: press anywhere and drag, instead of having to grab the thumb.
        _slider.PreviewMouseLeftButtonDown += (_, e) => { _slider.CaptureMouse(); FromMouse(e); e.Handled = true; };
        _slider.PreviewMouseMove += (_, e) => { if (_slider.IsMouseCaptured) FromMouse(e); };
        _slider.PreviewMouseLeftButtonUp += (_, e) => { if (_slider.IsMouseCaptured) { _slider.ReleaseMouseCapture(); Commit(); e.Handled = true; } };
        _slider.LostMouseCapture += (_, _) => Commit();
        PreviewMouseWheel += (_, e) =>
        {
            if (!IsMouseOver) return;
            _slider.Value = Snap(_slider.Value + Math.Sign(e.Delta) * _step);
            Commit();
            e.Handled = true;
        };
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { FromBox(); _box.SelectAll(); e.Handled = true; }
            else if (e.Key == Key.Escape) { SetBoxText(UiKit.Num(_slider.Value)); Keyboard.ClearFocus(); e.Handled = true; }
            else if (e.Key is Key.Up or Key.Down)
            {
                _slider.Value = Snap(_slider.Value + (e.Key == Key.Up ? _step : -_step));
                Commit();
                e.Handled = true;
            }
        };
        _box.LostKeyboardFocus += (_, _) => FromBox();
        _box.GotKeyboardFocus += (_, _) => _box.SelectAll();
    }

    private void SetBoxText(string txt)
    {
        if (_box.Text != txt) _box.Text = txt;
    }

    private double Snap(double v) => Math.Clamp(Math.Round((v - _min) / _step) * _step + _min, _min, _max);

    private void FromMouse(MouseEventArgs e)
    {
        const double thumb = 8; // what the round handle adds to the track
        double w = Math.Max(1, _slider.ActualWidth - thumb);
        double t = Math.Clamp((e.GetPosition(_slider).X - thumb / 2) / w, 0, 1);
        _slider.Value = Snap(_min + t * (_max - _min));
    }

    private void FromBox()
    {
        if (UiKit.TryNum(_box.Text, out double v)) _slider.Value = Snap(v);
        SetBoxText(UiKit.Num(_slider.Value));
        Commit();
    }

    private void Commit()
    {
        if (!_dirty) return;
        _dirty = false;
        Committed?.Invoke(_slider.Value);
    }

    /// <summary>Change the value as if the user had typed it: raises Input and Committed.</summary>
    public void Set(double value)
    {
        _slider.Value = Snap(value);
        Commit();
    }

    /// <summary>Reading gives the current value; assigning updates the controls without raising events.</summary>
    public double Value
    {
        get => _slider.Value;
        set
        {
            _setting = true;
            _slider.Value = Math.Clamp(value, _min, _max);
            SetBoxText(UiKit.Num(_slider.Value));
            _setting = false;
            _dirty = false;
        }
    }
}

/// <summary>A modal dialog in the app's style: a column of content and a row of buttons.</summary>
public class Dlg : Window
{
    public readonly StackPanel Body = new() { Margin = new Thickness(24, 16, 24, 8) };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _error;
    private Button? _primary;
    private bool _hasCancel;

    public bool Accepted { get; private set; }
    /// <summary>Runs once if the dialog closes any other way than through an accepting button.</summary>
    public Action? Cancelled;

    public Dlg(Window owner, string title, double width)
    {
        Owner = owner;
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = UiKit.Style("AppWindow");
        SourceInitialized += (_, _) => AppStyle.DarkTitleBar(this);

        _error = new TextBlock { Foreground = UiKit.Brush("Danger"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 12, 0) };
        var footer = new DockPanel { Margin = new Thickness(0, 8, 24, 20), LastChildFill = true };
        DockPanel.SetDock(_buttons, Dock.Right);
        footer.Children.Add(_buttons);
        footer.Children.Add(_error);
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(Body);
        Content = root;
        Grid.SetIsSharedSizeScope(Body, true);
        Closed += (_, _) => { if (!Accepted) Cancelled?.Invoke(); };

        // Esc always closes, even when the only button is "Close". (A Cancel button, or an open drop-down, gets the key first.)
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled || _hasCancel) return;
            e.Handled = true;
            Close();
        };
        // Tabbing into a single-line box selects its contents, so typing replaces the old value.
        AddHandler(GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (e.NewFocus is TextBox { AcceptsReturn: false } box && Mouse.LeftButton == MouseButtonState.Released) box.SelectAll();
        }));
    }

    public T Add<T>(T element) where T : UIElement
    {
        Body.Children.Add(element);
        return element;
    }

    public TextBlock Text(string text, bool muted = false) => Add(new TextBlock
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 7),
        Foreground = UiKit.Brush(muted ? "Muted" : "Text"), LineHeight = 18,
    });

    /// <summary>A labelled row; the first control stretches unless it has a width.</summary>
    public Grid Field(string label, params FrameworkElement[] controls)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(UiKit.LabelColumn());
        var text = UiKit.Label(label);
        text.Margin = new Thickness(0, 0, 8, 0);
        g.Children.Add(text);
        for (int i = 0; i < controls.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 0 && double.IsNaN(controls[i].Width) ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            if (i > 0) controls[i].Margin = new Thickness(10, 0, 0, 0);
            controls[i].VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(controls[i], i + 1);
            g.Children.Add(controls[i]);
        }
        return Add(g);
    }

    /// <summary>Add a button. <paramref name="onClick"/> returns false to keep the dialog open.</summary>
    public Button AddButton(string label, Func<bool>? onClick = null, bool primary = false, bool cancel = false)
    {
        var b = new Button
        {
            Content = label, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0), IsDefault = primary, IsCancel = cancel,
        };
        if (primary) b.Style = UiKit.Style("Primary");
        b.Click += (_, _) =>
        {
            if (cancel) { Close(); return; }
            try
            {
                if (onClick != null && !onClick()) return;
            }
            catch (Exception ex) { Error(ex.Message); return; }
            Accepted = true;
            Close();
        };
        if (primary) _primary = b;
        if (cancel) _hasCancel = true;
        _buttons.Children.Add(b);
        return b;
    }

    public void Error(string message) => _error.Text = message;

    /// <summary>Press the primary button (which may refuse and show an error instead of closing).</summary>
    public void Accept() => _primary?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>Show modally; true if an accepting button closed it.</summary>
    public bool Run()
    {
        ShowDialog();
        return Accepted;
    }

    public static bool Confirm(Window owner, string title, string message, string okLabel)
    {
        var d = new Dlg(owner, title, 400);
        d.Text(message);
        d.AddButton("Cancel", cancel: true);
        d.AddButton(okLabel, primary: true);
        return d.Run();
    }
}

/// <summary>Hue / saturation / value colour picker with hex and RGB entry. GPU-composited SV gradient, zero CPU bitmap churn.</summary>
public sealed class ColorDialog : Dlg
{
    private const int SvW = 344, SvH = 210, HueH = 14;
    private static readonly LinearGradientBrush HueBrush = CreateHueBrush();
    private static readonly LinearGradientBrush SvWhiteOverlay = CreateWhiteOverlay();
    private static readonly LinearGradientBrush SvBlackOverlay = CreateBlackOverlay();

    private static LinearGradientBrush CreateHueBrush()
    {
        var stops = new GradientStopCollection();
        for (int i = 0; i <= 6; i++) stops.Add(new GradientStop(ToColor(FromHsv(i * 60 % 360, 1, 1)), i / 6.0));
        var b = new LinearGradientBrush(stops, 0);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush CreateWhiteOverlay()
    {
        var b = new LinearGradientBrush(Colors.White, System.Windows.Media.Color.FromArgb(0, 255, 255, 255), new Point(0, 0), new Point(1, 0));
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush CreateBlackOverlay()
    {
        var b = new LinearGradientBrush(System.Windows.Media.Color.FromArgb(0, 0, 0, 0), Colors.Black, new Point(0, 0), new Point(0, 1));
        b.Freeze();
        return b;
    }

    private double _h, _s, _v;
    private readonly SolidColorBrush _pureHueBrush = new(Colors.Red);
    private readonly SolidColorBrush _previewBrush = new(Colors.Black);
    private readonly Ellipse _svDot = new() { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false };
    private readonly Border _hueBar = new() { Width = 4, Height = HueH + 4, BorderBrush = Brushes.White, BorderThickness = new Thickness(1), Background = Brushes.Transparent, IsHitTestVisible = false };
    private readonly Border _preview;
    private readonly TextBox _hex = new() { Width = 84, IsUndoEnabled = false };
    private readonly TextBox[] _rgb =
    [
        new() { Width = 52, Padding = new Thickness(6, 0, 6, 0), IsUndoEnabled = false },
        new() { Width = 52, Padding = new Thickness(6, 0, 6, 0), IsUndoEnabled = false },
        new() { Width = 52, Padding = new Thickness(6, 0, 6, 0), IsUndoEnabled = false },
    ];
    private bool _updating;
    private double _lastHueDrawn = -1;

    public Rgb Color { get; private set; }
    public Action<Rgb>? Changed;

    public ColorDialog(Window owner, string title, Rgb initial) : base(owner, title, 360)
    {
        // Sized by its content, so the picker is never clipped whatever the window frame measures.
        Width = double.NaN;
        SizeToContent = SizeToContent.WidthAndHeight;
        Color = initial;
        ToHsv(initial, out _h, out _s, out _v);

        // GPU-composited SV square: pure hue + horizontal white fade + vertical black fade (0 ms CPU, HiDPI-crisp).
        var sv = new Canvas { Width = SvW, Height = SvH, Cursor = Cursors.Cross, ClipToBounds = true, Margin = new Thickness(0, 0, 0, 10) };
        sv.Children.Add(new Rectangle { Width = SvW, Height = SvH, Fill = _pureHueBrush });
        sv.Children.Add(new Rectangle { Width = SvW, Height = SvH, Fill = SvWhiteOverlay });
        sv.Children.Add(new Rectangle { Width = SvW, Height = SvH, Fill = SvBlackOverlay });
        sv.Children.Add(_svDot);
        Drag(sv, p => { _s = Math.Clamp(p.X / SvW, 0, 1); _v = 1 - Math.Clamp(p.Y / SvH, 0, 1); FromHsv(); });
        Add(sv);

        var hue = new Canvas { Width = SvW, Height = HueH + 4, Cursor = Cursors.SizeWE, Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        var strip = new Border { Width = SvW, Height = HueH, CornerRadius = new CornerRadius(3), Background = HueBrush };
        Canvas.SetTop(strip, 2);
        hue.Children.Add(strip);
        hue.Children.Add(_hueBar);
        Drag(hue, p => { _h = Math.Clamp(p.X / SvW, 0, 1) * 360; FromHsv(); });
        Add(hue);

        _preview = new Border { Height = 32, CornerRadius = new CornerRadius(8), BorderBrush = UiKit.Brush("Track"), BorderThickness = new Thickness(1), Background = _previewBrush };
        Add(_preview);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 2) };
        row.Children.Add(Lbl("Hex"));
        row.Children.Add(_hex);
        string[] names = ["R", "G", "B"];
        for (int i = 0; i < 3; i++)
        {
            var l = Lbl(names[i]);
            l.Margin = new Thickness(10, 0, 5, 0);
            row.Children.Add(l);
            row.Children.Add(_rgb[i]);
            _rgb[i].TextChanged += (_, _) => FromRgbBoxes();
        }
        Add(row);
        _hex.TextChanged += (_, _) =>
        {
            if (_updating) return;
            string t = _hex.Text.Trim();
            if (t.Length is not (6 or 7) || !Rgb.TryParse(t.StartsWith('#') ? t : "#" + t, out var c)) return;
            Set(c, fromHex: true);
        };
        AddButton("Cancel", cancel: true);
        AddButton("Use colour", primary: true);
        Refresh(false, false);
    }

    private static TextBlock Lbl(string s)
    {
        var l = UiKit.Label(s);
        l.Margin = new Thickness(0, 0, 6, 0);
        return l;
    }

    private static void Drag(FrameworkElement el, Action<Point> at)
    {
        el.MouseLeftButtonDown += (_, e) => { el.CaptureMouse(); at(e.GetPosition(el)); };
        el.MouseMove += (_, e) => { if (el.IsMouseCaptured) at(e.GetPosition(el)); };
        el.MouseLeftButtonUp += (_, _) => el.ReleaseMouseCapture();
    }

    private void FromHsv()
    {
        var next = FromHsv(_h, _s, _v);
        bool changed = next != Color;
        Color = next;
        Refresh(false, false);
        if (changed) Changed?.Invoke(Color);
    }

    private void FromRgbBoxes()
    {
        if (_updating) return;
        if (!int.TryParse(_rgb[0].Text.Trim(), out int r) || (uint)r > 255) return;
        if (!int.TryParse(_rgb[1].Text.Trim(), out int g) || (uint)g > 255) return;
        if (!int.TryParse(_rgb[2].Text.Trim(), out int b) || (uint)b > 255) return;
        Set(new Rgb((byte)r, (byte)g, (byte)b), fromRgb: true);
    }

    private void Set(Rgb c, bool fromHex = false, bool fromRgb = false)
    {
        bool changed = c != Color;
        Color = c;
        ToHsv(c, out double h, out _s, out _v);
        if (_s > 0 && _v > 0) _h = h; // keep the hue when the colour is grey
        Refresh(fromHex, fromRgb);
        if (changed) Changed?.Invoke(Color);
    }

    private static void SetTextIfChanged(TextBox box, string txt)
    {
        if (box.Text != txt) box.Text = txt;
    }

    private void Refresh(bool keepHex, bool keepRgb)
    {
        _updating = true;
        if (_lastHueDrawn != _h)
        {
            _lastHueDrawn = _h;
            _pureHueBrush.Color = ToColor(FromHsv(_h, 1, 1));
        }
        Canvas.SetLeft(_svDot, _s * SvW - 6);
        Canvas.SetTop(_svDot, (1 - _v) * SvH - 6);
        _svDot.Stroke = _v > 0.6 && _s < 0.5 ? Brushes.Black : Brushes.White;
        Canvas.SetLeft(_hueBar, _h / 360 * SvW - 2);
        var c = ToColor(Color);
        if (_previewBrush.Color != c) _previewBrush.Color = c;
        if (!keepHex) SetTextIfChanged(_hex, Color.Hex);
        if (!keepRgb)
        {
            SetTextIfChanged(_rgb[0], Color.R.ToString());
            SetTextIfChanged(_rgb[1], Color.G.ToString());
            SetTextIfChanged(_rgb[2], Color.B.ToString());
        }
        _updating = false;
    }

    private static Color ToColor(Rgb c) => System.Windows.Media.Color.FromRgb(c.R, c.G, c.B);

    public static Rgb FromHsv(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360;
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = ((int)(h / 60)) switch
        {
            0 => (c, x, 0d), 1 => (x, c, 0d), 2 => (0d, c, x), 3 => (0d, x, c), 4 => (x, 0d, c), _ => (c, 0d, x),
        };
        return new Rgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    public static void ToHsv(Rgb c, out double h, out double s, out double v)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        h = d == 0 ? 0 : max == r ? 60 * (((g - b) / d + 6) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        s = max == 0 ? 0 : d / max;
        v = max;
    }
}
