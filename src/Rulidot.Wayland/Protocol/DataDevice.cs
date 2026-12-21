using System.Buffers.Binary;
using Rulidot.Wayland.Link;
using Rulidot.Wayland.Wire;

namespace Rulidot.Wayland.Protocol;

internal sealed class WlDataDeviceManager(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_data_device_manager";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: Client.Add(new WlDataSource(Client, args.ReadNewId(), Version)); break;
            case 1: // get_data_device(id, seat)
            {
                uint newId = args.ReadNewId();
                args.ReadObject();
                var device = Client.Add(new WlDataDevice(Client, newId, Version));
                Client.DataDevices.Add(device);
                Compositor.DataDevices.OnDeviceCreated(device);
                break;
            }
            default: throw BadOpcode(opcode);
        }
    }
}

/// <summary>What a selection offers: an app's <see cref="WlDataSource"/>, or the host's <see cref="HostSelection"/>.</summary>
internal interface ISelectionSource
{
    IReadOnlyList<string> MimeTypes { get; }
}

/// <summary>
/// The host's own selection (its clipboard), offered to apps like an app's: the bytes of each mime type, written into
/// a receive's pipe by the relay.
/// </summary>
internal sealed class HostSelection(IReadOnlyList<KeyValuePair<string, byte[]>> payloads) : ISelectionSource
{
    public IReadOnlyList<string> MimeTypes { get; } = [.. payloads.Select(p => p.Key).Distinct()];

    public byte[]? Bytes(string mime) => payloads.FirstOrDefault(p => p.Key == mime).Value;
}

internal sealed class WlDataSource(WaylandClient client, uint id, uint version) : Resource(client, id, version), ISelectionSource
{
    public override string Interface => "wl_data_source";

    public List<string> MimeTypes { get; } = [];

    IReadOnlyList<string> ISelectionSource.MimeTypes => MimeTypes;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0:
            {
                string mime = args.ReadNonNullString();
                if (!MimeTypes.Contains(mime)) MimeTypes.Add(mime);
                break;
            }
            case 1: DestroySelf(); break;
            case 2: args.ReadUInt(); break; // set_actions (v3): drag and drop only
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>send(mime, fd) for a receive the relay parked under <paramref name="token"/>.</summary>
    public void Send(string mime, uint token)
    {
        var wire = Event(1).String(mime).End();
        Span<byte> aux = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(aux, token);
        Compositor.SendFdMessage(Client, FdKind.Pipe, wire, aux);
    }

    /// <summary>send(mime, fd) for the host's read <paramref name="readId"/>: the relay makes the pipe and reads it.</summary>
    public void SendToHost(string mime, uint readId, uint maxBytes)
    {
        var wire = Event(1).String(mime).End();
        Span<byte> aux = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(aux, readId);
        BinaryPrimitives.WriteUInt32LittleEndian(aux[4..], maxBytes);
        Compositor.SendFdMessage(Client, FdKind.PipeRead, wire, aux);
    }

    public void Cancelled()
    {
        if (!IsDestroyed) Event(2).End();
    }

    internal override void OnDestroyed() => Compositor.DataDevices.OnSourceDestroyed(this);
}

internal sealed class WlDataDevice(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_data_device";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: // start_drag(source, origin, icon, serial): drags between apps are not supported
            {
                var source = Client.GetOptional<WlDataSource>(args.ReadObject());
                args.ReadObject(); args.ReadObject(); args.ReadUInt();
                source?.Cancelled();
                break;
            }
            case 1: // set_selection(source, serial)
            {
                var source = Client.GetOptional<WlDataSource>(args.ReadObject());
                args.ReadUInt();
                Compositor.DataDevices.SetSelection(Client, source);
                break;
            }
            case 2: DestroySelf(); break; // release (v2)
            default: throw BadOpcode(opcode);
        }
    }

    /// <summary>Introduces an offer of the selection (data_offer, its mime types, selection) or clears it.</summary>
    public void SendSelection(ISelectionSource? source)
    {
        if (source is null)
        {
            Event(5).Object(0).End();
            return;
        }
        var offer = Client.Add(new WlDataOffer(Client, Client.AllocateServerId(), Version, source));
        Event(0).UInt(offer.Id).End();
        foreach (var mime in source.MimeTypes) offer.Offer(mime);
        Event(5).Object(offer.Id).End();
    }

    internal override void OnDestroyed() => Client.DataDevices.Remove(this);
}

internal sealed class WlDataOffer(WaylandClient client, uint id, uint version, ISelectionSource source) : Resource(client, id, version)
{
    public override string Interface => "wl_data_offer";

    public ISelectionSource Source { get; } = source;

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: args.ReadUInt(); args.ReadString(); break; // accept: drag and drop only
            case 1: // receive(mime, fd): arrives as FDMSG pipe, the fd parked by the relay under a token
            {
                string mime = args.ReadNonNullString();
                if (Compositor.TakePipeToken() is not { } token) break;
                if (Source is WlDataSource { IsDestroyed: false, Client.IsClosed: false } s && s.MimeTypes.Contains(mime)) s.Send(mime, token);
                // The host's bytes, written by the relay (one that can: else the app would wait for them forever)
                else if (Source is HostSelection host && host.Bytes(mime) is { } bytes && Compositor.SelectionBridged) Compositor.WritePipe(Client, token, bytes);
                else Compositor.ClosePipe(Client, token);
                break;
            }
            case 2: DestroySelf(); break;
            case 3: break; // finish (v3)
            case 4: args.ReadUInt(); args.ReadUInt(); break; // set_actions (v3)
            default: throw BadOpcode(opcode);
        }
    }

    public void Offer(string mime) => Event(0).String(mime).End();

}

/// <summary>The selection (the clipboard) between apps, and the host's.</summary>
internal sealed class DataDevices(WaylandCompositor compositor)
{
    public ISelectionSource? Selection { get; private set; }

    public void SetSelection(WaylandClient client, WlDataSource? source)
    {
        if (source == Selection) return;
        var old = Selection;
        Selection = source;
        (old as WlDataSource)?.Cancelled();
        compositor.Trace($"selection: {(source is null ? "cleared" : $"{client} offers {string.Join(", ", source.MimeTypes)}")}");
        if (source is not null) compositor.OnAppSelection(source);
        SendToFocus();
    }

    /// <summary>The host's selection replaces the apps' (null: the host has none; an app's stays).</summary>
    public void SetHostSelection(HostSelection? host)
    {
        if (host is null && Selection is not HostSelection) return;
        var old = Selection;
        Selection = host;
        (old as WlDataSource)?.Cancelled();
        compositor.Trace($"selection: {(host is null ? "cleared" : $"the host offers {string.Join(", ", host.MimeTypes)}")}");
        SendToFocus();
    }

    public void OnDeviceCreated(WlDataDevice device)
    {
        if (compositor.Seat.KeyboardFocus?.Client == device.Client) device.SendSelection(Selection);
    }

    public void OnKeyboardFocus(WaylandClient client)
    {
        foreach (var device in client.DataDevices) device.SendSelection(Selection);
    }

    public void OnSourceDestroyed(WlDataSource source)
    {
        if (Selection != source) return;
        Selection = null;
        SendToFocus();
    }

    private void SendToFocus()
    {
        if (compositor.Seat.KeyboardFocus is not { IsDestroyed: false } focus) return;
        foreach (var device in focus.Client.DataDevices) device.SendSelection(Selection);
    }
}
