using System.Formats.Tar;
using System.Text.Json;
using Rulidot.Containers.Internal;
using Rulidot.Host;

namespace Rulidot.Containers.Images;

/// <summary>An image an archive holds, as the archive names it (<see cref="ImageArchive.Read"/>).</summary>
/// <param name="Name">What to call it in messages: its first tag, or its config's name in the archive.</param>
/// <param name="ConfigFile">Its config's file (extracted).</param>
/// <param name="ConfigDigest">The config's digest, where the archive says it (an OCI layout).</param>
/// <param name="Layers">Its layers, lowest first.</param>
/// <param name="ManifestFile">Its manifest's file (an OCI layout's), or null: one is made (docker save's has none per image).</param>
/// <param name="ManifestDigest">The manifest's digest, where the archive says it.</param>
/// <param name="IndexFile">The index it was chosen from (an OCI layout's of several platforms), or null.</param>
/// <param name="IndexDigest">That index's digest.</param>
/// <param name="Tags">The references the archive tags it with, as written (<c>alpine:3.21</c>).</param>
internal sealed record ArchiveImage(string Name, string ConfigFile, string? ConfigDigest, IReadOnlyList<ArchiveLayer> Layers,
    string? ManifestFile, string? ManifestDigest, string? IndexFile, string? IndexDigest, IReadOnlyList<string> Tags);

/// <summary>A layer's file in an archive, and what the archive says of it (an OCI layout's descriptor), if anything.</summary>
internal sealed record ArchiveLayer(string File, string? Digest, string? MediaType);

/// <summary>
/// An archive of images, as <c>docker save</c> writes one (<c>manifest.json</c>: each image's config and layers by
/// their files, its tags) or as an OCI image layout in a tar (<c>index.json</c> and <c>blobs/sha256/</c>: what
/// <c>docker save</c> of Docker 25 and later writes as well, <c>podman save --format oci-archive</c>, skopeo's
/// <c>oci-archive:</c>), plain or compressed with gzip or zstd.
/// </summary>
internal static class ImageArchive
{
    private const string ContainerdName = "io.containerd.image.name", RefName = "org.opencontainers.image.ref.name";

    /// <summary>
    /// Extracts an archive into <paramref name="directory"/>: its files, and its links (a later image's layer that is an
    /// earlier one's) followed to their files. An entry outside the archive (<c>..</c>, an absolute path) is refused.
    /// </summary>
    /// <returns>The file of a name in the archive, or null.</returns>
    public static async Task<Func<string, string?>> ExtractAsync(Stream archive, string directory, CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            await ExtractEntriesAsync(archive, directory, files, links, cancellationToken);
        }
        catch (Exception e) when (e is EndOfStreamException or FormatException || e is InvalidDataException && !e.Data.Contains(Refused))
        {
            throw new InvalidDataException($"this is not a tar archive, or it is cut short ({e.Message})", e);
        }
        return name =>
        {
            string? at = Normalize(name);
            for (int hops = 0; at is not null && !files.Contains(at) && hops < 16; hops++) at = links.GetValueOrDefault(at);
            return at is not null && files.Contains(at) ? PathOf(directory, at) : null;
        };
    }

    private static async Task ExtractEntriesAsync(Stream archive, string directory, HashSet<string> files, Dictionary<string, string> links, CancellationToken cancellationToken)
    {
        await using (var tar = LayerCompression.OpenTarStream(archive))
        await using (var reader = new TarReader(tar))
        {
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                string name = Normalize(entry.Name) ?? throw RefusedEntry($"the archive has an entry outside of it: {entry.Name}");
                if (name.Length == 0) continue;
                switch (entry.EntryType)
                {
                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                        string path = PathOf(directory, name);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                            if (entry.DataStream is { } data) await data.CopyToAsync(file, cancellationToken);
                        files.Add(name);
                        links.Remove(name);
                        break;
                    case TarEntryType.SymbolicLink:
                        // (relative to the link's directory; one that leads outside the archive is not followed)
                        int slash = name.LastIndexOf('/');
                        if (Normalize((slash < 0 ? "" : name[..slash] + "/") + entry.LinkName) is { Length: > 0 } target) links[name] = target;
                        break;
                    case TarEntryType.HardLink:
                        if (Normalize(entry.LinkName) is { Length: > 0 } linked) links[name] = linked;
                        break;
                }
            }
        }
    }

    // An entry the archive is refused for, as opposed to a tar that cannot be read (InvalidDataException is sealed: marked in its data)
    private const string Refused = "Rulidot.RefusedEntry";

    private static InvalidDataException RefusedEntry(string message)
    {
        var refused = new InvalidDataException(message);
        refused.Data[Refused] = true;
        return refused;
    }

    // A name in the archive without ./, a leading /, empty or . parts; null when .. would leave it
    internal static string? Normalize(string name)
    {
        var parts = new List<string>();
        foreach (string part in name.Replace('\\', '/').Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return string.Join('/', parts);
    }

    private static string PathOf(string directory, string name) => Path.Combine(directory, name.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The images of an extracted archive.</summary>
    /// <exception cref="InvalidDataException">It is no image archive, or names a file it does not have.</exception>
    public static IReadOnlyList<ArchiveImage> Read(Func<string, string?> file)
    {
        if (file("manifest.json") is { } manifest) return ReadDockerManifest(manifest, file);
        if (file("index.json") is { } index) return ReadLayout(index, file);
        throw new InvalidDataException("this is not an image archive (as docker save writes one, or an OCI image layout): it has neither manifest.json nor index.json");
    }

    // docker save's manifest.json: [{"Config": "....json", "RepoTags": ["alpine:3.21"], "Layers": [".../layer.tar", ...]}, ...]
    private static List<ArchiveImage> ReadDockerManifest(string path, Func<string, string?> file)
    {
        var images = new List<ArchiveImage>();
        foreach (var (config, tags, layers) in Parse(path, ReadDockerEntries))
        {
            string name = tags.FirstOrDefault() ?? config;
            images.Add(new ArchiveImage(name, Need(file, config, name), DigestOfBlobName(config),
                [.. layers.Select(l => new ArchiveLayer(Need(file, l, name), DigestOfBlobName(l), null))],
                null, null, null, null, tags));
        }
        return images;
    }

    private static List<(string Config, List<string> Tags, List<string> Layers)> ReadDockerEntries(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw reader.NotA("an array");
        var entries = new List<(string, List<string>, List<string>)>();
        while (reader.NextElement())
        {
            reader.ExpectObject();
            string? config = null;
            List<string>? tags = null, layers = null;
            while (reader.NextProperty())
            {
                if (reader.ValueTextEquals("Config"u8)) config = reader.ReadString();
                else if (reader.ValueTextEquals("RepoTags"u8)) tags = reader.ReadStrings();
                else if (reader.ValueTextEquals("Layers"u8)) layers = reader.ReadStrings();
                else reader.SkipValue();
            }
            entries.Add((config ?? throw new JsonException("an image of manifest.json has no Config"), tags ?? [], layers ?? []));
        }
        return entries;
    }

    // An OCI image layout's index.json: its manifests (or an index of a manifest per platform) by their digests, in blobs/
    private static List<ArchiveImage> ReadLayout(string path, Func<string, string?> file)
    {
        var images = new List<ArchiveImage>();
        foreach (var descriptor in Parse(path, OciJson.ReadImageIndex).Manifests)
        {
            string? tag = TagOf(descriptor);
            string name = tag ?? Digests.Short(descriptor.Digest);
            string? indexFile = null, indexDigest = null;
            var chosen = descriptor;
            if (MediaTypes.IsIndex(descriptor.MediaType))
            {
                indexFile = Blob(file, descriptor.Digest, name);
                indexDigest = descriptor.Digest;
                var index = Parse(indexFile, OciJson.ReadImageIndex);
                chosen = ImagePlatform.Select(index) ?? throw new ImagePlatformException(name, ImagePlatform.Available(index));
            }
            else if (!MediaTypes.IsManifest(descriptor.MediaType))
            {
                continue;   // (an artifact, not an image)
            }
            string manifestFile = Blob(file, chosen.Digest, name);
            var manifest = Parse(manifestFile, OciJson.ReadImageManifest);
            if (manifest.Config is not { Digest.Length: > 0 } config) throw new InvalidDataException($"{name}: the manifest names no config");
            images.Add(new ArchiveImage(name, Blob(file, config.Digest, name), config.Digest,
                [.. manifest.Layers.Select(l => new ArchiveLayer(Blob(file, l.Digest, name), l.Digest, l.MediaType))],
                manifestFile, chosen.Digest, indexFile, indexDigest, tag is null ? [] : [tag]));
        }
        return images;
    }

    // The reference an index's entry is tagged with: containerd's annotation (the whole reference), or the OCI one
    // where it is a whole reference (it may be only a tag, which names no repository)
    private static string? TagOf(Descriptor descriptor)
    {
        if (descriptor.Annotations is not { } annotations) return null;
        if (annotations.TryGetValue(ContainerdName, out string? full) && full.Length > 0) return full;
        return annotations.TryGetValue(RefName, out string? reference) && (reference.Contains('/') || reference.Contains(':')) ? reference : null;
    }

    private static string Blob(Func<string, string?> file, string digest, string image)
    {
        string hex = Digests.Hex(digest);
        return file($"blobs/sha256/{hex}") ?? throw new InvalidDataException($"{image}: the archive does not have the blob {digest}");
    }

    private static string Need(Func<string, string?> file, string name, string image)
        => file(name) ?? throw new InvalidDataException($"{image}: the archive does not have {name}");

    // docker save of Docker 25 and later names blobs by their digests (blobs/sha256/HEX): the digest to check them by
    private static string? DigestOfBlobName(string name)
        => Normalize(name) is { } n && n.StartsWith("blobs/sha256/", StringComparison.Ordinal) && n.Length == 13 + 64 ? "sha256:" + n[13..] : null;

    private static T Parse<T>(string path, JsonValueReader<T> read) where T : class
    {
        try
        {
            return Utf8Json.Parse(File.ReadAllBytes(path), read, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} of the archive is not valid: {e.Message}", e);
        }
    }
}
