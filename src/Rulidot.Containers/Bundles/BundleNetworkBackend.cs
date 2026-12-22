using System.Net;
using System.Net.Sockets;
using Rulidot.Networking;

namespace Rulidot.Containers.Bundles;

/// <summary>
/// A bundle's container's transport: the host's sockets, as for a container on <c>bridge</c> alone; the host's
/// names for itself (<c>host.docker.internal</c>, <c>gateway.docker.internal</c>) answered with the machine's gateway,
/// which reaches the host's loopback; with <c>--network none</c>, the host's loopback alone.
/// </summary>
internal sealed class BundleNetworkBackend(bool isolated) : INetworkBackend
{
    private readonly SocketNetworkBackend _outside = new();

    public INetworkConnection Connect(string host, int port, INetworkConnectionEvents events)
    {
        if (IsLoopback(host)) return _outside.Connect("127.0.0.1", port, events);
        return isolated ? StreamFlow.Refused(events) : _outside.Connect(host, port, events);
    }

    public INetworkDatagramSocket? OpenUdp(string host, int port, INetworkDatagramEvents events)
    {
        if (IsLoopback(host)) return _outside.OpenUdp("127.0.0.1", port, events);
        return isolated ? null : _outside.OpenUdp(host, port, events);
    }

    public Task<IPAddress[]> LookupAsync(string name, CancellationToken cancellationToken = default)
    {
        string wanted = name.TrimEnd('.');
        if (wanted.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase) || wanted.Equals("gateway.docker.internal", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<IPAddress[]>([IPAddress.Parse(ContainerNetworkBackend.MachineGateway)]);
        if (isolated) throw new SocketException((int)SocketError.HostNotFound);
        return _outside.LookupAsync(wanted, cancellationToken);
    }

    private static bool IsLoopback(string host) => IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);

    public void Dispose() => _outside.Dispose();
}
