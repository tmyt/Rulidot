using System.Text.Json;
using Rulidot.Containers.Images;
using Rulidot.Host;

namespace Rulidot.Containers.Bundles;

/// <summary>
/// What a bundle holds and how it runs: the image (its config as pulled, its layers' places in the file) and the
/// options of <c>rulic run</c> it was made with, kept as they were written and read when it runs (a bundle is
/// <c>rulic run</c>, deferred: docs/bundles.md).
/// </summary>
public sealed record BundleManifest
{
    /// <summary>The format's number (<see cref="BundleFile.Format"/>).</summary>
    public int Format { get; init; } = BundleFile.Format;

    /// <summary>The bundle's name: its messages', its hostname's, its data directory's.</summary>
    public required string Name { get; init; }

    /// <summary>When it was made.</summary>
    public DateTimeOffset Created { get; init; }

    /// <summary>The Rulidot that made it (rulic's version).</summary>
    public string? Rulidot { get; init; }

    /// <summary>The image.</summary>
    public required BundleImage Image { get; init; }

    /// <summary>The image's layers' erofs images in the file, lowest first, laid out as a disk of layers is (each at a multiple of 4 KiB from the first).</summary>
    public IReadOnlyList<BundleSection> Layers { get; init; } = [];

    /// <summary>The options of <c>rulic run</c> it was made with, as they were written (<c>["--publish", "8080:80"]</c>).</summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    /// <summary>The command it runs when it is given no arguments; null: the image's.</summary>
    public IReadOnlyList<string>? Command { get; init; }

    /// <summary>What a run may change of the options.</summary>
    public BundleRuntimeOptions RuntimeOptions { get; init; } = BundleRuntimeOptions.All;

    /// <summary>Where its volumes are kept: <c>user</c> (the user's data directory), <c>exe</c> (beside the executable) or a path (from the executable's directory).</summary>
    public string DataDirectory { get; init; } = "user";
}

/// <summary>The image of a bundle, as it was pulled.</summary>
public sealed record BundleImage
{
    /// <summary>The reference it was bundled by (<c>docker.io/library/nginx:alpine</c>).</summary>
    public required string Reference { get; init; }

    /// <summary>Its ID (its config's digest).</summary>
    public required string Id { get; init; }

    /// <summary>The digests it was pulled by.</summary>
    public IReadOnlyList<string> RepoDigests { get; init; } = [];

    /// <summary>When it was built, if it says.</summary>
    public DateTimeOffset? Created { get; init; }

    /// <summary>When it was pulled.</summary>
    public DateTimeOffset Pulled { get; init; }

    /// <summary>What a container of it starts with.</summary>
    public ContainerConfig Config { get; init; } = new();

    /// <summary>The image's config file as it was pulled, which the manifest holds (<see cref="Config"/> is read from it); null when it is not to be written.</summary>
    internal byte[]? ConfigJson { get; init; }
}

/// <summary>A stretch of the bundle's file.</summary>
/// <param name="Offset">Where it starts, from the file's start.</param>
/// <param name="Length">Its length.</param>
/// <param name="Sha256">Its SHA-256, hexadecimal.</param>
public sealed record BundleSection(
    long Offset,
    long Length,
    string Sha256);

/// <summary>What a run of a bundle may change of the options it was made with (docs/bundles.md, Arguments).</summary>
public enum BundleRuntimeOptions
{
    /// <summary>The environment (<c>RULIDOT_BUNDLE_OPTIONS</c>) and the command line (<c>--rulidot ... --</c> as the first arguments).</summary>
    All,

    /// <summary>The environment only: every argument is the container's.</summary>
    Env,

    /// <summary>Nothing: the bundle runs as it was made.</summary>
    None,
}

/// <summary>
/// A bundle's manifest as JSON (<see cref="Utf8Json"/>: read and written by the code here, not by the serializer,
/// whose contracts cost a start what a container's start no longer pays). The image's config is the config file as
/// it was pulled (<see cref="BundleImage.ConfigJson"/>), read as the store reads it.
/// </summary>
internal static class BundleJson
{
    private static readonly JsonReaderOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static BundleManifest Parse(ReadOnlySpan<byte> json)
    {
        var manifest = Utf8Json.Parse(json, ReadManifest, Options);
        if (manifest.Format != BundleFile.Format)
            throw new InvalidDataException($"the bundle's format is {manifest.Format}, which this Rulidot does not read (it reads {BundleFile.Format})");
        return manifest;
    }

    public static byte[] Write(BundleManifest manifest)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format"u8, manifest.Format);
            writer.WriteString("name"u8, manifest.Name);
            writer.WriteString("created"u8, manifest.Created);
            writer.WriteStringUnlessNull("rulidot"u8, manifest.Rulidot);
            writer.WriteStartObject("image"u8);
            var image = manifest.Image;
            writer.WriteString("reference"u8, image.Reference);
            writer.WriteString("id"u8, image.Id);
            writer.WriteStrings("repoDigests"u8, image.RepoDigests);
            writer.WriteStringUnlessNull("created"u8, image.Created);
            writer.WriteString("pulled"u8, image.Pulled);
            if (image.ConfigJson is { Length: > 0 } config)
            {
                writer.WritePropertyName("config"u8);
                writer.WriteRawValue(config.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? config.AsSpan(3) : config);
            }
            writer.WriteEndObject();
            writer.WriteList("layers"u8, manifest.Layers, static (w, layer) =>
            {
                w.WriteStartObject();
                w.WriteNumber("offset"u8, layer.Offset);
                w.WriteNumber("length"u8, layer.Length);
                w.WriteString("sha256"u8, layer.Sha256);
                w.WriteEndObject();
            });
            writer.WriteStrings("options"u8, manifest.Options);
            writer.WriteStrings("command"u8, manifest.Command);
            writer.WriteString("runtimeOptions"u8, manifest.RuntimeOptions switch
            {
                BundleRuntimeOptions.Env => "env",
                BundleRuntimeOptions.None => "none",
                _ => "all",
            });
            writer.WriteString("dataDirectory"u8, manifest.DataDirectory);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static BundleManifest ReadManifest(ref Utf8JsonReader reader)
    {
        reader.ExpectObject();
        int format = 0;
        string? name = null, rulidot = null, dataDirectory = null;
        DateTimeOffset created = default;
        BundleImage? image = null;
        List<BundleSection>? layers = null;
        List<string>? options = null, command = null;
        var runtime = BundleRuntimeOptions.All;
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("format"u8)) format = reader.ReadInt32();
            else if (reader.ValueTextEquals("name"u8)) name = reader.ReadString();
            else if (reader.ValueTextEquals("created"u8)) created = reader.ReadDateTimeOffset();
            else if (reader.ValueTextEquals("rulidot"u8)) rulidot = reader.ReadString();
            else if (reader.ValueTextEquals("image"u8)) image = reader.ReadObject(ReadImage);
            else if (reader.ValueTextEquals("layers"u8)) layers = reader.ReadList(ReadSection);
            else if (reader.ValueTextEquals("options"u8)) options = reader.ReadStrings();
            else if (reader.ValueTextEquals("command"u8)) command = reader.ReadStrings();
            else if (reader.ValueTextEquals("runtimeOptions"u8))
                runtime = reader.ReadString() switch
                {
                    null or "all" => BundleRuntimeOptions.All,
                    "env" => BundleRuntimeOptions.Env,
                    "none" => BundleRuntimeOptions.None,
                    var other => throw new JsonException($"runtimeOptions {other}: all, env or none"),
                };
            else if (reader.ValueTextEquals("dataDirectory"u8)) dataDirectory = reader.ReadString();
            else reader.SkipValue();
        }
        return new BundleManifest
        {
            Format = format,
            Name = name ?? throw new JsonException("the manifest has no name"),
            Created = created,
            Rulidot = rulidot,
            Image = image ?? throw new JsonException("the manifest has no image"),
            Layers = layers ?? [],
            Options = options ?? [],
            Command = command,
            RuntimeOptions = runtime,
            DataDirectory = dataDirectory ?? "user",
        };
    }

    private static BundleImage ReadImage(ref Utf8JsonReader reader)
    {
        reader.ExpectObject();
        string? reference = null, id = null;
        List<string>? digests = null;
        DateTimeOffset? created = null;
        DateTimeOffset pulled = default;
        ImageConfigFile? config = null;
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("reference"u8)) reference = reader.ReadString();
            else if (reader.ValueTextEquals("id"u8)) id = reader.ReadString();
            else if (reader.ValueTextEquals("repoDigests"u8)) digests = reader.ReadStrings();
            else if (reader.ValueTextEquals("created"u8)) created = reader.ReadDateTimeOffsetOrNull();
            else if (reader.ValueTextEquals("pulled"u8)) pulled = reader.ReadDateTimeOffset();
            else if (reader.ValueTextEquals("config"u8)) config = reader.ReadObject(OciJson.ReadImageConfig);
            else reader.SkipValue();
        }
        return new BundleImage
        {
            Reference = reference ?? throw new JsonException("the manifest's image has no reference"),
            Id = id ?? throw new JsonException("the manifest's image has no ID"),
            RepoDigests = digests ?? [],
            Created = created,
            Pulled = pulled,
            Config = config?.Config ?? new ContainerConfig(),
        };
    }

    private static BundleSection ReadSection(ref Utf8JsonReader reader)
    {
        reader.ExpectObject();
        long offset = 0, length = 0;
        string? sha256 = null;
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("offset"u8)) offset = reader.ReadInt64();
            else if (reader.ValueTextEquals("length"u8)) length = reader.ReadInt64();
            else if (reader.ValueTextEquals("sha256"u8)) sha256 = reader.ReadString();
            else reader.SkipValue();
        }
        return new BundleSection(offset, length, sha256 ?? "");
    }
}
