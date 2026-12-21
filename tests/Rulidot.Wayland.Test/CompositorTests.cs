using System.Buffers.Binary;
using System.Text;
using Rulidot.Wayland.Link;
using Rulidot.Wayland.Protocol;

namespace Rulidot.Wayland.Test;

public class CompositorTests
{
    private const uint Conn = 1;
    private const uint Registry = 2, WlCompositorId = 3, Shm = 4, WmBase = 5, Seat = 6;

    /// <summary>An app with the usual globals bound: wl_compositor, wl_shm, xdg_wm_base, wl_seat.</summary>
    private static FakeRelay Connect(IBufferSource? buffers = null, uint conn = Conn)
    {
        var relay = new FakeRelay(buffers);
        relay.Open(conn);
        relay.Request(conn, relay.Begin(1, 1).UInt(Registry));
        var globals = relay.Globals(conn, Registry);
        Bind(relay, conn, globals, "wl_compositor", 6, WlCompositorId);
        Bind(relay, conn, globals, "wl_shm", 1, Shm);
        Bind(relay, conn, globals, "xdg_wm_base", 6, WmBase);
        Bind(relay, conn, globals, "wl_seat", 9, Seat);
        return relay;
    }

    private static void Bind(FakeRelay relay, uint conn, Dictionary<string, (uint Name, uint Version)> globals, string iface, uint version, uint id)
        => relay.Request(conn, relay.Begin(Registry, 0).UInt(globals[iface].Name).String(iface).UInt(version).UInt(id));

    /// <summary>A toplevel up to its initial configure: surface 10, xdg_surface 11, toplevel 12. Returns the configure serial.</summary>
    private static uint CreateToplevel(FakeRelay relay, string title = "test", uint conn = Conn)
    {
        relay.Request(conn, relay.Begin(WlCompositorId, 0).UInt(10)); // create_surface
        relay.Request(conn, relay.Begin(WmBase, 2).UInt(11).UInt(10)); // get_xdg_surface
        relay.Request(conn, relay.Begin(11, 1).UInt(12)); // get_toplevel
        relay.Request(conn, relay.Begin(12, 2).String(title)); // set_title
        relay.Request(conn, relay.Begin(10, 6)); // commit
        var configure = relay.To(conn, 11, 0).Last();
        return configure.Args.ReadUInt();
    }

    /// <summary>A pool (20) and a buffer (21) of width × height ARGB8888, attached to surface 10 and committed.</summary>
    private static void AttachAndCommit(FakeRelay relay, int width, int height, uint conn = Conn)
    {
        relay.FdRequest(conn, FdKind.ShmPool, relay.Begin(Shm, 0).UInt(20).Int(width * height * 4)); // create_pool
        relay.Request(conn, relay.Begin(20, 0).UInt(21).Int(0).Int(width).Int(height).Int(width * 4).UInt(0)); // create_buffer
        relay.Request(conn, relay.Begin(10, 1).UInt(21).Int(0).Int(0)); // attach
        relay.Request(conn, relay.Begin(10, 6)); // commit
    }

    [Fact]
    public void TheRegistryAnnouncesTheGlobals()
    {
        var relay = Connect();
        var globals = relay.Globals(Conn, Registry);
        Assert.Contains("wl_compositor", globals.Keys);
        Assert.Contains("xdg_wm_base", globals.Keys);
        Assert.Contains("zxdg_decoration_manager_v1", globals.Keys);
        Assert.Contains("wp_fractional_scale_manager_v1", globals.Keys);
        // wl_shm advertises the two formats the relay ships
        Assert.Equal([0u, 1u], relay.To(Conn, Shm, 0).Select(e => e.Args.ReadUInt()));
    }

    [Fact]
    public void SyncIsAnsweredAndTheCallbackFreed()
    {
        var relay = Connect();
        relay.Request(Conn, relay.Begin(1, 0).UInt(30));
        relay.Single(Conn, 30, 0);
        Assert.Contains(relay.To(Conn, 1, 1), e => e.Args.ReadUInt() == 30); // delete_id
    }

    [Fact]
    public void AToplevelIsConfiguredMappedAndShowsItsPixels()
    {
        var buffers = new ArrayBufferSource();
        var relay = Connect(buffers);
        XdgToplevel? created = null, mapped = null;
        int updates = 0;
        relay.Compositor.ToplevelCreated += t =>
        {
            created = t;
            t.Mapped += m => mapped = m;
            t.Updated += _ => updates++;
        };

        uint serial = CreateToplevel(relay, "hello");
        Assert.NotNull(created);
        Assert.Equal("hello", created.Title);
        // The initial configure: xdg_toplevel.configure(0, 0, states) before xdg_surface.configure
        var configure = relay.To(Conn, 12, 0).Last().Args;
        Assert.Equal(0, configure.ReadInt());
        Assert.Equal(0, configure.ReadInt());
        Assert.Null(mapped);

        relay.Request(Conn, relay.Begin(11, 4).UInt(serial)); // ack_configure
        var pixels = new byte[4 * 3 * 4];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)i;
        buffers.Memory[7] = pixels;
        relay.HandleOpen(Conn, 1, 1, ArrayBufferSource.Bytes(7, (ulong)pixels.Length));
        AttachAndCommit(relay, 4, 3);
        uint commit = relay.CommitPixels(Conn, 10, 1, 4, 3);

        Assert.Same(created, mapped);
        Assert.True(updates > 0);
        Assert.Contains((Conn, commit), relay.Acks);
        var content = created.Surface.Content;
        Assert.NotNull(content);
        Assert.Equal(pixels, content.Pixels);
        Assert.Equal(new RectI(0, 0, 4, 3), created.XdgSurface.WindowGeometry);
    }

    [Fact]
    public void TheConfigureThatAnswersAStateRequestCarriesTheHostsAnswer()
    {
        var relay = Connect();
        relay.Compositor.ToplevelCreated += t => t.MaximizeRequested += (_, on) =>
        {
            t.SetStates(new ToplevelStates(Maximized: on, Fullscreen: false, Resizing: false, Activated: true, Suspended: false, Tiled: false));
            t.Configure(1000, 700);
        };
        CreateToplevel(relay);
        int before = relay.To(Conn, 12, 0).Count();

        relay.Request(Conn, relay.Begin(12, 9)); // set_maximized

        // One configure, with the size and the state the host gave, not one with the old state and then another
        var configures = relay.To(Conn, 12, 0).Skip(before).ToList();
        var args = Assert.Single(configures).Args;
        Assert.Equal(1000, args.ReadInt());
        Assert.Equal(700, args.ReadInt());
        byte[] states = args.ReadArray().ToArray();
        Assert.Contains(1u /* maximized */, Enumerable.Range(0, states.Length / 4).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(states.AsSpan(i * 4))));
    }

    [Fact]
    public void AStateRequestTheHostIgnoresIsStillAnswered()
    {
        var relay = Connect();
        CreateToplevel(relay);
        int before = relay.To(Conn, 12, 0).Count();
        relay.Request(Conn, relay.Begin(12, 9)); // set_maximized, nobody listening
        Assert.Single(relay.To(Conn, 12, 0).Skip(before));
    }

    [Fact]
    public void OnlyTheDamageIsCopied()
    {
        var buffers = new ArrayBufferSource();
        var relay = Connect(buffers);
        uint serial = CreateToplevel(relay);
        relay.Request(Conn, relay.Begin(11, 4).UInt(serial));
        var memory = new byte[8 * 8 * 4];
        buffers.Memory[1] = memory;
        relay.HandleOpen(Conn, 1, 1, ArrayBufferSource.Bytes(1, (ulong)memory.Length));
        AttachAndCommit(relay, 8, 8);
        relay.CommitPixels(Conn, 10, 1, 8, 8);
        var surface = relay.Compositor.Toplevels.Single().Surface;
        surface.Content!.TakeDamage();

        Array.Fill(memory, (byte)0xEE);
        relay.Request(Conn, relay.Begin(10, 6));
        relay.CommitPixels(Conn, 10, 1, 8, 8, (2, 3, 2, 1));
        var content = surface.Content!;
        Assert.Equal(new RectI(2, 3, 2, 1), content.TakeDamage());
        Assert.Equal(0xEE, content.Pixels[(3 * 8 + 2) * 4]);
        Assert.Equal(0xEE, content.Pixels[(3 * 8 + 3) * 4 + 3]);
        Assert.Equal(0, content.Pixels[(3 * 8 + 4) * 4]);
        Assert.Equal(0, content.Pixels[(4 * 8 + 2) * 4]);
    }

    [Fact]
    public void ABufferBeforeTheConfigureIsAProtocolError()
    {
        var relay = Connect();
        relay.Request(Conn, relay.Begin(WlCompositorId, 0).UInt(10));
        relay.Request(Conn, relay.Begin(WmBase, 2).UInt(11).UInt(10));
        relay.Request(Conn, relay.Begin(11, 1).UInt(12));
        AttachAndCommit(relay, 2, 2);

        var error = relay.Single(Conn, 1, 0).Args; // wl_display.error
        Assert.Equal(11u, error.ReadObject());
        Assert.Equal(3u, error.ReadUInt()); // xdg_surface.unconfigured_buffer
        Assert.Equal([Conn], relay.Closed);
        Assert.Empty(relay.Compositor.Clients);
    }

    [Fact]
    public void KeyboardsGetTheKeymapAsAFileAndKeysAtFocus()
    {
        var relay = Connect();
        uint serial = CreateToplevel(relay);
        relay.Request(Conn, relay.Begin(Seat, 1).UInt(40)); // get_keyboard
        var keymap = relay.Single(Conn, 40, 0);
        Assert.Equal(FdKind.Memfd, keymap.FdKind);
        string text = Encoding.UTF8.GetString(keymap.Aux!);
        Assert.StartsWith("xkb_keymap {", text);
        var args = keymap.Args;
        Assert.Equal(1u, args.ReadUInt()); // xkb_v1
        Assert.Equal((uint)keymap.Aux!.Length + 1, args.ReadUInt()); // the relay adds the NUL

        var surface = relay.Compositor.Toplevels.Single().Surface;
        relay.Compositor.SetKeyboardFocus(surface);
        relay.Single(Conn, 40, 1); // enter
        relay.Compositor.Key(30, true); // A
        relay.Compositor.Key(42, true); // left Shift
        var key = relay.To(Conn, 40, 3).First().Args;
        key.ReadUInt(); key.ReadUInt();
        Assert.Equal(30u, key.ReadUInt());
        Assert.Equal(1u, key.ReadUInt());
        var mods = relay.To(Conn, 40, 4).Last().Args;
        mods.ReadUInt();
        Assert.Equal(1u, mods.ReadUInt()); // Shift depressed
        relay.Compositor.SetKeyboardFocus(null);
        relay.Single(Conn, 40, 2); // leave
        _ = serial;
    }

    [Fact]
    public void KeysDownAtALostLeaveGoUpAtTheAppsNextEnter()
    {
        // Wine closes a dialog as a key goes down: it destroys the toplevel, then the surface, so the leave comes after
        // the surface is gone and is lost; the key's release comes when no surface has the keyboard
        var relay = Connect();
        CreateToplevel(relay, "main");
        relay.Request(Conn, relay.Begin(WlCompositorId, 0).UInt(30)); // create_surface
        relay.Request(Conn, relay.Begin(WmBase, 2).UInt(31).UInt(30)); // get_xdg_surface
        relay.Request(Conn, relay.Begin(31, 1).UInt(32)); // get_toplevel
        relay.Request(Conn, relay.Begin(32, 2).String("dialog")); // set_title
        relay.Request(Conn, relay.Begin(30, 6)); // commit
        relay.Request(Conn, relay.Begin(Seat, 1).UInt(40)); // get_keyboard
        var main = relay.Compositor.Toplevels.Single(t => t.Title == "main").Surface;
        var dialog = relay.Compositor.Toplevels.Single(t => t.Title == "dialog").Surface;

        relay.Compositor.SetKeyboardFocus(dialog);
        relay.Compositor.Key(28, true); // Enter
        relay.Request(Conn, relay.Begin(32, 0)); // xdg_toplevel.destroy
        relay.Request(Conn, relay.Begin(31, 0)); // xdg_surface.destroy
        relay.Request(Conn, relay.Begin(30, 0)); // wl_surface.destroy
        relay.Compositor.ReleaseAllKeys(); // the dialog's window lost the keyboard
        relay.Compositor.Key(28, false); // the release, which no surface gets
        Assert.Single(relay.To(Conn, 40, 3));

        relay.Compositor.SetKeyboardFocus(main);
        Assert.Equal(2, relay.To(Conn, 40, 1).Count()); // the dialog's enter, and the main window's, with Enter down
        var keys = relay.To(Conn, 40, 3).ToList();
        Assert.Equal(2, keys.Count);
        var release = keys[1].Args;
        release.ReadUInt(); release.ReadUInt();
        Assert.Equal(28u, release.ReadUInt());
        Assert.Equal(0u, release.ReadUInt()); // released

        // Once only
        relay.Compositor.SetKeyboardFocus(null);
        relay.Compositor.SetKeyboardFocus(main);
        Assert.Equal(2, relay.To(Conn, 40, 3).Count());
    }

    [Fact]
    public void FrameCallbacksFireAtTheTick()
    {
        var relay = Connect();
        CreateToplevel(relay);
        relay.Request(Conn, relay.Begin(10, 3).UInt(50)); // frame
        relay.Request(Conn, relay.Begin(10, 6));
        Assert.True(relay.Compositor.NeedsTick);
        Assert.Empty(relay.To(Conn, 50, 0));
        relay.Compositor.Tick();
        relay.Single(Conn, 50, 0);
        Assert.False(relay.Compositor.NeedsTick);
    }

    [Fact]
    public void TheSelectionGoesToTheFocusedAppAndReceivesAreRouted()
    {
        var relay = new FakeRelay();
        foreach (uint conn in new uint[] { 1, 2 })
        {
            relay.Open(conn);
            relay.Request(conn, relay.Begin(1, 1).UInt(Registry));
            var g = relay.Globals(conn, Registry);
            Bind(relay, conn, g, "wl_compositor", 6, WlCompositorId);
            Bind(relay, conn, g, "xdg_wm_base", 6, WmBase);
            Bind(relay, conn, g, "wl_seat", 9, Seat);
            Bind(relay, conn, g, "wl_data_device_manager", 3, 7);
            relay.Request(conn, relay.Begin(7, 1).UInt(8).UInt(Seat)); // get_data_device
            CreateToplevel(relay, $"app {conn}", conn);
        }
        // App 1 offers text
        relay.Request(1, relay.Begin(7, 0).UInt(60)); // create_data_source
        relay.Request(1, relay.Begin(60, 0).String("text/plain;charset=utf-8"));
        relay.Request(1, relay.Begin(8, 1).UInt(60).UInt(0)); // set_selection

        // App 2 gets the keyboard: data_offer, offer, selection
        var app2 = relay.Compositor.Toplevels.Single(t => t.Title == "app 2").Surface;
        relay.Compositor.SetKeyboardFocus(app2);
        uint offer = relay.Single(2, 8, 0).Args.ReadUInt();
        Assert.True(offer >= WaylandClient.ServerIdBase);
        Assert.Equal("text/plain;charset=utf-8", relay.Single(2, offer, 0).Args.ReadNonNullString());
        Assert.Equal(offer, relay.Single(2, 8, 5).Args.ReadObject());

        // App 2 receives: the relay parked its pipe under token 99; app 1 is asked to send into it
        var token = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(token, 99);
        relay.FdRequest(2, FdKind.Pipe, relay.Begin(offer, 1).String("text/plain;charset=utf-8"), token);
        var send = relay.Single(1, 60, 1);
        Assert.Equal(FdKind.Pipe, send.FdKind);
        Assert.Equal(token, send.Aux);
        Assert.Equal("text/plain;charset=utf-8", send.Args.ReadNonNullString());

        // A receive of a type nobody offers is answered with EOF (an empty pipe answer)
        BinaryPrimitives.WriteUInt32LittleEndian(token, 100);
        relay.FdRequest(2, FdKind.Pipe, relay.Begin(offer, 1).String("image/png"), token);
        Assert.Contains(relay.Events, e => e.Conn == 2 && e.FdKind == FdKind.Pipe && e.ObjectId == 0 && e.Aux!.SequenceEqual(token));
    }

    /// <summary>An app with a data device and a window that has the keyboard.</summary>
    private static FakeRelay ConnectWithDataDevice(bool selectionCache)
    {
        var relay = new FakeRelay();
        if (selectionCache) relay.Feature(LinkFeature.SelectionCache, []);
        relay.Open(Conn);
        relay.Request(Conn, relay.Begin(1, 1).UInt(Registry));
        var g = relay.Globals(Conn, Registry);
        Bind(relay, Conn, g, "wl_compositor", 6, WlCompositorId);
        Bind(relay, Conn, g, "xdg_wm_base", 6, WmBase);
        Bind(relay, Conn, g, "wl_seat", 9, Seat);
        Bind(relay, Conn, g, "wl_data_device_manager", 3, 7);
        relay.Request(Conn, relay.Begin(7, 1).UInt(8).UInt(Seat)); // get_data_device
        CreateToplevel(relay);
        relay.Compositor.SetKeyboardFocus(relay.Compositor.Toplevels.Single().Surface);
        return relay;
    }

    private static byte[] U32s(params uint[] values)
    {
        var bytes = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), values[i]);
        return bytes;
    }

    [Fact]
    public void TheHostsSelectionIsOfferedAndItsBytesGoToTheRelay()
    {
        var relay = ConnectWithDataDevice(selectionCache: true);
        byte[] text = "copied\r\non the host"u8.ToArray();
        relay.Compositor.SetHostSelection([new("text/plain;charset=utf-8", text)]);
        uint offer = relay.Single(Conn, 8, 0).Args.ReadUInt();
        Assert.Equal("text/plain;charset=utf-8", relay.Single(Conn, offer, 0).Args.ReadNonNullString());
        Assert.Equal(offer, relay.To(Conn, 8, 5).Last().Args.ReadObject());

        // The receive's pipe is answered with the bytes (token ++ bytes), which the relay writes
        relay.FdRequest(Conn, FdKind.Pipe, relay.Begin(offer, 1).String("text/plain;charset=utf-8"), U32s(99));
        var answer = Assert.Single(relay.Events, e => e.FdKind == FdKind.Pipe && e.ObjectId == 0);
        Assert.Equal([.. U32s(99), .. text], answer.Aux!);

        // Another type: EOF
        relay.FdRequest(Conn, FdKind.Pipe, relay.Begin(offer, 1).String("image/png"), U32s(100));
        Assert.Contains(relay.Events, e => e.FdKind == FdKind.Pipe && e.ObjectId == 0 && e.Aux!.SequenceEqual(U32s(100)));
    }

    [Fact]
    public void TheHostReadsAnAppsSelectionThroughTheRelay()
    {
        var relay = ConnectWithDataDevice(selectionCache: true);
        relay.Compositor.SetHostSelection([new("text/plain;charset=utf-8", [1])]);
        IReadOnlyList<string>? copied = null;
        relay.Compositor.AppSelectionChanged += mimes => copied = mimes;
        relay.Request(Conn, relay.Begin(7, 0).UInt(60)); // create_data_source
        relay.Request(Conn, relay.Begin(60, 0).String("text/plain;charset=utf-8"));
        relay.Request(Conn, relay.Begin(60, 0).String("application/x.winewayland.tag"));
        relay.Request(Conn, relay.Begin(8, 1).UInt(60).UInt(0)); // set_selection
        Assert.Equal(["text/plain;charset=utf-8", "application/x.winewayland.tag"], copied);

        // pipe_read: the source is asked to send (the relay makes the pipe), aux = read_id ++ max_bytes
        var read = relay.Compositor.ReadSelectionAsync("text/plain;charset=utf-8", 1000);
        var send = relay.Single(Conn, 60, 1);
        Assert.Equal(FdKind.PipeRead, send.FdKind);
        Assert.Equal("text/plain;charset=utf-8", send.Args.ReadNonNullString());
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(send.Aux!);
        Assert.Equal(1000u, BinaryPrimitives.ReadUInt32LittleEndian(send.Aux!.AsSpan(4)));
        Assert.False(read.IsCompleted);
        relay.FdAnswer(Conn, FdKind.PipeRead, [.. U32s(id, 0), .. "from the app"u8]);
        Assert.Equal("from the app"u8.ToArray(), read.Result!);

        // A failed read (status 2: timed out) and a type the app does not offer read nothing
        var late = relay.Compositor.ReadSelectionAsync("text/plain;charset=utf-8");
        uint lateId = BinaryPrimitives.ReadUInt32LittleEndian(relay.To(Conn, 60, 1).Last().Aux!);
        relay.FdAnswer(Conn, FdKind.PipeRead, U32s(lateId, 2));
        Assert.Null(late.Result);
        Assert.Null(relay.Compositor.ReadSelectionAsync("image/png").Result);
    }

    [Fact]
    public void ARelayWithoutTheSelectionCacheGetsNoHostSelectionBytes()
    {
        var relay = ConnectWithDataDevice(selectionCache: false);
        Assert.False(relay.Compositor.SelectionBridged);
        relay.Compositor.SetHostSelection([new("text/plain;charset=utf-8", "x"u8.ToArray())]);
        uint offer = relay.Single(Conn, 8, 0).Args.ReadUInt();
        // An older relay would park the pipe forever on bytes it does not take: the receive is closed (EOF)
        relay.FdRequest(Conn, FdKind.Pipe, relay.Begin(offer, 1).String("text/plain;charset=utf-8"), U32s(7));
        var answer = Assert.Single(relay.Events, e => e.FdKind == FdKind.Pipe && e.ObjectId == 0);
        Assert.Equal(U32s(7), answer.Aux!);

        relay.Request(Conn, relay.Begin(7, 0).UInt(60));
        relay.Request(Conn, relay.Begin(60, 0).String("text/plain;charset=utf-8"));
        relay.Request(Conn, relay.Begin(8, 1).UInt(60).UInt(0));
        Assert.Null(relay.Compositor.ReadSelectionAsync("text/plain;charset=utf-8").Result);
        Assert.Empty(relay.To(Conn, 60, 1));
    }

    [Fact]
    public void TextInputFollowsTheKeyboardAndCarriesTheInputMethodsText()
    {
        var relay = Connect();
        var g = relay.Globals(Conn, Registry);
        Bind(relay, Conn, g, "zwp_text_input_manager_v3", 1, 70);
        CreateToplevel(relay);
        var surface = relay.Compositor.Toplevels.Single().Surface;
        relay.Request(Conn, relay.Begin(70, 1).UInt(71).UInt(Seat)); // get_text_input
        relay.Request(Conn, relay.Begin(Seat, 1).UInt(40)); // get_keyboard
        int changes = 0;
        relay.Compositor.TextInputChanged += () => changes++;

        // enter with the keyboard, after its enter (Wine switches to its IME's keyboard layout at the text input's);
        // nothing for the host until the app enables it (double-buffered: at commit)
        relay.Compositor.SetKeyboardFocus(surface);
        Assert.Equal(surface.Id, relay.Single(Conn, 71, 0).Args.ReadObject());
        Assert.True(relay.Events.IndexOf(relay.Single(Conn, 40, 1)) < relay.Events.IndexOf(relay.Single(Conn, 71, 0)));
        Assert.Null(relay.Compositor.TextInput);
        relay.Request(Conn, relay.Begin(71, 1)); // enable
        relay.Request(Conn, relay.Begin(71, 6).Int(10).Int(20).Int(1).Int(16)); // set_cursor_rectangle
        Assert.Null(relay.Compositor.TextInput);
        relay.Request(Conn, relay.Begin(71, 7)); // commit
        var target = relay.Compositor.TextInput;
        Assert.NotNull(target);
        Assert.Equal(surface, target.Surface);
        Assert.Equal(new RectI(10, 20, 1, 16), target.CursorRectangle);
        Assert.True(changes > 0);

        // Preedit: the cursor goes as UTF-8 offsets ("にほ" is 6 bytes); then the commit; each closed by done(commits)
        relay.Compositor.SendTextInput("にほん", 2, 2, null);
        var preedit = relay.Single(Conn, 71, 2).Args;
        Assert.Equal("にほん", preedit.ReadNonNullString());
        Assert.Equal(6, preedit.ReadInt());
        Assert.Equal(6, preedit.ReadInt());
        Assert.Equal(1u, relay.Single(Conn, 71, 5).Args.ReadUInt());
        relay.Compositor.SendTextInput(null, 0, 0, "日本");
        Assert.Equal("日本", relay.Single(Conn, 71, 3).Args.ReadNonNullString());
        Assert.Equal(2, relay.To(Conn, 71, 5).Count());

        // leave with the keyboard: the host has no target, and text goes nowhere
        relay.Compositor.SetKeyboardFocus(null);
        Assert.Equal(surface.Id, relay.Single(Conn, 71, 1).Args.ReadObject());
        Assert.Null(relay.Compositor.TextInput);
        relay.Compositor.SendTextInput("x", 1, 1, null);
        Assert.Single(relay.To(Conn, 71, 2));
    }

    [Fact]
    public void ClosingTheConnectionDestroysTheWindow()
    {
        var relay = Connect();
        bool destroyed = false;
        relay.Compositor.ToplevelCreated += t => t.Destroyed += _ => destroyed = true;
        CreateToplevel(relay);
        relay.CloseConn(Conn);
        Assert.True(destroyed);
        Assert.Empty(relay.Compositor.Toplevels);
    }
}

public class PositionerTests
{
    private static PositionerRules Menu(uint adjust) => new()
    {
        Width = 100, Height = 50, AnchorRect = new RectI(10, 10, 20, 20), Anchor = 8 /* bottom_right */,
        Gravity = 8 /* bottom_right */, ConstraintAdjustment = adjust,
    };

    [Fact]
    public void ThePopupGoesFromTheAnchorTowardsTheGravity() => Assert.Equal(new RectI(30, 30, 100, 50), Menu(0).Place(null));

    [Fact]
    public void AnOverflowingPopupFlips()
    {
        // Bounds ending at x = 120: 30 + 100 overflows to the right; flipped it goes left of the anchor rect
        var r = Menu(4 /* flip_x */).Place(new RectI(-200, -200, 320, 1000));
        Assert.Equal(new RectI(-90, 30, 100, 50), r);
    }

    [Fact]
    public void AnOverflowingPopupSlides()
    {
        var r = Menu(1 /* slide_x */).Place(new RectI(0, 0, 120, 1000));
        Assert.Equal(new RectI(20, 30, 100, 50), r);
    }

    [Fact]
    public void AnOverflowingPopupShrinks()
    {
        var r = Menu(32 /* resize_y */).Place(new RectI(0, 0, 1000, 60));
        Assert.Equal(new RectI(30, 30, 100, 30), r);
    }
}
