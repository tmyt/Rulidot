using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Rulidot.Containers.Images;
using Rulidot.Containers.Registry;
using Rulidot.Containers.Store;

namespace Rulidot.Containers.Test;

/// <summary>Image archives of the tests, as <c>docker save</c> and OCI tools write them.</summary>
internal static class ImageArchives
{
    /// <summary>A layer's tar of a fake image (its blobs are compressed).</summary>
    public static byte[] Tar(byte[] blob)
    {
        if (blob is [0x1f, 0x8b, ..])
        {
            using var gzip = new GZipStream(new MemoryStream(blob), CompressionMode.Decompress);
            var tar = new MemoryStream();
            gzip.CopyTo(tar);
            return tar.ToArray();
        }
        return blob;
    }

    private static string Hex(string digest) => digest["sha256:".Length..];

    /// <summary>
    /// docker save before Docker 25: each config as HEX.json, each layer as DIR/layer.tar (plain), a layer that an
    /// earlier image had as a link to its file, and manifest.json naming them and the tags.
    /// </summary>
    public static byte[] DockerSave(params (FakeImage Image, string[] Tags)[] images)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            var written = new Dictionary<string, string>();   // a layer's diff ID → its file
            var manifest = new JsonArray();
            for (int n = 0; n < images.Length; n++)
            {
                var (image, tags) = images[n];
                string config = Hex(image.Id) + ".json";
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, config) { DataStream = new MemoryStream(image.Config) });
                var layers = new JsonArray();
                for (int i = 0; i < image.Layers.Count; i++)
                {
                    string path = $"image{n}-layer{i}/layer.tar";
                    if (written.TryGetValue(image.Layers[i].DiffId, out string? earlier))
                        writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, path) { LinkName = "../" + earlier });
                    else
                    {
                        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(Tar(image.Layers[i].Blob)) });
                        written[image.Layers[i].DiffId] = path;
                    }
                    layers.Add(path);
                }
                manifest.Add(new JsonObject { ["Config"] = config, ["RepoTags"] = new JsonArray([.. tags.Select(t => (JsonNode)t)]), ["Layers"] = layers });
            }
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "manifest.json") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(manifest.ToJsonString())) });
        }
        return tar.ToArray();
    }

    /// <summary>docker save of Docker 25 and later: the blobs as they are (blobs/sha256/HEX), manifest.json naming them, and an OCI index beside it.</summary>
    public static byte[] DockerSave25(FakeImage image, params string[] tags)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Blob(byte[] content) => writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "blobs/sha256/" + Hex(FakeRegistry.Digest(content))) { DataStream = new MemoryStream(content) });
            Blob(image.Config);
            Blob(image.Manifest);
            foreach (var layer in image.Layers) Blob(layer.Blob);
            var manifest = new JsonArray(new JsonObject
            {
                ["Config"] = "blobs/sha256/" + Hex(image.Id),
                ["RepoTags"] = new JsonArray([.. tags.Select(t => (JsonNode)t)]),
                ["Layers"] = new JsonArray([.. image.Layers.Select(l => (JsonNode)("blobs/sha256/" + Hex(FakeRegistry.Digest(l.Blob))))]),
            });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "manifest.json") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(manifest.ToJsonString())) });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "oci-layout") { DataStream = new MemoryStream("""{"imageLayoutVersion":"1.0.0"}"""u8.ToArray()) });
        }
        return tar.ToArray();
    }

    /// <summary>An OCI image layout in a tar: index.json of an index per platform (amd64 and arm64), tagged by the OCI annotation.</summary>
    public static byte[] OciLayout(FakeImage amd64, FakeImage arm64, string? refName)
    {
        byte[] platforms = FakeImage.Index(("linux/amd64", amd64), ("linux/arm64", arm64));
        var descriptor = new JsonObject
        {
            ["mediaType"] = "application/vnd.oci.image.index.v1+json",
            ["digest"] = FakeRegistry.Digest(platforms),
            ["size"] = platforms.Length,
        };
        if (refName is not null) descriptor["annotations"] = new JsonObject { ["org.opencontainers.image.ref.name"] = refName };
        byte[] index = Encoding.UTF8.GetBytes(new JsonObject { ["schemaVersion"] = 2, ["manifests"] = new JsonArray(descriptor) }.ToJsonString());
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Blob(byte[] content) => writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "blobs/sha256/" + Hex(FakeRegistry.Digest(content))) { DataStream = new MemoryStream(content) });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "oci-layout") { DataStream = new MemoryStream("""{"imageLayoutVersion":"1.0.0"}"""u8.ToArray()) });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "index.json") { DataStream = new MemoryStream(index) });
            Blob(platforms);
            // (only the arm64 image's blobs: the other is not taken, and need not be there)
            Blob(arm64.Manifest);
            Blob(arm64.Config);
            foreach (var layer in arm64.Layers) Blob(layer.Blob);
        }
        return tar.ToArray();
    }

    public static byte[] Gzip(byte[] data)
    {
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(data);
        return output.ToArray();
    }
}

/// <summary>Images loaded from archives (<c>rulic load</c>, <c>docker load</c>), without a machine.</summary>
public sealed class ImageLoadTests : IAsyncLifetime
{
    private readonly string _store = Directory.CreateTempSubdirectory("rulidot-load-").FullName;
    private ContainerEngine _engine = null!;
    private readonly List<string> _lines = [];

    public async ValueTask InitializeAsync()
        => _engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions { StoreDirectory = _store, Credentials = new NoCredentials() });

    public async ValueTask DisposeAsync()
    {
        await _engine.DisposeAsync();
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Lines(List<string> lines) : IProgress<string>
    {
        public void Report(string value) => lines.Add(value);
    }

    private Task<IReadOnlyList<LoadedImage>> LoadAsync(byte[] archive) => _engine.Images.LoadAsync(new MemoryStream(archive), new Lines(_lines), Token);

    [Fact]
    public async Task LoadsAnArchiveAsDockerSaveWritesIt()
    {
        var image = FakeImage.Create();
        var loaded = Assert.Single(await LoadAsync(ImageArchives.DockerSave((image, ["registry.test/app:1", "app"]))));

        Assert.Equal(image.Id, loaded.Image.Id);
        Assert.Equal(["registry.test/app:1", "docker.io/library/app:latest"], loaded.Tags);
        Assert.Equal(image.Id, _engine.Images.Get("app").Id);
        Assert.Equal(image.Id, _engine.Images.Get("registry.test/app:1").Id);
        Assert.Equal(image.Layers.Select(l => l.DiffId), loaded.Image.Layers.Select(l => l.DiffId));
        // Plain tars, as docker save writes them: each its own diff ID
        Assert.All(loaded.Image.Layers, l => Assert.Equal((l.DiffId, MediaTypes.DockerLayer), (l.Digest, l.MediaType)));
        Assert.Equal(["/usr/bin/app"], _engine.Images.GetConfig(loaded.Image).Config!.Cmd);
        Assert.Empty(loaded.Image.RepoDigests);
        // The layers made the erofs images containers' roots are made of, as a pull makes them
        Assert.NotNull(await _engine.Images.GetLayerImagesAsync(loaded.Image, null, Token));
        Assert.Contains("Loaded image: registry.test/app:1", _lines);
        Assert.Contains("Loaded image: app:latest", _lines);
        Assert.Equal(2, _lines.Count(l => l.StartsWith("Loading layer ", StringComparison.Ordinal)));
        // Nothing of the load is left but the store's
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_store, "loads")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_store, "pulls")));
    }

    [Fact]
    public async Task ImagesOfOneArchiveShareTheirLayersByLinks()
    {
        byte[] shared = new TarBuilder().Directory("etc").File("etc/shared", "shared\n").ToArray();
        var first = FakeImage.FromTars([shared, new TarBuilder().File("one", "1\n").ToArray()], new JsonObject { ["Cmd"] = new JsonArray("one") });
        var second = FakeImage.FromTars([shared, new TarBuilder().File("two", "2\n").ToArray()], new JsonObject { ["Cmd"] = new JsonArray("two") });
        var loaded = await LoadAsync(ImageArchives.DockerSave((first, ["first:1"]), (second, ["second:1"])));

        Assert.Equal([first.Id, second.Id], loaded.Select(l => l.Image.Id));
        Assert.Equal(loaded[0].Image.Layers[0].Digest, loaded[1].Image.Layers[0].Digest);
        Assert.Equal(2, _engine.Images.List().Count);
    }

    [Fact]
    public async Task LoadsDockerSaveOfDocker25AndCompressedArchives()
    {
        var image = FakeImage.Create(cmd: ["/bin/new"]);
        var loaded = Assert.Single(await LoadAsync(ImageArchives.Gzip(ImageArchives.DockerSave25(image, "registry.test/new:2"))));

        Assert.Equal(image.Id, loaded.Image.Id);
        Assert.Equal(["registry.test/new:2"], loaded.Tags);
        // The blobs as they were (gzip), known by their bytes where manifest.json names no media type
        Assert.Equal(image.Layers.Select(l => FakeRegistry.Digest(l.Blob)), loaded.Image.Layers.Select(l => l.Digest));
        Assert.All(loaded.Image.Layers, l => Assert.Equal(MediaTypes.DockerLayerGzip, l.MediaType));
    }

    [Fact]
    public async Task LoadsAnOciLayoutsArm64Image()
    {
        var amd64 = FakeImage.Create(architecture: "amd64");
        var arm64 = FakeImage.Create(cmd: ["/bin/arm"]);
        var loaded = Assert.Single(await LoadAsync(ImageArchives.OciLayout(amd64, arm64, "registry.test/oci/app:3")));

        Assert.Equal(arm64.Id, loaded.Image.Id);
        Assert.Equal(["registry.test/oci/app:3"], loaded.Tags);
        Assert.Equal(arm64.ManifestDigest, loaded.Image.ManifestDigest);
        Assert.Equal(arm64.Layers.Select(l => FakeRegistry.Digest(l.Blob)), loaded.Image.Layers.Select(l => l.Digest));

        // A tag alone (no repository) names nothing: the image is loaded by its ID
        var untagged = Assert.Single(await LoadAsync(ImageArchives.OciLayout(amd64, FakeImage.Create(cmd: ["/bin/untagged"]), "3")));
        Assert.Empty(untagged.Tags);
        Assert.Contains($"Loaded image ID: {untagged.Image.Id}", _lines);
    }

    [Fact]
    public async Task AnArchiveOfAnImageWithoutLinuxArm64IsRefusedWhole()
    {
        var arm64 = FakeImage.Create();
        var amd64 = FakeImage.Create(architecture: "amd64", cmd: ["/bin/x86"]);
        var refused = await Assert.ThrowsAsync<ImagePlatformException>(() => LoadAsync(ImageArchives.DockerSave((arm64, ["ok:1"]), (amd64, ["x86:1"]))));
        Assert.Contains("x86:1", refused.Message);
        Assert.Empty(_engine.Images.List());
    }

    [Fact]
    public async Task WhatIsNotAsTheArchiveSaysIsRefused()
    {
        // A layer that is not what the config's diff ID says
        var wrong = FakeImage.Create(diffIdOverride: "sha256:" + new string('0', 64));
        await Assert.ThrowsAsync<DigestMismatchException>(() => LoadAsync(ImageArchives.DockerSave((wrong, ["wrong:1"]))));
        Assert.Empty(_engine.Images.List());

        // No manifest.json, no index.json
        var other = new TarBuilder().File("hello.txt", "hello\n").ToArray();
        Assert.Contains("not an image archive", (await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(other))).Message);

        // An entry outside the archive
        var escape = new MemoryStream();
        using (var writer = new TarWriter(escape, TarEntryFormat.Pax, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../escaped") { DataStream = new MemoryStream("x"u8.ToArray()) });
        Assert.Contains("outside", (await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(escape.ToArray()))).Message);
        Assert.False(File.Exists(Path.Combine(_store, "loads", "escaped")));

        // Not a tar at all
        Assert.Contains("not a tar archive", (await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync("hello\n"u8.ToArray()))).Message);
        // A tar cut short
        byte[] whole = ImageArchives.DockerSave((FakeImage.Create(), ["cut:1"]));
        Assert.Contains("cut short", (await Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(whole[..(whole.Length / 2 + 100)]))).Message);
        Assert.Empty(_engine.Images.List());

        // xz, which the runtime cannot read
        Assert.Contains("xz", (await Assert.ThrowsAsync<NotSupportedException>(() => LoadAsync([0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0, 1, 2]))).Message);
    }

    [Fact]
    public async Task ATagTakenByALoadIsNoLongerTheOtherImages()
    {
        var old = FakeImage.Create(cmd: ["/bin/old"]);
        var updated = FakeImage.Create(cmd: ["/bin/new"]);
        await LoadAsync(ImageArchives.DockerSave((old, ["app:1"])));
        await LoadAsync(ImageArchives.DockerSave((updated, ["app:1"])));
        Assert.Equal(updated.Id, _engine.Images.Get("app:1").Id);
        Assert.Empty(_engine.Images.Find(old.Id)!.RepoTags);
    }
}

/// <summary>A loaded image's containers, and docker load through the Engine API (skipped without the kernel).</summary>
public sealed class LoadedImageTests(DockerApiFixture fixture) : IClassFixture<DockerApiFixture>, IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DockerLoadThroughTheEngineApiAndAContainerOfIt()
    {
        var image = await TestImage.BuildAsync();
        using var client = fixture.CreateClient();
        using var content = new ByteArrayContent(ImageArchives.DockerSave((image, ["registry.test/loaded/busybox:1"])));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        using var response = await client.PostAsync("images/load?quiet=1", content, Token);
        string text = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.IsSuccessStatusCode, text);
        Assert.Equal("""{"stream":"Loaded image: registry.test/loaded/busybox:1\n"}""", text.Trim());

        await using var container = await fixture.Engine.Containers.CreateAsync(new ContainerSpec
        {
            Image = "registry.test/loaded/busybox:1",
            Command = ["sh", "-c", "cat /etc/kept; ls /etc/removed 2>&1"],
            MemoryMiB = 256,
        }, Token);
        var output = new StringBuilder();
        await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
        var exit = await container.WaitAsync(Token).WaitAsync(TimeSpan.FromMinutes(2), Token);
        Assert.Equal(1, exit.ExitCode);
        lock (output) Assert.Equal("kept\nls: /etc/removed: No such file or directory\n", output.ToString());
        await container.RemoveAsync(cancellationToken: Token);

        // An archive that is not one is the client's error, in Docker's form
        using var bad = new ByteArrayContent(new TarBuilder().File("hello.txt", "hello\n").ToArray());
        using var refused = await client.PostAsync("images/load", bad, Token);
        Assert.False(refused.IsSuccessStatusCode);
        Assert.Contains("not an image archive", await refused.Content.ReadAsStringAsync(Token));
    }
}
