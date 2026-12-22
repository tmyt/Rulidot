using Rulidot.Containers.Images;

namespace Rulidot.Containers;

/// <summary>What a container runs, once its spec is laid over its image's config (Docker's rules).</summary>
/// <param name="Entrypoint">The entrypoint.</param>
/// <param name="Cmd">The command, after the entrypoint.</param>
/// <param name="Env">The environment (<c>NAME=VALUE</c>), PATH among it.</param>
/// <param name="WorkingDir">The working directory.</param>
/// <param name="User">The user (empty for root).</param>
/// <param name="StopSignal">The signal that stops it.</param>
internal sealed record ResolvedContainerConfig(List<string> Entrypoint, List<string> Cmd, List<string> Env, string WorkingDir, string User, string StopSignal)
{
    /// <summary>The program and its arguments: the entrypoint, then the command.</summary>
    public IReadOnlyList<string> Args => [.. Entrypoint, .. Cmd];
}

internal static class ContainerConfigs
{
    /// <summary>The PATH of a container whose image sets none (Docker's).</summary>
    public const string DefaultPath = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>
    /// A spec over its image's config, as Docker lays them: an entrypoint given replaces the image's and its command
    /// (the spec's command follows it), else a command given replaces the image's command; the spec's environment
    /// over the image's; the working directory, the user and the stop signal the spec's, else the image's.
    /// </summary>
    /// <exception cref="ContainerException">There is no command.</exception>
    /// <exception cref="FormatException">An environment variable's name is not one.</exception>
    public static ResolvedContainerConfig Resolve(ContainerSpec spec, ContainerConfig config)
    {
        List<string> entrypoint, cmd;
        if (spec.Entrypoint is not null)
        {
            entrypoint = [.. spec.Entrypoint];
            cmd = [.. spec.Command ?? []];
        }
        else
        {
            entrypoint = [.. config.Entrypoint ?? []];
            cmd = spec.Command is { Count: > 0 } command ? [.. command] : [.. config.Cmd ?? []];
        }
        if (entrypoint.Count + cmd.Count == 0) throw new ContainerException("no command specified");

        var env = new List<string>(config.Env ?? []);
        foreach (var (key, value) in spec.Environment)
        {
            if (key.Length == 0 || key.Contains('=')) throw new FormatException($"invalid environment variable name \"{key}\"");
            int existing = env.FindIndex(e => e.StartsWith(key + "=", StringComparison.Ordinal) || e == key);
            if (existing >= 0) env[existing] = $"{key}={value}";
            else env.Add($"{key}={value}");
        }
        if (!env.Any(e => e.StartsWith("PATH=", StringComparison.Ordinal))) env.Insert(0, DefaultPath);

        return new ResolvedContainerConfig(entrypoint, cmd, env,
            WorkingDir: spec.WorkingDirectory is { Length: > 0 } w ? w : config.WorkingDir is { Length: > 0 } iw ? iw : "/",
            User: spec.User ?? config.User ?? "",
            StopSignal: spec.StopSignal ?? config.StopSignal ?? "SIGTERM");
    }
}
