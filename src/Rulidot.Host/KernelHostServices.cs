namespace Rulidot.Host;

/// <summary>
/// One machine's host operations. Devices register during construction, before
/// any CPU starts. Each part gets only the resolver for its own module and CPU.
/// </summary>
internal sealed class KernelHostServices
{
    private readonly Dictionary<(string Module, int Cpu), Func<string, Delegate>> _resolvers = [];

    public void Register(string module, int cpu, Func<string, Delegate> resolve) =>
        _resolvers.Add((module, cpu), resolve);

    public Func<string, Delegate>? For(string module, int cpu) =>
        _resolvers.GetValueOrDefault((module, cpu));
}
