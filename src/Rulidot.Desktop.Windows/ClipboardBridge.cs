using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Rulidot.Wayland;

namespace Rulidot.Desktop.Windows;

/// <summary>
/// Carries text between the Windows clipboard and the apps' selection, either way or both.
/// <list type="bullet">
/// <item>To the apps: the host's text becomes the selection the apps paste, when one of the windows is activated, and
/// when the clipboard changes while one is active (in the background, reading waits for the next activation: a
/// process in an AppContainer may read the clipboard only while it is in the foreground).</item>
/// <item>From the apps: an app's copy is read at once (so it outlives the app) and put on the Windows clipboard.</item>
/// </list>
/// The clipboard's sequence number tells what the apps already have, so neither side's copy comes back to it.
/// </summary>
internal sealed class ClipboardBridge : IDisposable
{
    private const string Utf8Text = "text/plain;charset=utf-8";
    /// <summary>What the host's text is offered as, and the types read from an app, best first.</summary>
    private static readonly string[] TextTypes = [Utf8Text, "UTF8_STRING", "text/plain"];

    private readonly WaylandCompositor _compositor;
    private readonly bool _toApps, _fromApps;
    private readonly Action<string>? _log;
    private readonly HwndSource? _listener;
    private uint _synced;
    private int _lastRead;
    private bool _disposed;
    private bool _toldUnbridged;
    /// <summary>The text the apps' selection is (the host's, offered last), or null (an app's, or none).</summary>
    private string? _offered;

    public ClipboardBridge(WaylandCompositor compositor, bool toApps, bool fromApps, Action<string>? log = null)
    {
        _compositor = compositor;
        _toApps = toApps;
        _fromApps = fromApps;
        _log = log;
        if (toApps)
        {
            // A message-only window, for WM_CLIPBOARDUPDATE
            _listener = new HwndSource(new HwndSourceParameters("Rulidot clipboard") { ParentWindow = Native.HWND_MESSAGE, WindowStyle = 0 });
            _listener.AddHook(WndProc);
            if (!Native.AddClipboardFormatListener(_listener.Handle)) _log?.Invoke($"[clipboard] no clipboard updates (error {Marshal.GetLastWin32Error()}): the host's text is offered at activation only");
            if (Application.Current is { } app) app.Activated += OnActivated;
        }
        if (fromApps) compositor.AppSelectionChanged += OnAppSelectionChanged;
    }

    /// <summary>Offers the clipboard's text to the apps now, if it changed (on the UI thread).</summary>
    public void SyncToApps()
    {
        if (!_toApps || _disposed) return;
        uint sequence = Native.GetClipboardSequenceNumber();
        if (sequence == _synced && sequence != 0) return;
        string? text;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch (ExternalException ex)
        {
            // Another process has it open, or the container is not in the foreground: the next activation tries again
            _log?.Invoke($"[clipboard] cannot read the clipboard: {ex.Message}");
            return;
        }
        _synced = sequence;
        CheckBridged();
        // One copy can change the clipboard more than once (each format set)
        if (text is not null && text == _offered) return;
        _offered = text;
        if (text is null)
        {
            // Something that is not text: the apps' paste gets nothing rather than an older copy
            _compositor.SetHostSelection([]);
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        _compositor.SetHostSelection([.. TextTypes.Select(t => new KeyValuePair<string, byte[]>(t, bytes))]);
        _log?.Invoke($"[clipboard] host → apps: {text.Length} chars");
    }

    private void OnActivated(object? sender, EventArgs e) => SyncToApps();

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Native.WM_CLIPBOARDUPDATE && Application.Current?.Windows.Cast<Window>().Any(w => w.IsActive) == true) SyncToApps();
        return 0;
    }

    private async void OnAppSelectionChanged(IReadOnlyList<string> mimes)
    {
        int read = ++_lastRead;
        _offered = null;
        CheckBridged();
        if (TextTypes.FirstOrDefault(mimes.Contains) is not { } mime) return;
        byte[]? bytes = await _compositor.ReadSelectionAsync(mime);
        // A later copy wins over this one
        if (read != _lastRead || bytes is null || _disposed) return;
        string text = Encoding.UTF8.GetString(bytes);
        if (text.Length == 0) return;
        try
        {
            // Copied (flushed): the text stays on the clipboard after this process exits
            Clipboard.SetDataObject(text, copy: true);
        }
        catch (ExternalException ex)
        {
            _log?.Invoke($"[clipboard] cannot write the clipboard: {ex.Message}");
            return;
        }
        _synced = Native.GetClipboardSequenceNumber();
        _log?.Invoke($"[clipboard] apps → host: {text.Length} chars");
    }

    private void CheckBridged()
    {
        if (_toldUnbridged || !_compositor.IsLinked || _compositor.SelectionBridged) return;
        _toldUnbridged = true;
        _log?.Invoke("[clipboard] the guest's relay does not bridge selections (no selection_cache): the clipboard stays apart");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_fromApps) _compositor.AppSelectionChanged -= OnAppSelectionChanged;
        if (_listener is not null)
        {
            if (Application.Current is { } app) app.Activated -= OnActivated;
            Native.RemoveClipboardFormatListener(_listener.Handle);
            _listener.Dispose();
        }
    }
}
