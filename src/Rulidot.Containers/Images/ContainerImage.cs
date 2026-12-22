using System.Text.Json;
using Rulidot.Containers.Internal;
using Rulidot.Host;

namespace Rulidot.Containers.Images;

/// <summary>An image in the store.</summary>
public sealed class ContainerImage
{
    internal ContainerImage(ImageRecord record, IReadOnlyDictionary<string, LayerRecord> layers)
    {
        Id = record.Id;
        ManifestDigest = record.Manifest;
        RepoTags = [.. record.RepoTags];
        RepoDigests = [.. record.RepoDigests];
        Created = ImageConfigFile.ParseTime(record.Created);
        Architecture = record.Architecture;
        Os = record.Os;
        Variant = record.Variant;
        Pulled = record.Pulled;
        LastTagTime = record.LastTagTime;
        Layers = [.. record.Layers.Select(digest => layers.TryGetValue(digest, out var layer)
            ? new ImageLayer(digest, layer.MediaType, layer.Size, layer.DiffId, layer.UnpackedSize)
            : new ImageLayer(digest, "", 0, "", 0))];
    }

    /// <summary>The image's ID: its config's digest (<c>sha256:...</c>).</summary>
    public string Id { get; }

    /// <summary>The first 12 hexadecimal digits of the ID, as Docker shows it.</summary>
    public string ShortId => Digests.Short(Id);

    /// <summary>The digest of the image's manifest (the linux/arm64 one, when it was pulled through an index).</summary>
    public string ManifestDigest { get; }

    /// <summary>Tags, fully qualified (<c>docker.io/library/redis:7-alpine</c>).</summary>
    public IReadOnlyList<string> RepoTags { get; }

    /// <summary>The digests it was pulled by, fully qualified (<c>docker.io/library/redis@sha256:...</c>, the index's digest for a multi-platform image).</summary>
    public IReadOnlyList<string> RepoDigests { get; }

    /// <summary>When the image was built, if its config says.</summary>
    public DateTimeOffset? Created { get; }

    public string Architecture { get; }
    public string Os { get; }
    public string? Variant { get; }

    /// <summary>When it was pulled.</summary>
    public DateTimeOffset Pulled { get; }

    /// <summary>When it was last tagged.</summary>
    public DateTimeOffset? LastTagTime { get; }

    /// <summary>The layers, bottom first.</summary>
    public IReadOnlyList<ImageLayer> Layers { get; }

    /// <summary>The size of the layers unpacked (what Docker shows as an image's size).</summary>
    public long Size => Layers.Sum(l => l.UnpackedSize);

    /// <summary>The size of the layers as pulled.</summary>
    public long ContentSize => Layers.Sum(l => l.Size);

    /// <summary>Whether the image has no tags (Docker's <c>&lt;none&gt;</c>, "dangling").</summary>
    public bool IsDangling => RepoTags.Count == 0;
}

/// <summary>A layer of an image.</summary>
/// <param name="Digest">The digest of the blob as pulled.</param>
/// <param name="MediaType">Its media type.</param>
/// <param name="Size">The blob's size.</param>
/// <param name="DiffId">The digest of its tar (unpacked), from the image's config.</param>
/// <param name="UnpackedSize">The size of its tar.</param>
public sealed record ImageLayer(string Digest, string MediaType, long Size, string DiffId, long UnpackedSize);

/// <summary>What a pull reports as it goes.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Id">The layer's short digest, for layer events.</param>
/// <param name="Current">Bytes so far (<see cref="PullProgressKind.Downloading"/>, <see cref="PullProgressKind.Extracting"/>).</param>
/// <param name="Total">Bytes in all.</param>
/// <param name="Message">The text of a <see cref="PullProgressKind.Status"/> event.</param>
public readonly record struct PullProgress(PullProgressKind Kind, string? Id = null, long Current = 0, long Total = 0, string? Message = null);

/// <summary>An image loaded from an archive (<see cref="ImageService.LoadAsync"/>), and the tags the archive gave it (fully qualified).</summary>
public sealed record LoadedImage(ContainerImage Image, IReadOnlyList<string> Tags);

public enum PullProgressKind
{
    /// <summary>A line about the pull as a whole (<c>7-alpine: Pulling from library/redis</c>, <c>Digest: ...</c>).</summary>
    Status,
    /// <summary>A layer to pull.</summary>
    Waiting,
    /// <summary>A layer is already in the store.</summary>
    AlreadyExists,
    /// <summary>A layer is being downloaded.</summary>
    Downloading,
    /// <summary>A layer is downloaded and being checked (its tar against the config's diff ID).</summary>
    Verifying,
    /// <summary>A layer is being made the erofs image containers' roots are made of (Docker's "Extracting"; <see cref="PullProgress.Current"/> bytes of its tar of <see cref="PullProgress.Total"/>).</summary>
    Extracting,
    /// <summary>A layer is pulled.</summary>
    Complete,
}

/// <summary>What a pull did.</summary>
/// <param name="Image">The image.</param>
/// <param name="Digest">The digest pulled (an index's, for a multi-platform image).</param>
/// <param name="Updated">Whether the tag now names an image it did not before (Docker's "Downloaded newer image").</param>
public sealed record PullResult(ContainerImage Image, string Digest, bool Updated);

/// <summary>What removing an image did: a reference untagged, or an image deleted (one of the two).</summary>
public sealed record ImageDeleteResult(string? Untagged, string? Deleted);

/// <summary>What pruning images did.</summary>
public sealed record ImagePruneResult(IReadOnlyList<ImageDeleteResult> Deleted, long SpaceReclaimed);

/// <summary>No image has that name or ID.</summary>
public sealed class ImageNotFoundException(string nameOrId) : Exception($"no such image: {nameOrId}")
{
    public string NameOrId { get; } = nameOrId;
}

/// <summary>An image cannot be removed as asked (it has other tags, or containers use it).</summary>
public sealed class ImageConflictException(string message) : Exception(message);

// The store's record of images (images.json)
internal sealed class ImageIndexFile : IJsonValue<ImageIndexFile>
{
    public List<ImageRecord> Images { get; set; } = [];

    /// <summary>Layers by the digest of their blob, checked against their diff IDs once.</summary>
    public Dictionary<string, LayerRecord> Layers { get; set; } = [];

    public static ImageIndexFile ReadJson(ref Utf8JsonReader reader)
    {
        var file = new ImageIndexFile();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("images"u8)) file.Images = reader.ReadList<ImageRecord>() ?? [];
            else if (reader.ValueTextEquals("layers"u8)) file.Layers = reader.ReadDictionary(LayerRecord.ReadJson) ?? [];
            else reader.SkipValue();
        }
        return file;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteList("images"u8, Images);
        writer.WriteDictionary("layers"u8, Layers, static (writer, layer) => layer.WriteJson(writer));
        writer.WriteEndObject();
    }
}

internal sealed class ImageRecord : IJsonValue<ImageRecord>
{
    public string Id { get; set; } = "";
    public string Manifest { get; set; } = "";
    public List<string> Indexes { get; set; } = [];
    public List<string> RepoTags { get; set; } = [];
    public List<string> RepoDigests { get; set; } = [];
    public string? Created { get; set; }
    public string Architecture { get; set; } = "";
    public string Os { get; set; } = "";
    public string? Variant { get; set; }
    public List<string> Layers { get; set; } = [];
    public DateTimeOffset Pulled { get; set; }
    public DateTimeOffset? LastTagTime { get; set; }

    public static ImageRecord ReadJson(ref Utf8JsonReader reader)
    {
        var image = new ImageRecord();
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("id"u8)) image.Id = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("manifest"u8)) image.Manifest = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("indexes"u8)) image.Indexes = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("repoTags"u8)) image.RepoTags = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("repoDigests"u8)) image.RepoDigests = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("created"u8)) image.Created = reader.ReadString();
            else if (reader.ValueTextEquals("architecture"u8)) image.Architecture = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("os"u8)) image.Os = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("variant"u8)) image.Variant = reader.ReadString();
            else if (reader.ValueTextEquals("layers"u8)) image.Layers = reader.ReadStrings() ?? [];
            else if (reader.ValueTextEquals("pulled"u8)) image.Pulled = reader.ReadDateTimeOffset();
            else if (reader.ValueTextEquals("lastTagTime"u8)) image.LastTagTime = reader.ReadDateTimeOffsetOrNull();
            else reader.SkipValue();
        }
        return image;
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, Id);
        writer.WriteString("manifest"u8, Manifest);
        writer.WriteStrings("indexes"u8, Indexes);
        writer.WriteStrings("repoTags"u8, RepoTags);
        writer.WriteStrings("repoDigests"u8, RepoDigests);
        writer.WriteStringUnlessNull("created"u8, Created);
        writer.WriteString("architecture"u8, Architecture);
        writer.WriteString("os"u8, Os);
        writer.WriteStringUnlessNull("variant"u8, Variant);
        writer.WriteStrings("layers"u8, Layers);
        writer.WriteString("pulled"u8, Pulled);
        writer.WriteStringUnlessNull("lastTagTime"u8, LastTagTime);
        writer.WriteEndObject();
    }
}

internal sealed record LayerRecord(string MediaType, long Size, string DiffId, long UnpackedSize) : IJsonValue<LayerRecord>
{
    public static LayerRecord ReadJson(ref Utf8JsonReader reader)
    {
        string mediaType = "", diffId = "";
        long size = 0, unpackedSize = 0;
        reader.ExpectObject();
        while (reader.NextProperty())
        {
            if (reader.ValueTextEquals("mediaType"u8)) mediaType = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("size"u8)) size = reader.ReadInt64();
            else if (reader.ValueTextEquals("diffId"u8)) diffId = reader.ReadString() ?? "";
            else if (reader.ValueTextEquals("unpackedSize"u8)) unpackedSize = reader.ReadInt64();
            else reader.SkipValue();
        }
        return new LayerRecord(mediaType, size, diffId, unpackedSize);
    }

    public void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("mediaType"u8, MediaType);
        writer.WriteNumber("size"u8, Size);
        writer.WriteString("diffId"u8, DiffId);
        writer.WriteNumber("unpackedSize"u8, UnpackedSize);
        writer.WriteEndObject();
    }
}
