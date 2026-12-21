using System.Text;
using Rulidot.Wayland.Wire;

namespace Rulidot.Wayland.Protocol;

internal sealed class TextInputManager(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "zwp_text_input_manager_v3";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // get_text_input(id, seat)
            {
                uint newId = args.ReadNewId();
                args.ReadObject();
                var input = Client.Add(new TextInput(Client, newId, Version));
                Client.TextInputs.Add(input);
                Compositor.TextInputs.OnCreated(input);
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

/// <summary>
/// An app's text input (zwp_text_input_v3): where it wants text from the host's input method, which the host sends as
/// preedit and committed text. Its state is double-buffered: requests change the pending state, commit applies it.
/// </summary>
internal sealed class TextInput(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    private bool _pendingEnabled;
    private RectI _pendingCursor;
    private uint _pendingPurpose;
    private uint _commits;

    public override string Interface => "zwp_text_input_v3";

    /// <summary>The surface it was told it has the keyboard of (enter), until leave.</summary>
    public WlSurface? Entered { get; private set; }
    public bool Enabled { get; private set; }
    /// <summary>The text cursor, surface-local.</summary>
    public RectI CursorRectangle { get; private set; }
    /// <summary>zwp_text_input_v3.content_purpose (8 = password, 9 = pin).</summary>
    public uint ContentPurpose { get; private set; }

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: DestroySelf(); break;
            case 1: // enable: starts from the initial state
                _pendingEnabled = true;
                _pendingCursor = default;
                _pendingPurpose = 0;
                break;
            case 2: _pendingEnabled = false; break; // disable
            case 3: args.ReadNonNullString(); args.ReadInt(); args.ReadInt(); break; // set_surrounding_text: unused
            case 4: args.ReadUInt(); break; // set_text_change_cause
            case 5: args.ReadUInt(); _pendingPurpose = args.ReadUInt(); break; // set_content_type(hint, purpose)
            case 6: _pendingCursor = new RectI(args.ReadInt(), args.ReadInt(), args.ReadInt(), args.ReadInt()); break;
            case 7: // commit
                _commits++;
                Enabled = _pendingEnabled;
                CursorRectangle = _pendingCursor;
                ContentPurpose = _pendingPurpose;
                Compositor.OnTextInputChanged();
                break;
            default: throw BadOpcode(opcode);
        }
    }

    public void Enter(WlSurface surface)
    {
        if (Entered == surface) return;
        if (Entered is { } old) Leave(old);
        Entered = surface;
        Event(0).Object(surface.Id).End();
    }

    public void Leave(WlSurface surface)
    {
        if (Entered != surface) return;
        Entered = null;
        if (!surface.IsDestroyed) Event(1).Object(surface.Id).End();
    }

    /// <summary>
    /// The input method's text: <paramref name="commit"/> inserted, then <paramref name="preedit"/> shown at the
    /// cursor (null: none), with its cursor at UTF-16 indexes, applied together (done).
    /// </summary>
    public void Send(string? preedit, int cursorBegin, int cursorEnd, string? commit)
    {
        if (commit is not null) Event(3).String(commit).End();
        if (preedit is not null) Event(2).String(preedit).Int(Utf8Offset(preedit, cursorBegin)).Int(Utf8Offset(preedit, cursorEnd)).End();
        Event(5).UInt(_commits).End();
    }

    private static int Utf8Offset(string text, int index) => index < 0 ? -1 : Encoding.UTF8.GetByteCount(text.AsSpan(0, Math.Min(index, text.Length)));

    internal override void OnDestroyed()
    {
        Client.TextInputs.Remove(this);
        Compositor.OnTextInputChanged();
    }
}

/// <summary>The apps' text inputs: they follow the keyboard (enter and leave with wl_keyboard's).</summary>
internal sealed class TextInputs(WaylandCompositor compositor)
{
    public void OnCreated(TextInput input)
    {
        if (compositor.Seat.KeyboardFocus is { IsDestroyed: false } focus && focus.Client == input.Client) input.Enter(focus);
    }

    public void OnKeyboardLeft(WlSurface? old)
    {
        if (old is not null && !old.Client.IsClosed)
        {
            foreach (var input in old.Client.TextInputs) input.Leave(old);
        }
        compositor.OnTextInputChanged();
    }

    public void OnKeyboardEntered(WlSurface now)
    {
        foreach (var input in now.Client.TextInputs) input.Enter(now);
        compositor.OnTextInputChanged();
    }

    /// <summary>The enabled text input of the surface with the keyboard, if any.</summary>
    public TextInput? Active => compositor.Seat.KeyboardFocus is { IsDestroyed: false } focus
        ? focus.Client.TextInputs.FirstOrDefault(t => t.Enabled && t.Entered == focus)
        : null;
}
