using System.Text;
using Rulidot.Containers.Internal;
using Rulidot.Containers.Registry;
using Rulidot.Containers.Store;

namespace Rulidot.Containers.Images;

/// <summary>The images of an engine: pulling, finding, tagging and removing them (<see cref="ContainerEngine.Images"/>).</summary>
public sealed class ImageService
{
    private const int ParallelDownloads = 3;
    private readonly RegistryClient _registry;
    private readonly BlobStore _blobs;
    private readonly StoreFile<ImageIndexFile> _index;
    private readonly string _pullsDirectory;
    private readonly string _loadsDirectory;
    private readonly string _layersDirectory;
    private readonly bool _shareLayers;

    internal ImageService(string storeDirectory, RegistryClient registry, bool shareLayers = true)
    {
        _registry = registry;
        _blobs = new BlobStore(Path.Combine(storeDirectory, "blobs"));
        _index = new StoreFile<ImageIndexFile>(Path.Combine(storeDirectory, "images.json"));
        _pullsDirectory = Path.Combine(storeDirectory, "pulls");
        _loadsDirectory = Path.Combine(storeDirectory, "loads");
        _layersDirectory = Path.Combine(storeDirectory, "layers");
        _shareLayers = shareLayers;
    }

    /// <summary>Says which container uses an image (by ID), if one does; set by the engine once it has containers.</summary>
    internal Func<string, string?>? UsedBy { get; set; }

    /// <summary>Pulls an image (its linux/arm64 variant) and tags it.</summary>
    /// <exception cref="FormatException">The reference is not valid.</exception>
    /// <exception cref="ImagePlatformException">The image has no linux/arm64 variant.</exception>
    /// <exception cref="RegistryException">The registry refused or failed.</exception>
    public Task<PullResult> PullAsync(string reference, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
        => PullAsync(ImageReference.Parse(reference), progress, cancellationToken);

    /// <summary>Pulls an image with the given credentials instead of the engine's (null: the engine's).</summary>
    /// <inheritdoc cref="PullAsync(string, IProgress{PullProgress}?, CancellationToken)"/>
    public async Task<PullResult> PullAsync(ImageReference reference, RegistryCredential? credential, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        // Set in this async method's own flow: it reaches the pull's requests (and its parallel downloads), and the
        // caller's context is restored when it returns
        RegistryClient.UseCredential(credential);
        return await PullAsync(reference, progress, cancellationToken);
    }

    /// <inheritdoc cref="PullAsync(string, IProgress{PullProgress}?, CancellationToken)"/>
    public async Task<PullResult> PullAsync(ImageReference reference, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string requested = reference.Digest ?? reference.Tag ?? ImageReference.DefaultTag;
        var top = await _registry.GetManifestAsync(reference, requested, cancellationToken);
        if (reference.Digest is { } wanted && top.Digest != wanted)
            throw new DigestMismatchException($"{reference.FamiliarString}: the registry served a manifest with the digest {top.Digest}");

        var manifestResponse = top;
        string? indexDigest = null;
        if (MediaTypes.IsIndex(top.MediaType))
        {
            var index = OciJson.Parse(top.Content, OciJson.ReadImageIndex, "image index");
            var chosen = ImagePlatform.Select(index) ?? throw new ImagePlatformException(reference.FamiliarString, ImagePlatform.Available(index));
            manifestResponse = await _registry.GetManifestAsync(reference, chosen.Digest, cancellationToken);
            if (manifestResponse.Digest != chosen.Digest)
                throw new DigestMismatchException($"{reference.FamiliarName}: the registry served a manifest with the digest {manifestResponse.Digest} for {chosen.Digest}");
            indexDigest = top.Digest;
        }
        if (MediaTypes.IsSchema1(manifestResponse.MediaType))
            throw new NotSupportedException($"{reference.FamiliarString} has a schema 1 manifest, which is no longer pulled: push it again with a current client");
        if (!MediaTypes.IsManifest(manifestResponse.MediaType))
            throw new NotSupportedException($"{reference.FamiliarString} is not an image (its manifest is {manifestResponse.MediaType ?? "of no known type"})");

        var manifest = OciJson.Parse(manifestResponse.Content, OciJson.ReadImageManifest, "image manifest");
        if (manifest.Config is not { Digest.Length: > 0 } configDescriptor)
            throw new InvalidDataException($"{reference.FamiliarString}: the manifest names no config");
        foreach (var layer in manifest.Layers)
        {
            if (MediaTypes.IsForeignLayer(layer.MediaType))
                throw new NotSupportedException($"{reference.FamiliarString} has a non-distributable layer ({layer.MediaType}), which is not pulled");
            if (!MediaTypes.IsSupportedLayer(layer.MediaType))
                throw new NotSupportedException($"{reference.FamiliarString} has a layer of the unsupported type {layer.MediaType}");
            _ = Digests.Hex(layer.Digest);
        }

        progress?.Report(new PullProgress(PullProgressKind.Status, Message: $"{requested}: Pulling from {RepositoryForDisplay(reference)}"));

        // The blobs this pull writes, which garbage collection (in this process or another) keeps until it ends
        Directory.CreateDirectory(_pullsDirectory);
        string pullFile = Path.Combine(_pullsDirectory, $"{Guid.NewGuid():N}.txt");
        await File.WriteAllLinesAsync(pullFile,
            [manifestResponse.Digest, top.Digest, configDescriptor.Digest, .. manifest.Layers.Select(l => l.Digest)], cancellationToken);
        try
        {
            return await PullContentAsync(reference, top, indexDigest, manifestResponse, manifest, configDescriptor, progress, cancellationToken);
        }
        finally
        {
            File.Delete(pullFile);
        }
    }

    private async Task<PullResult> PullContentAsync(ImageReference reference, RegistryManifest top, string? indexDigest,
        RegistryManifest manifestResponse, ImageManifest manifest, Descriptor configDescriptor, IProgress<PullProgress>? progress, CancellationToken cancellationToken)
    {

        // The config: the image's ID, its platform and its layers' diff IDs
        if (!_blobs.Exists(configDescriptor.Digest))
        {
            using var response = await _registry.GetBlobAsync(reference, configDescriptor.Digest, cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await _blobs.WriteAsync(configDescriptor.Digest, configDescriptor.Size, stream, null, cancellationToken);
        }
        var config = OciJson.Parse(_blobs.ReadAllBytes(configDescriptor.Digest), OciJson.ReadImageConfig, "image config");
        if (!ImagePlatform.Matches(config.Os, config.Architecture, config.Variant))
            throw new ImagePlatformException(reference.FamiliarString, [new Platform { Os = config.Os, Architecture = config.Architecture, Variant = config.Variant }.ToString()]);
        var diffIds = config.RootFs?.DiffIds ?? [];
        if (diffIds.Count != manifest.Layers.Count)
            throw new InvalidDataException($"{reference.FamiliarString}: the manifest has {manifest.Layers.Count} layers and the config {diffIds.Count} diff IDs");

        // The layers, a few at a time, each checked against its digest and its diff ID
        var known = _index.Read().Layers;
        var layers = new LayerRecord[manifest.Layers.Count];
        bool[] pulled = new bool[layers.Length];
        for (int i = 0; i < layers.Length; i++)
            progress?.Report(new PullProgress(PullProgressKind.Waiting, Digests.Short(manifest.Layers[i].Digest)));
        await Parallel.ForEachAsync(Enumerable.Range(0, layers.Length),
            new ParallelOptions { MaxDegreeOfParallelism = ParallelDownloads, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var descriptor = manifest.Layers[i];
                string id = Digests.Short(descriptor.Digest);
                if (_blobs.Exists(descriptor.Digest) && known.TryGetValue(descriptor.Digest, out var existing) && existing.DiffId == diffIds[i])
                {
                    layers[i] = existing;
                    progress?.Report(new PullProgress(PullProgressKind.AlreadyExists, id));
                    return;
                }
                if (!_blobs.Exists(descriptor.Digest))
                {
                    using var response = await _registry.GetBlobAsync(reference, descriptor.Digest, token);
                    await using var stream = await response.Content.ReadAsStreamAsync(token);
                    await _blobs.WriteAsync(descriptor.Digest, descriptor.Size, stream,
                        progress is null ? null : written => progress.Report(new PullProgress(PullProgressKind.Downloading, id, written, descriptor.Size)), token);
                }
                progress?.Report(new PullProgress(PullProgressKind.Verifying, id));
                var (diffId, unpacked) = await LayerCompression.ComputeDiffIdAsync(_blobs.GetPath(descriptor.Digest), token);
                if (diffId != diffIds[i])
                {
                    _blobs.Delete(descriptor.Digest);
                    throw new DigestMismatchException($"{reference.FamiliarString}: layer {id} unpacks to {diffId}, not the {diffIds[i]} its config says");
                }
                layers[i] = new LayerRecord(descriptor.MediaType ?? MediaTypes.OciLayerGzip, descriptor.Size, diffId, unpacked);
                pulled[i] = true;
                // With shared layers, complete once its erofs image is made (in order, below)
                if (!_shareLayers) progress?.Report(new PullProgress(PullProgressKind.Complete, id));
            });

        _blobs.Write(manifestResponse.Digest, manifestResponse.Content);
        if (indexDigest is not null) _blobs.Write(indexDigest, top.Content);

        string? tagReference = reference.Tag is { } tag && reference.Digest is null ? $"{reference.Name}:{tag}" : null;
        var (image, updated) = await RecordAsync(configDescriptor.Digest, manifestResponse.Digest, [.. manifest.Layers.Select(l => l.Digest)], layers,
            config, indexDigest, $"{reference.Name}@{top.Digest}", tagReference is null ? [] : [tagReference], cancellationToken);
        // The layers as the erofs images containers' roots are made of (as Docker extracts them), lowest first
        if (_shareLayers)
        {
            var layerProgress = progress is null ? null : new LayerProgress(progress, image, pulled);
            await GetLayerImagesAsync(image, layerProgress, cancellationToken);
            layerProgress?.CompleteAll();
        }
        progress?.Report(new PullProgress(PullProgressKind.Status, Message: $"Digest: {top.Digest}"));
        return new PullResult(image, top.Digest, updated);
    }

    /// <summary>
    /// Records an image whose blobs are in the store: its layers', its own (made or updated), and its tags, each taken
    /// from any other image that had it. Whether the image is new or was given a tag it did not have.
    /// </summary>
    private async Task<(ContainerImage Image, bool Updated)> RecordAsync(string imageId, string manifestDigest, IReadOnlyList<string> layerDigests,
        LayerRecord[] layers, ImageConfigFile config, string? indexDigest, string? digestReference, IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        bool updated = await _index.UpdateAsync(file =>
        {
            for (int i = 0; i < layers.Length; i++) file.Layers[layerDigests[i]] = layers[i];
            var record = file.Images.Find(r => r.Id == imageId);
            bool isNew = record is null;
            if (record is null)
            {
                record = new ImageRecord { Id = imageId, Pulled = now };
                file.Images.Add(record);
            }
            record.Manifest = manifestDigest;
            record.Layers = [.. layerDigests];
            record.Created = config.Created;
            record.Architecture = config.Architecture;
            record.Os = config.Os;
            record.Variant = config.Variant;
            if (indexDigest is not null && !record.Indexes.Contains(indexDigest)) record.Indexes.Add(indexDigest);
            if (digestReference is not null && !record.RepoDigests.Contains(digestReference)) record.RepoDigests.Add(digestReference);
            bool tagged = false;
            foreach (string tagReference in tags)
            {
                if (record.RepoTags.Contains(tagReference)) continue;
                foreach (var other in file.Images) other.RepoTags.Remove(tagReference);
                record.RepoTags.Add(tagReference);
                record.LastTagTime = now;
                tagged = true;
            }
            return isNew || tagged;
        }, cancellationToken);
        return (Find(imageId) ?? throw new InvalidOperationException("the image just recorded is not in the store"), updated);
    }

    /// <summary>
    /// Loads the images of an archive (<c>docker load</c>): as <c>docker save</c> writes one, or an OCI image layout in a
    /// tar, plain or compressed with gzip or zstd. Each image's linux/arm64 variant is taken (an image without one is
    /// refused, and with it the archive, before anything is taken), its blobs checked against their digests and its
    /// layers against the config's diff IDs, and it is tagged as the archive tags it; its layers are made the erofs
    /// images containers' roots are made of, as a pull makes them.
    /// </summary>
    /// <param name="archive">The archive, read once from its start (it need not seek).</param>
    /// <param name="progress">What is done, a line at a time (<c>Loading layer 1a2b3c4d5e6f</c>).</param>
    /// <exception cref="InvalidDataException">It is no image archive, or a blob is not what the archive says.</exception>
    /// <exception cref="ImagePlatformException">An image has no linux/arm64 variant.</exception>
    public async Task<IReadOnlyList<LoadedImage>> LoadAsync(Stream archive, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_loadsDirectory);
        RemoveStaleLoads();
        // Extracted where the store is (the files are moved into it, not copied), and the blobs it takes kept by garbage
        // collection while it lasts, as a pull's are
        string work = Path.Combine(_loadsDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(_pullsDirectory);
        string protect = Path.Combine(_pullsDirectory, $"{Guid.NewGuid():N}.txt");
        try
        {
            var file = await ImageArchive.ExtractAsync(archive, work, cancellationToken);
            var images = ImageArchive.Read(file);
            if (images.Count == 0) throw new InvalidDataException("the archive has no images");

            // Every image checked before any is taken
            var planned = new List<(ArchiveImage Image, byte[] Config, ImageConfigFile Parsed)>();
            foreach (var image in images)
            {
                byte[] bytes = await File.ReadAllBytesAsync(image.ConfigFile, cancellationToken);
                if (image.ConfigDigest is { } expected && Digests.Sha256(bytes) != expected)
                    throw new DigestMismatchException($"{image.Name}: the config is not the {expected} the archive says");
                var config = OciJson.Parse(bytes, OciJson.ReadImageConfig, "image config");
                if (!ImagePlatform.Matches(config.Os, config.Architecture, config.Variant))
                    throw new ImagePlatformException(image.Name, [new Platform { Os = config.Os, Architecture = config.Architecture, Variant = config.Variant }.ToString()]);
                int diffIds = config.RootFs?.DiffIds.Count ?? 0;
                if (diffIds != image.Layers.Count)
                    throw new InvalidDataException($"{image.Name}: the archive has {image.Layers.Count} layers and the config {diffIds} diff IDs");
                foreach (var layer in image.Layers)
                {
                    if (MediaTypes.IsForeignLayer(layer.MediaType))
                        throw new NotSupportedException($"{image.Name} has a non-distributable layer ({layer.MediaType}), which is not loaded");
                    if (layer.MediaType is { } type && !MediaTypes.IsSupportedLayer(type))
                        throw new NotSupportedException($"{image.Name} has a layer of the unsupported type {type}");
                }
                planned.Add((image, bytes, config));
            }

            var loaded = new List<LoadedImage>();
            var digestOf = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (image, bytes, config) in planned)
                loaded.Add(await TakeAsync(image, bytes, config, digestOf, protect, progress, cancellationToken));
            return loaded;
        }
        finally
        {
            try { File.Delete(protect); } catch (IOException) { }
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // One image of an archive into the store: its blobs (files moved into place), its record, its layers' erofs images
    private async Task<LoadedImage> TakeAsync(ArchiveImage image, byte[] configBytes, ImageConfigFile config, Dictionary<string, string> digestOf,
        string protect, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        string configDigest = Digests.Sha256(configBytes);
        await File.AppendAllLinesAsync(protect, [configDigest], cancellationToken);
        _blobs.Write(configDigest, configBytes);

        var diffIds = config.RootFs!.DiffIds;
        var known = _index.Read().Layers;
        string[] digests = new string[image.Layers.Count];
        var layers = new LayerRecord[image.Layers.Count];
        for (int i = 0; i < layers.Length; i++)
        {
            var layer = image.Layers[i];
            if (!digestOf.TryGetValue(layer.File, out string? digest))
            {
                digest = await BlobStore.DigestOfFileAsync(layer.File, cancellationToken);
                if (layer.Digest is { } expected && digest != expected)
                    throw new DigestMismatchException($"{image.Name}: layer {Digests.Short(expected)} has the digest {digest}");
                digestOf[layer.File] = digest;
            }
            digests[i] = digest;
            progress?.Report($"Loading layer {Digests.Short(digest)}");
            await File.AppendAllLinesAsync(protect, [digest], cancellationToken);
            string mediaType = layer.MediaType ?? (File.Exists(layer.File) ? LayerCompression.MediaTypeOf(layer.File) : known.GetValueOrDefault(digest)?.MediaType ?? MediaTypes.DockerLayer);
            bool plain = File.Exists(layer.File) ? LayerCompression.IsPlain(layer.File) : mediaType is MediaTypes.DockerLayer or MediaTypes.OciLayer;
            if (File.Exists(layer.File)) _blobs.Adopt(layer.File, digest);
            if (known.TryGetValue(digest, out var existing) && existing.DiffId == diffIds[i])
            {
                layers[i] = existing;
                continue;
            }
            long size = _blobs.GetSize(digest);
            var (diffId, unpacked) = plain ? (digest, size) : await LayerCompression.ComputeDiffIdAsync(_blobs.GetPath(digest), cancellationToken);
            if (diffId != diffIds[i])
                throw new DigestMismatchException($"{image.Name}: layer {Digests.Short(digest)} unpacks to {diffId}, not the {diffIds[i]} its config says");
            layers[i] = new LayerRecord(mediaType, size, diffId, unpacked);
        }

        // The manifest: the archive's (an OCI layout), or one made for it (docker save writes none per image)
        byte[] manifest = image.ManifestFile is { } manifestFile ? await File.ReadAllBytesAsync(manifestFile, cancellationToken) : MakeManifest(configDigest, configBytes.Length, layers, digests);
        string manifestDigest = Digests.Sha256(manifest);
        if (image.ManifestDigest is { } expectedManifest && manifestDigest != expectedManifest)
            throw new DigestMismatchException($"{image.Name}: the manifest is not the {expectedManifest} the archive says");
        await File.AppendAllLinesAsync(protect, [manifestDigest], cancellationToken);
        _blobs.Write(manifestDigest, manifest);
        if (image.IndexFile is { } indexFile && image.IndexDigest is { } indexDigest)
        {
            byte[] index = await File.ReadAllBytesAsync(indexFile, cancellationToken);
            if (Digests.Sha256(index) != indexDigest) throw new DigestMismatchException($"{image.Name}: the index is not the {indexDigest} the archive says");
            await File.AppendAllLinesAsync(protect, [indexDigest], cancellationToken);
            _blobs.Write(indexDigest, index);
        }

        var tags = new List<string>();
        foreach (string tag in image.Tags)
        {
            try
            {
                var reference = ImageReference.Parse(tag);
                if (reference.Digest is null) tags.Add($"{reference.Name}:{reference.Tag ?? ImageReference.DefaultTag}");
            }
            catch (FormatException)
            {
                progress?.Report($"Not tagged {tag}: not a reference");
            }
        }
        var (stored, _) = await RecordAsync(configDigest, manifestDigest, digests, layers, config, image.IndexDigest, null, tags, cancellationToken);
        if (_shareLayers) await GetLayerImagesAsync(stored, null, cancellationToken);
        foreach (string tag in tags) progress?.Report($"Loaded image: {ImageReference.Parse(tag).FamiliarString}");
        if (tags.Count == 0) progress?.Report($"Loaded image ID: {stored.Id}");
        return new LoadedImage(stored, tags);
    }

    // A Docker image manifest of the image's config and layers, for an image that an archive gives without one
    private static byte[] MakeManifest(string configDigest, long configSize, LayerRecord[] layers, string[] digests)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(1024);
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion"u8, 2);
            writer.WriteString("mediaType"u8, MediaTypes.DockerManifest);
            writer.WriteStartObject("config"u8);
            writer.WriteString("mediaType"u8, MediaTypes.DockerConfig);
            writer.WriteNumber("size"u8, configSize);
            writer.WriteString("digest"u8, configDigest);
            writer.WriteEndObject();
            writer.WriteStartArray("layers"u8);
            for (int i = 0; i < layers.Length; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("mediaType"u8, layers[i].MediaType);
                writer.WriteNumber("size"u8, layers[i].Size);
                writer.WriteString("digest"u8, digests[i]);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    // What loads that were killed left (a day old: a load of this process or another may be going on)
    private void RemoveStaleLoads()
    {
        foreach (string directory in Directory.EnumerateDirectories(_loadsDirectory))
        {
            try
            {
                if (DateTime.UtcNow - Directory.GetCreationTimeUtc(directory) > TimeSpan.FromDays(1)) Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string RepositoryForDisplay(ImageReference reference)
        => reference.Registry == ImageReference.DockerHub ? reference.Repository : reference.Name;

    /// <summary>The images, most recently pulled first.</summary>
    public IReadOnlyList<ContainerImage> List()
    {
        var file = _index.Read();
        return [.. file.Images.OrderByDescending(r => r.Pulled).Select(r => new ContainerImage(r, file.Layers))];
    }

    /// <summary>
    /// Finds an image as Docker does: by ID (<c>sha256:HEX</c> or a unique prefix of the hexadecimal digits), by tag
    /// (<c>redis:7</c>, normalized) or by digest (<c>redis@sha256:...</c>, as pulled or the manifest's).
    /// </summary>
    /// <returns>The image, or null.</returns>
    public ContainerImage? Find(string nameOrId)
    {
        var file = _index.Read();
        var record = FindRecord(file, nameOrId, out _);
        return record is null ? null : new ContainerImage(record, file.Layers);
    }

    /// <inheritdoc cref="Find"/>
    /// <exception cref="ImageNotFoundException">No image has that name or ID.</exception>
    public ContainerImage Get(string nameOrId) => Find(nameOrId) ?? throw new ImageNotFoundException(nameOrId);

    /// <summary>Reads an image's config (environment, entrypoint, command, ports, ...).</summary>
    public ImageConfigFile GetConfig(ContainerImage image)
        => OciJson.Parse(_blobs.ReadAllBytes(image.Id), OciJson.ReadImageConfig, "image config");

    /// <summary>The bytes of an image's config as pulled.</summary>
    public byte[] GetConfigBytes(ContainerImage image) => _blobs.ReadAllBytes(image.Id);

    /// <summary>The file of a layer's blob (compressed as pulled).</summary>
    public string GetLayerPath(ImageLayer layer) => _blobs.GetPath(layer.Digest);

    /// <summary>Opens a layer's tar stream (decompressed).</summary>
    public Stream OpenLayerTar(ImageLayer layer) => LayerCompression.OpenTar(_blobs.OpenRead(layer.Digest));

    // ---- Layers as erofs images, shared by the containers' roots ----

    /// <summary>
    /// The chain IDs of an image's layers (Docker's and containerd's layer IDs): the first layer's diff ID, then for
    /// each next one the digest of the chain ID below it, a space and its diff ID. A layer's erofs image depends on
    /// the layers below it (the directories it does not list take their attributes from them).
    /// </summary>
    internal static IReadOnlyList<string> ChainIds(IEnumerable<string> diffIds)
    {
        var ids = new List<string>();
        string? chain = null;
        foreach (string diffId in diffIds)
        {
            chain = chain is null ? diffId : Digests.Sha256(Encoding.ASCII.GetBytes($"{chain} {diffId}"));
            ids.Add(chain);
        }
        return ids;
    }

    private string LayerImagePath(string chainId) => Path.Combine(_layersDirectory, Digests.Hex(chainId) + ".erofs");

    // Says that the layer cannot be an erofs image (and why), so that it is not tried again
    private string UnsupportedPath(string chainId) => Path.Combine(_layersDirectory, Digests.Hex(chainId) + ".unsupported");

    /// <summary>
    /// The erofs images of an image's layers, lowest first, made where missing (pulling makes them); null when a
    /// layer cannot be one (a hard link to a file of a layer below), and its containers' roots are unpacked instead.
    /// </summary>
    internal async Task<IReadOnlyList<string>?> GetLayerImagesAsync(ContainerImage image, IProgress<(int Layer, long Current, long Total)>? progress, CancellationToken cancellationToken)
    {
        var chains = ChainIds(image.Layers.Select(l => l.DiffId));
        var paths = new List<string>();
        for (int i = 0; i < chains.Count; i++)
        {
            string path = LayerImagePath(chains[i]);
            if (!File.Exists(path))
            {
                if (File.Exists(UnsupportedPath(chains[i]))) return null;
                int layer = i;
                if (!await Task.Run(() => MakeLayerImage(image.Layers[layer], chains[layer], paths, progress is null ? null : p => progress.Report((layer, p, image.Layers[layer].UnpackedSize)), cancellationToken), cancellationToken))
                    return null;
            }
            paths.Add(path);
        }
        return paths;
    }

    // Writes a layer's erofs image (to a temporary file, then moved into place: another process may be making it too)
    private bool MakeLayerImage(ImageLayer layer, string chainId, IReadOnlyList<string> lower, Action<long>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_layersDirectory);
        string path = LayerImagePath(chainId);
        string temporary = Path.Combine(_layersDirectory, $"{Digests.Hex(chainId)}.{Guid.NewGuid():N}.tmp");
        var readers = new List<ErofsReader>();
        try
        {
            for (int i = lower.Count - 1; i >= 0; i--) readers.Add(new ErofsReader(lower[i]));
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16))
            // The tar read to its end is not the image made: the whole of it is reported once it is in place
            using (var tar = new ReadProgressStream(OpenLayerTar(layer), progress is null ? null : read => progress(Math.Min(read, layer.UnpackedSize - 1)), cancellationToken))
            {
                byte[] uuid = Convert.FromHexString(Digests.Hex(chainId))[..16];
                ErofsLayerWriter.Write(tar, output, uuid, directory => LowerDirectory(readers, directory));
            }
            try
            {
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Made by another process meanwhile (the same image)
            }
            progress?.Invoke(layer.UnpackedSize);
            return true;
        }
        catch (InvalidDataException e)
        {
            File.WriteAllText(UnsupportedPath(chainId), e.Message + "\n");
            return false;
        }
        finally
        {
            foreach (var reader in readers) reader.Dispose();
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // A directory's attributes in the layers below (the top one first), as overlayfs shows them
    private static ErofsDirectoryAttributes? LowerDirectory(IReadOnlyList<ErofsReader> layers, string path)
    {
        foreach (var layer in layers)
        {
            var inode = layer.Lookup(path, out bool hidesBelow);
            if (inode is not null)
                return inode.IsDirectory ? new ErofsDirectoryAttributes(inode.Mode, inode.Uid, inode.Gid, inode.MTime, inode.MTimeNanoseconds) : null;
            if (hidesBelow) return null;
        }
        return null;
    }

    // Pull progress for the layers' erofs images, for the layers this pull downloaded: Docker's "Extracting", then
    // "Pull complete" once a layer's image is made (or, for one made before or that cannot be made, at the end)
    private sealed class LayerProgress(IProgress<PullProgress> progress, ContainerImage image, bool[] pulled) : IProgress<(int Layer, long Current, long Total)>
    {
        private readonly bool[] _completed = new bool[pulled.Length];
        private long _last;

        public void Report((int Layer, long Current, long Total) value)
        {
            if (!pulled[value.Layer] || _completed[value.Layer]) return;
            long now = Environment.TickCount64;
            bool done = value.Current >= value.Total;
            if (value.Current > 0 && !done && now - _last < 100) return;
            _last = now;
            string id = Digests.Short(image.Layers[value.Layer].Digest);
            progress.Report(new PullProgress(PullProgressKind.Extracting, id, Math.Min(value.Current, value.Total), value.Total));
            if (!done) return;
            _completed[value.Layer] = true;
            progress.Report(new PullProgress(PullProgressKind.Complete, id));
        }

        public void CompleteAll()
        {
            for (int i = 0; i < pulled.Length; i++)
            {
                if (!pulled[i] || _completed[i]) continue;
                _completed[i] = true;
                progress.Report(new PullProgress(PullProgressKind.Complete, Digests.Short(image.Layers[i].Digest)));
            }
        }
    }

    // A stream's reader's progress (bytes read), at most every 4 MiB; stops when canceled
    private sealed class ReadProgressStream(Stream inner, Action<long>? progress, CancellationToken cancellationToken) : Stream
    {
        private long _read, _reported;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = inner.Read(buffer);
            _read += n;
            if (progress is not null && (_read - _reported >= 4 << 20 || _reported == 0))
            {
                _reported = _read;
                progress(_read);
            }
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Tags an image (<c>docker tag SOURCE TARGET</c>).</summary>
    public async Task TagAsync(string source, string target, CancellationToken cancellationToken = default)
    {
        var reference = ImageReference.Parse(target);
        if (reference.Digest is not null) throw new FormatException($"a tag cannot have a digest: {target}");
        string tagReference = $"{reference.Name}:{reference.Tag}";
        await _index.UpdateAsync(file =>
        {
            var record = FindRecord(file, source, out _) ?? throw new ImageNotFoundException(source);
            if (record.RepoTags.Contains(tagReference)) return 0;
            foreach (var other in file.Images) other.RepoTags.Remove(tagReference);
            record.RepoTags.Add(tagReference);
            record.LastTagTime = DateTimeOffset.UtcNow;
            return 0;
        }, cancellationToken);
    }

    /// <summary>
    /// Removes an image as <c>docker rmi</c> does: a tag of an image with others is untagged; the last tag, or the
    /// image's ID or digest, deletes the image (by ID, an image with several tags only with <paramref name="force"/>).
    /// Blobs no image uses any more are deleted.
    /// </summary>
    /// <exception cref="ImageNotFoundException">No image has that name or ID.</exception>
    /// <exception cref="ImageConflictException">The image has several tags (by ID, without force) or a container uses it.</exception>
    public async Task<IReadOnlyList<ImageDeleteResult>> RemoveAsync(string nameOrId, bool force = false, CancellationToken cancellationToken = default)
    {
        var results = await _index.UpdateAsync(file =>
        {
            var record = FindRecord(file, nameOrId, out var matched) ?? throw new ImageNotFoundException(nameOrId);
            var results = new List<ImageDeleteResult>();
            if (matched is { } tag && record.RepoTags.Count > 1)
            {
                record.RepoTags.Remove(tag);
                results.Add(new ImageDeleteResult(Familiar(tag), null));
                return results;
            }
            if (matched is null && record.RepoTags.Count > 1 && !force)
                throw new ImageConflictException($"unable to delete {Digests.Short(record.Id)} (must be forced): the image has several tags ({string.Join(", ", record.RepoTags.Select(Familiar))})");
            if (UsedBy?.Invoke(record.Id) is { } container && !force)
                throw new ImageConflictException($"unable to delete {Familiar(matched ?? record.Id)}: container {container} uses image {Digests.Short(record.Id)}");
            DeleteRecord(file, record, results);
            return results;
        }, cancellationToken);
        await CollectGarbageAsync(cancellationToken);
        return results;
    }

    /// <summary>Removes images with no tags (<paramref name="all"/>: every image no container uses), as <c>docker image prune</c>.</summary>
    public async Task<ImagePruneResult> PruneAsync(bool all = false, CancellationToken cancellationToken = default)
    {
        long before = BlobBytes();
        var results = await _index.UpdateAsync(file =>
        {
            var results = new List<ImageDeleteResult>();
            foreach (var record in file.Images.ToArray())
                if ((all || record.RepoTags.Count == 0) && UsedBy?.Invoke(record.Id) is null)
                    DeleteRecord(file, record, results);
            return results;
        }, cancellationToken);
        await CollectGarbageAsync(cancellationToken);
        _blobs.DeleteStalePartials();
        return new ImagePruneResult(results, Math.Max(0, before - BlobBytes()));
    }

    private static void DeleteRecord(ImageIndexFile file, ImageRecord record, List<ImageDeleteResult> results)
    {
        foreach (string tag in record.RepoTags) results.Add(new ImageDeleteResult(Familiar(tag), null));
        foreach (string digest in record.RepoDigests) results.Add(new ImageDeleteResult(Familiar(digest), null));
        results.Add(new ImageDeleteResult(null, record.Id));
        file.Images.Remove(record);
    }

    /// <summary>Deletes the blobs and layer records no image refers to.</summary>
    private Task CollectGarbageAsync(CancellationToken cancellationToken)
        => _index.UpdateAsync(file =>
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            if (Directory.Exists(_pullsDirectory))
            {
                foreach (string pull in Directory.EnumerateFiles(_pullsDirectory, "*.txt"))
                {
                    // A pull that is still going (one that died a day ago is not)
                    if (File.GetLastWriteTimeUtc(pull) < DateTime.UtcNow.AddDays(-1)) { File.Delete(pull); continue; }
                    try { used.UnionWith(File.ReadAllLines(pull)); }
                    catch (IOException) { }
                }
            }
            foreach (var record in file.Images)
            {
                used.Add(record.Id);
                used.Add(record.Manifest);
                used.UnionWith(record.Indexes);
                used.UnionWith(record.Layers);
            }
            foreach (string layer in file.Layers.Keys.Where(k => !used.Contains(k)).ToArray()) file.Layers.Remove(layer);
            // Under the lock, so that no pull records an image whose blobs this deletes
            foreach (string blob in _blobs.List().Where(b => !used.Contains(b)).ToArray()) _blobs.Delete(blob);
            CollectLayerImages(file);
            return 0;
        }, cancellationToken);

    // Deletes the erofs images of layer chains no image has (a container's machine that has one open goes on reading it)
    private void CollectLayerImages(ImageIndexFile file)
    {
        if (!Directory.Exists(_layersDirectory)) return;
        var chains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in file.Images)
            chains.UnionWith(ChainIds(record.Layers.Select(d => file.Layers.TryGetValue(d, out var l) ? l.DiffId : d)).Select(Digests.Hex));
        foreach (string path in Directory.EnumerateFiles(_layersDirectory))
        {
            string name = Path.GetFileName(path);
            bool remove = name.EndsWith(".tmp", StringComparison.Ordinal)
                ? File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1)    // left by a process that died
                : !chains.Contains(name.Split('.')[0]);
            if (!remove) continue;
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // The blobs' bytes and the layers' erofs images'
    private long BlobBytes()
    {
        long total = 0;
        foreach (string digest in _blobs.List())
        {
            try { total += _blobs.GetSize(digest); }
            catch (IOException) { }
        }
        if (Directory.Exists(_layersDirectory))
        {
            foreach (var file in new DirectoryInfo(_layersDirectory).EnumerateFiles("*.erofs"))
            {
                try { total += file.Length; }
                catch (IOException) { }
            }
        }
        return total;
    }

    private static string Familiar(string reference)
        => ImageReference.TryParse(reference, out var parsed) ? parsed.FamiliarString : reference;

    /// <summary>The image a name or ID refers to; <paramref name="matchedTag"/> is the tag when it was found by one.</summary>
    private static ImageRecord? FindRecord(ImageIndexFile file, string nameOrId, out string? matchedTag)
    {
        matchedTag = null;
        if (string.IsNullOrEmpty(nameOrId)) return null;

        // An ID: sha256:HEX, or hexadecimal digits that begin exactly one image's ID
        string? hex = nameOrId.StartsWith(Digests.Sha256Prefix, StringComparison.Ordinal) ? nameOrId[7..]
            : nameOrId.Length <= 64 && !nameOrId.AsSpan().ContainsAnyExcept("0123456789abcdef") ? nameOrId : null;
        if (hex is { Length: > 0 })
        {
            var byId = file.Images.Where(r => r.Id.AsSpan(7).StartsWith(hex, StringComparison.Ordinal)).Take(2).ToArray();
            if (byId.Length == 1) return byId[0];
            if (byId.Length > 1) throw new ImageConflictException($"{nameOrId} is the beginning of several images' IDs");
            if (nameOrId.StartsWith(Digests.Sha256Prefix, StringComparison.Ordinal)) return null;
        }

        if (!ImageReference.TryParse(nameOrId, out var reference)) return null;
        if (reference.Digest is { } digest)
        {
            string byDigest = $"{reference.Name}@{digest}";
            return file.Images.Find(r => r.RepoDigests.Contains(byDigest))
                ?? file.Images.Find(r => r.Manifest == digest && r.RepoDigests.Any(d => d.StartsWith(reference.Name + "@", StringComparison.Ordinal)));
        }
        string tag = $"{reference.Name}:{reference.Tag}";
        var tagged = file.Images.Find(r => r.RepoTags.Contains(tag));
        if (tagged is not null) matchedTag = tag;
        return tagged;
    }
}
