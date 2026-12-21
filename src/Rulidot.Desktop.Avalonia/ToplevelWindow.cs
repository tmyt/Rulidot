using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Rulidot.Wayland;
using Rulidot.Wayland.Protocol;

namespace Rulidot.Desktop.Avalonia;

/// <summary>
/// The window of an app's toplevel. Apps that let the host decorate them (xdg-decoration server-side) get the
/// system's frame; the others draw their own and get an undecorated window with resize borders just inside its
/// edges, which they move and resize through requests.
/// </summary>
internal sealed class ToplevelWindow : Window, ISurfaceHost
{
    private readonly CompositorHost _host;
    private readonly XdgToplevel _toplevel;
    private readonly ResizeFrame _frame;
    // The client sizes the window asked for while it followed the app's size: a resize to one of them is not the user's
    private readonly Queue<Size> _requested = new();
    private bool _closingByApp;
    private bool _closed;
    private bool _opened;
    // The window decides its size from now on (the user resized or maximized it), and the app follows
    private bool _userSized;
    // In a move or size loop (Windows') or a resize of the frame's
    private bool _sizing;
    private bool _csd;
    private WindowState _beforeFullscreen = WindowState.Normal;
    private ContextMenu? _windowMenu;

    public ToplevelWindow(CompositorHost host, XdgToplevel toplevel)
    {
        _host = host;
        _toplevel = toplevel;
        toplevel.Tag = this;
        // A window with no title, of the app whose window has the keyboard, is shown without taking it: Wine makes a
        // popup with a frame shown without activation (an autocomplete list) a toplevel (see the Windows desktop)
        ShowActivated = !(toplevel.Title.Length == 0 && host.Compositor.KeyboardFocus?.Client == toplevel.Client);
        WindowStartupLocation = toplevel.Parent?.Tag is ToplevelWindow { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));
        View = new SurfaceView(host.Compositor) { Cursor = host.Cursor };
        _frame = new ResizeFrame(this) { CanResize = () => _csd && WindowState == WindowState.Normal };
        _frame.ResizeStarting += () =>
        {
            View.EndPointerGrab();
            StopFollowingApp();
            _sizing = true;
            SendConfigure();
        };
        _frame.ResizeEnded += () =>
        {
            _sizing = false;
            SendConfigure();
            UpdateConstraints();
        };
        Root = new Panel();
        Root.Children.Add(View);
        Root.Children.Add(_frame);
        Content = Root;
        Render();
        ApplyDecoration();
        ApplyProperties();
        FollowAppSize();

        toplevel.Updated += OnUpdated;
        toplevel.PropertiesChanged += OnPropertiesChanged;
        toplevel.MoveRequested += OnMoveRequested;
        toplevel.ResizeRequested += OnResizeRequested;
        toplevel.MaximizeRequested += OnMaximizeRequested;
        toplevel.MinimizeRequested += OnMinimizeRequested;
        toplevel.FullscreenRequested += OnFullscreenRequested;
        toplevel.WindowMenuRequested += OnWindowMenuRequested;

        // Every key of the window goes to the app (through the compositor's keyboard focus), before any control
        // could take it for itself (Tab, access keys)
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, OnKey, RoutingStrategies.Tunnel, handledEventsToo: true);
        Activated += (_, _) => OnActivation(true);
        Deactivated += (_, _) => OnActivation(false);
        Resized += OnResized;
        PositionChanged += (_, _) =>
        {
            if (!_sizing) UpdateConstraints();
            _host.RepositionPopupsOf(this);
        };
        ScalingChanged += (_, _) => ApplyScale();
        Opened += (_, _) =>
        {
            _opened = true;
            ApplyScale();
            UpdateConstraints();
            if (OperatingSystem.IsWindows()) HookWindowsMessages();
        };
    }

    public XdgToplevel Toplevel => _toplevel;
    public SurfaceView View { get; }
    public Panel Root { get; }
    public WlSurface RootSurface => _toplevel.Surface;
    public double Scale => RenderScaling;
    string ISurfaceHost.Title => Title ?? "";
    public bool IsClosed => _closed;

    /// <summary>Shows the window, owned by its parent's window (dialogs stay above it) when the app named one.</summary>
    public void ShowWindow()
    {
        if (_toplevel.Parent?.Tag is ToplevelWindow { IsVisible: true } owner) Show(owner);
        else Show();
    }

    // ---- What the app asks for ----

    private void OnPropertiesChanged(XdgToplevel _) => ApplyProperties();

    private void OnMoveRequested(XdgToplevel _)
    {
        if (View.LastPress is not { } press || WindowState == WindowState.FullScreen) return;
        View.EndPointerGrab();
        BeginMoveDrag(press);
    }

    private void OnResizeRequested(XdgToplevel _, uint edges)
    {
        WindowEdge? edge = edges switch
        {
            1 => WindowEdge.North,
            2 => WindowEdge.South,
            4 => WindowEdge.West,
            8 => WindowEdge.East,
            5 => WindowEdge.NorthWest,
            9 => WindowEdge.NorthEast,
            6 => WindowEdge.SouthWest,
            10 => WindowEdge.SouthEast,
            _ => null,
        };
        if (edge is not { } e || View.LastPress is not { } press || WindowState != WindowState.Normal) return;
        _frame.Start(e, press);
    }

    private void OnMaximizeRequested(XdgToplevel _, bool on)
    {
        if (WindowState == WindowState.FullScreen) return;
        if (on) StopFollowingApp();
        WindowState = on ? WindowState.Maximized : WindowState.Normal;
    }

    private void OnMinimizeRequested(XdgToplevel _) => WindowState = WindowState.Minimized;

    private void OnFullscreenRequested(XdgToplevel _, bool on)
    {
        if (on == (WindowState == WindowState.FullScreen)) return;
        if (on)
        {
            _beforeFullscreen = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            StopFollowingApp();
            WindowState = WindowState.FullScreen;
        }
        else WindowState = _beforeFullscreen;
    }

    private void OnWindowMenuRequested(XdgToplevel _, int x, int y)
    {
        var at = new Point(x - View.Geometry.X, y - View.Geometry.Y);
        if (OperatingSystem.IsWindows() && TryGetPlatformHandle()?.Handle is { } hwnd and not 0)
        {
            var screen = View.PointToScreen(at);
            Win32.ShowSystemMenu(hwnd, screen.X, screen.Y);
            return;
        }
        // Elsewhere, a menu of the window's own with what the system's would offer
        _windowMenu ??= new ContextMenu();
        _windowMenu.Items.Clear();
        _windowMenu.Items.Add(MenuItem("Minimize", () => WindowState = WindowState.Minimized));
        _windowMenu.Items.Add(WindowState == WindowState.Maximized
            ? MenuItem("Restore", () => WindowState = WindowState.Normal)
            : MenuItem("Maximize", () => OnMaximizeRequested(_toplevel, true)));
        _windowMenu.Items.Add(new Separator());
        _windowMenu.Items.Add(MenuItem("Close", Close));
        _windowMenu.PlacementTarget = View;
        _windowMenu.Placement = PlacementMode.AnchorAndGravity;
        _windowMenu.PlacementRect = new Rect(at, new Size(1, 1));
        _windowMenu.PlacementAnchor = global::Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.TopLeft;
        _windowMenu.PlacementGravity = global::Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.BottomRight;
        _windowMenu.Open(View);

        static MenuItem MenuItem(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }
    }

    private void OnUpdated(XdgToplevel _)
    {
        if (_closed) return;
        Render();
        FollowAppSize();
        _host.RepositionPopupsOf(this);
    }

    private void Render()
    {
        if (_closed || _toplevel.Surface.IsDestroyed) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        View.Update(_toplevel.Surface, _toplevel.XdgSurface.WindowGeometry);
        _host.CountRender(System.Diagnostics.Stopwatch.GetTimestamp() - start);
    }

    private void ApplyProperties()
    {
        Title = _toplevel.Title.Length > 0 ? _toplevel.Title : _toplevel.AppId.Length > 0 ? _toplevel.AppId : "Wayland";
        if (_csd != _toplevel.ClientSideDecoration) ApplyDecoration();
        // The app's minimum and maximum sizes are the window's client area's (Avalonia's sizes are)
        var (minW, minH) = _toplevel.MinSize;
        var (maxW, maxH) = _toplevel.MaxSize;
        MinWidth = minW;
        MinHeight = minH;
        MaxWidth = maxW > 0 ? Math.Max(maxW, minW) : double.PositiveInfinity;
        MaxHeight = maxH > 0 ? Math.Max(maxH, minH) : double.PositiveInfinity;
    }

    private void ApplyDecoration()
    {
        _csd = _toplevel.ClientSideDecoration;
        WindowDecorations = _csd ? WindowDecorations.None : WindowDecorations.Full;
        _frame.IsVisible = _csd;
    }

    // ---- Size ----

    /// <summary>
    /// From now on the window decides its size and the app follows (configures carry it); before, the window took the
    /// size the app drew at.
    /// </summary>
    private void StopFollowingApp()
    {
        _userSized = true;
        _requested.Clear();
    }

    /// <summary>Until the window decides its size, it takes the size the app draws at (its window geometry).</summary>
    private void FollowAppSize()
    {
        if (_userSized || _sizing || WindowState != WindowState.Normal) return;
        var g = View.Geometry;
        if (g.Width <= 0 || g.Height <= 0) return;
        var size = new Size(g.Width, g.Height);
        if (!double.IsNaN(Width) && Width == size.Width && !double.IsNaN(Height) && Height == size.Height) return;
        _requested.Enqueue(size);
        while (_requested.Count > 8) _requested.Dequeue();
        Width = size.Width;
        Height = size.Height;
    }

    private void OnResized(object? sender, WindowResizedEventArgs e)
    {
        if (_closed) return;
        // The user's resize (Windows' size loop), or one this window did not ask for (other platforms say nothing
        // of who resized: the window manager or the user it was, unless it is a size the window asked for)
        if (!_userSized && WindowState == WindowState.Normal && _opened
            && (e.Reason == WindowResizeReason.User || e.Reason == WindowResizeReason.Unspecified && !_requested.Contains(e.ClientSize)))
            StopFollowingApp();
        SendConfigure();
        if (!_sizing) UpdateConstraints();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && !_closed)
        {
            if (WindowState is WindowState.Maximized or WindowState.FullScreen) StopFollowingApp();
            SendConfigure();
            // The new size is known once the layout has run
            Dispatcher.UIThread.Post(() =>
            {
                SendConfigure();
                UpdateConstraints();
            }, DispatcherPriority.Loaded);
        }
    }

    /// <summary>Tells the app the window's state, and its size once the window decides it (resized, maximized).</summary>
    private void SendConfigure()
    {
        // A closed window (a late post) must not configure a toplevel that another window may show now
        if (_closed || _toplevel.IsDestroyed) return;
        var state = WindowState;
        _toplevel.SetStates(new ToplevelStates(
            Maximized: state == WindowState.Maximized,
            Fullscreen: state == WindowState.FullScreen,
            Resizing: _sizing,
            Activated: IsActive,
            Suspended: state == WindowState.Minimized,
            Tiled: false));
        if (state == WindowState.Minimized) return;
        if (_userSized || _sizing || state is WindowState.Maximized or WindowState.FullScreen)
        {
            int w = (int)Math.Round(ClientSize.Width), h = (int)Math.Round(ClientSize.Height);
            if (w > 0 && h > 0) _toplevel.Configure(w, h);
        }
    }

    /// <summary>Popups are kept inside the work area of the window's monitor (window geometry coordinates).</summary>
    private void UpdateConstraints()
    {
        if (_closed || !_opened || _toplevel.IsDestroyed || Screens.ScreenFromWindow(this) is not { } screen) return;
        // Screen units per logical pixel: device pixels on Windows and X11, points on macOS
        double units = DesktopScaling;
        var work = screen.WorkingArea;
        var origin = View.PointToScreen(new Point(0, 0));
        _toplevel.ConstraintArea = new RectI(
            (int)Math.Floor((work.X - origin.X) / units), (int)Math.Floor((work.Y - origin.Y) / units),
            (int)(work.Width / units), (int)(work.Height / units));
        _toplevel.SetBounds((int)(work.Width / units), (int)(work.Height / units));
        _host.RepositionPopupsOf(this);
    }

    private void ApplyScale()
    {
        if (_closed) return;
        _host.Compositor.SetScale(_toplevel.Surface, RenderScaling);
        foreach (var popup in _host.PopupsOf(this)) _host.Compositor.SetScale(popup.RootSurface, RenderScaling);
    }

    // ---- Keyboard and activation ----

    private void OnKey(object? sender, KeyEventArgs e)
    {
        bool down = e.RoutedEvent == KeyDownEvent;
        // Alt+F4 stays the window's on Windows (the close request goes to the app)
        if (OperatingSystem.IsWindows() && down && e.PhysicalKey == PhysicalKey.F4 && e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        uint key = KeyCodes.FromPhysicalKey(e.PhysicalKey);
        if (key != 0) _host.Compositor.Key(key, down);
        e.Handled = true;
    }

    /// <summary>A key from the control pipe, as the window's keyboard handling gives it (an evdev code).</summary>
    public void InjectKey(uint key, bool down) => _host.Compositor.Key(key, down);

    private void OnActivation(bool active)
    {
        if (_closed) return;
        var compositor = _host.Compositor;
        if (active)
        {
            View.Focus();
            if (OperatingSystem.IsWindows())
            {
                var (caps, num) = Win32.Locks();
                compositor.SetLocks(caps, num);
            }
            if (compositor.KeyboardFocus is not { } f || f.Client != _toplevel.Client || !compositor.PopupGrabActive)
                compositor.SetKeyboardFocus(_toplevel.Surface);
        }
        else
        {
            compositor.ReleaseAllKeys();
            if (compositor.KeyboardFocus is { } f && f.Client == _toplevel.Client) compositor.SetKeyboardFocus(null);
            compositor.DismissPopups();
        }
        SendConfigure();
    }

    // ---- Windows: the move and size loop ----

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void HookWindowsMessages()
    {
        Win32Properties.AddWndProcHookCallback(this, (nint hwnd, uint msg, nint wParam, nint lParam, ref bool handled) =>
        {
            switch (msg)
            {
                case Win32.WM_ENTERSIZEMOVE:
                    _sizing = true;
                    break;
                case Win32.WM_EXITSIZEMOVE:
                    _sizing = false;
                    SendConfigure();
                    UpdateConstraints();
                    break;
            }
            return 0;
        });
    }

    // ---- Closing ----

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        // The close button asks the app; the window goes when the app unmaps it. (Not when its owner closes or the
        // desktop shuts down: then it goes at once.)
        if (_closingByApp || _toplevel.IsDestroyed || !_host.Compositor.IsLinked || e.CloseReason != WindowCloseReason.WindowClosing) return;
        e.Cancel = true;
        _toplevel.Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _toplevel.Updated -= OnUpdated;
        _toplevel.PropertiesChanged -= OnPropertiesChanged;
        _toplevel.MoveRequested -= OnMoveRequested;
        _toplevel.ResizeRequested -= OnResizeRequested;
        _toplevel.MaximizeRequested -= OnMaximizeRequested;
        _toplevel.MinimizeRequested -= OnMinimizeRequested;
        _toplevel.FullscreenRequested -= OnFullscreenRequested;
        _toplevel.WindowMenuRequested -= OnWindowMenuRequested;
        // Closed some other way than by the app (the guest went away): the toplevel no longer points here
        if (_toplevel.Tag == this) _toplevel.Tag = null;
        View.Clear();
        base.OnClosed(e);
    }

    /// <summary>The app unmapped or destroyed the toplevel.</summary>
    public void CloseByApp()
    {
        _closingByApp = true;
        if (_toplevel.Tag == this) _toplevel.Tag = null;
        Close();
    }
}
