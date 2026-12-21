using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Rulidot.Wayland;

namespace Rulidot.Desktop.Windows;

/// <summary>
/// The Windows IME for one toplevel window: on while the window is active and its app wants text from the host's
/// input method (an enabled zwp_text_input_v3 on the window's surface), off otherwise (keys go to the app as keys).
/// <para>
/// WPF runs IMEs through TSF, which composes only into a text element with the keyboard focus. So while the IME is
/// on, a text box at the app's text cursor has the focus: the IME composes into it, its candidates appear by it, and
/// its result goes to the app as committed text. The keys reach WPF then (TSF sees them there): those the IME takes
/// stay with it, the rest go to the app (<see cref="SurfaceWindow.KeysThroughWpf"/>).
/// </para>
/// <para>
/// The composition is drawn here, in the text box, and not sent to the app as preedit text. Wine, the app this is
/// for, hands preedit text to the Windows app as an IMM composition, and most apps leave drawing it to Wine's IME
/// window, which winewayland makes a subsurface of a hidden window: it never shows. An app that draws its
/// composition itself would show it twice.
/// </para>
/// </summary>
internal sealed class InputMethodBridge
{
    private const uint PurposePassword = 8, PurposePin = 9;

    private readonly SurfaceWindow _window;
    private readonly WaylandCompositor _compositor;
    private readonly Action<string>? _log;
    private readonly TextBox _box;
    private bool _on;
    private bool _clearing;

    public InputMethodBridge(SurfaceWindow window, Panel root, WaylandCompositor compositor, Action<string>? log = null)
    {
        _window = window;
        _compositor = compositor;
        _log = log;
        _box = new TextBox
        {
            Opacity = 0,
            MinWidth = 1,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.White,
            Foreground = Brushes.Black,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsTabStop = false,
            AcceptsReturn = false,
            IsUndoEnabled = false,
            Visibility = Visibility.Collapsed,
        };
        InputMethod.SetIsInputMethodEnabled(_box, true);
        TextCompositionManager.AddPreviewTextInputHandler(_box, OnResult);
        // Shown while it holds a composition: what the IME has not handed over yet
        _box.TextChanged += (_, _) => _box.Opacity = _box.Text.Length > 0 ? 1 : 0;
        root.Children.Add(_box);
    }

    /// <summary>Turns the IME on or off and moves it to the app's text cursor (on the UI thread, after any change).</summary>
    public void Update()
    {
        var target = _compositor.TextInput;
        bool want = _window.IsActive && target is not null && target.Surface == _window.RootSurface
            && target.ContentPurpose is not (PurposePassword or PurposePin);
        if (want != _on)
        {
            _on = want;
            _window.KeysThroughWpf = want;
            if (want)
            {
                _box.Visibility = Visibility.Visible;
                Keyboard.Focus(_box);
            }
            else
            {
                Clear();
                _box.Visibility = Visibility.Collapsed;
            }
            _log?.Invoke($"[ime] {(want ? "on" : "off")}");
        }
        // Where the app types. A caret 1 pixel wide can come scaled to 0 wide (winewayland rounds both of its edges):
        // only no rectangle at all (0 × 0, what winewayland sends first) means the app has no cursor to give
        if (_on && target is not null && target.CursorRectangle is { Width: > 0 } or { Height: > 0 })
        {
            var cursor = target.CursorRectangle;
            var top = _window.SurfaceToClient(new Point(cursor.X, cursor.Y));
            var bottom = _window.SurfaceToClient(new Point(cursor.X, cursor.Y + cursor.Height));
            double height = Math.Max(bottom.Y - top.Y, 1);
            _box.Margin = new Thickness(Math.Max(top.X, 0), Math.Max(top.Y, 0), 0, 0);
            _box.Height = height;
            _box.FontSize = Math.Clamp(height * 0.8, 8, 72);
        }
    }

    /// <summary>The IME's result: committed to the app, and the text box emptied for the next composition.</summary>
    private void OnResult(object sender, TextCompositionEventArgs e)
    {
        e.Handled = true;
        if (_on && e.Text.Length > 0) _compositor.SendTextInput(null, 0, 0, e.Text);
        _box.Dispatcher.BeginInvoke(DispatcherPriority.Input, Clear);
    }

    private void Clear()
    {
        if (_clearing) return;
        _clearing = true;
        _box.Clear();
        _clearing = false;
    }
}
