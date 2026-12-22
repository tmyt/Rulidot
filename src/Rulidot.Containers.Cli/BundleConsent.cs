using System.Globalization;
using System.Text;
using System.Text.Json;
using Rulidot.Containers.Bundles;

namespace Rulidot.Containers.Cli;

/// <summary>
/// What a bundle's own options take of the host (docs/bundles.md, Mounts): a host path it mounts, as its maker wrote
/// it, or host variables it passes by name or pattern. What the run's own options (the environment's, the command
/// line's) take is the runner's doing, and is not one of these.
/// </summary>
/// <param name="Written">As the bundle's option has it: a <c>-v</c>'s or <c>--mount</c>'s value (<c>..:/data</c>), or an <c>-e</c>'s name or pattern (<c>AWS_*</c>).</param>
/// <param name="Mount">The bind, its host path resolved where the run is (or as written, as the bundle is made); null for variables.</param>
/// <param name="Variables">For variables: the host's that it passes now, by name.</param>
internal sealed record BundleHostAccess(string Written, ContainerMount? Mount, IReadOnlyList<string> Variables)
{
    /// <summary>
    /// A short line of what it takes, read at a glance: <c>/home/u -> /data (read-write)</c>, <c>env AWS_* (AWS_REGION)</c>.
    /// At a run, the host path it mounts now and the variables there are now; as the bundle is made, as written.
    /// </summary>
    public string Describe(bool atRun)
    {
        if (Mount is not { } mount)
        {
            if (!atRun) return $"env {Written}";
            bool pattern = Written.AsSpan().IndexOfAny('*', '?') >= 0;
            return Variables.Count == 0 ? $"env {Written} ({(pattern ? "none set" : "not set")})"
                : pattern ? $"env {Written} ({string.Join(", ", Variables)})"
                : $"env {Written}";
        }
        string mode = mount.ReadOnly ? "read-only" : "read-write";
        if (!atRun) return $"{SourceOf(Written)} -> {mount.Target} ({mode})";
        bool missing = !Directory.Exists(mount.Source) && !File.Exists(mount.Source);
        return $"{mount.Source} -> {mount.Target} ({mode}{(missing ? ", will be created" : "")})";
    }

    // The host path of a -v (SOURCE:TARGET[:OPTIONS], C:\dir:TARGET) or a --mount (source=...)
    private static string SourceOf(string written)
    {
        foreach (string field in written.Split(','))
            if (field.StartsWith("source=", StringComparison.OrdinalIgnoreCase) || field.StartsWith("src=", StringComparison.OrdinalIgnoreCase))
                return field[(field.IndexOf('=') + 1)..];
        int colon = written.Length > 2 && char.IsAsciiLetter(written[0]) && written[1] == ':' && written[2] is '\\' or '/'
            ? written.IndexOf(':', 2)
            : written.IndexOf(':');
        return colon < 0 ? written : written[..colon];
    }
}

/// <summary>
/// A run's consent to what the bundle's own options take of the host (<see cref="BundleSettings.HostAccess"/>):
/// asked on the terminal before anything is mounted or made, once or for good. Remembered under the user's own
/// directory by the bundle's manifest's digest (<see cref="ContainerBundle.ManifestDigest"/>), never where the
/// bundle says (its data directory may be beside it, and go with it); a bundle that is made again is asked anew.
/// </summary>
internal static class BundleConsent
{
    /// <summary>The environment variable that allows what a bundle asks of the host without asking (any bundle's; <c>1</c> or <c>true</c>).</summary>
    public const string Variable = "RULIDOT_BUNDLE_ALLOW_HOST_ACCESS";

    /// <summary>Where a bundle's consent for good is kept.</summary>
    public static string RecordPath(ContainerBundle bundle, string? userDirectory = null)
        => Path.Combine(userDirectory ?? ContainerBundle.UserDirectory, ".allowed", bundle.ManifestDigest + ".json");

    /// <summary>Whether the run may take what the bundle asks of the host; what is told goes to <paramref name="output"/>.</summary>
    /// <param name="input">The terminal to ask on, or null where the run has none (its input or its error output is not one).</param>
    public static bool Check(ContainerBundle bundle, BundleSettings settings, Func<string, string?> environment, TextReader? input, TextWriter output, string? userDirectory = null)
    {
        var asked = settings.HostAccess;
        if (asked.Count == 0) return true;
        if (settings.AllowHostAccess || environment(Variable) is "1" or "true") return true;
        string record = RecordPath(bundle, userDirectory);
        if (File.Exists(record)) return true;

        string name = bundle.Manifest.Name;
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"{name} wants access to:");
        foreach (var access in asked) text.AppendLine(CultureInfo.InvariantCulture, $"  {access.Describe(atRun: true)}");
        if (input is null)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{name}: not allowed (no terminal to ask). Allow with {BundleSettings.Reserved} --allow-host-access or {Variable}=1");
            output.Write(text.ToString());
            output.Flush();
            return false;
        }
        text.Append("Allow? [y]es, [a]lways, [N]o: ");
        output.Write(text.ToString());
        output.Flush();
        switch (input.ReadLine()?.Trim().ToLowerInvariant())
        {
            case "y" or "yes":
                return true;
            case "a" or "always":
                Remember(bundle, asked, record);
                return true;
            default:
                output.WriteLine($"{name}: not allowed");
                return false;
        }
    }

    /// <summary>What is remembered of a bundle's consent, for <c>--info</c>: when, or null.</summary>
    public static DateTime? RememberedAt(ContainerBundle bundle, string? userDirectory = null)
        => RecordPath(bundle, userDirectory) is var path && File.Exists(path) ? File.GetLastWriteTime(path) : null;

    private static void Remember(ContainerBundle bundle, IReadOnlyList<BundleHostAccess> asked, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("bundle"u8, bundle.Manifest.Name);
        writer.WriteString("image"u8, bundle.Manifest.Image.Reference);
        writer.WriteString("path"u8, bundle.FilePath);
        writer.WriteString("allowed"u8, DateTimeOffset.Now);
        writer.WriteStartArray("access"u8);
        foreach (var access in asked) writer.WriteStringValue(access.Written);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
