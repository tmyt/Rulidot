using Rulidot.Containers.Store;

namespace Rulidot.Containers.Test;

/// <summary>The store's trash: a directory moved out of sight at once and deleted after.</summary>
public sealed class StoreTrashTests : IDisposable
{
    private readonly string _store = Path.Combine(Path.GetTempPath(), "rulidot-trash-test-" + Guid.NewGuid().ToString("N"));

    public StoreTrashTests() => Directory.CreateDirectory(_store);

    public void Dispose()
    {
        try { Directory.Delete(_store, recursive: true); } catch (IOException) { }
    }

    private string MakeDirectory(string name)
    {
        string directory = Path.Combine(_store, "containers", name);
        Directory.CreateDirectory(Path.Combine(directory, "inner"));
        File.WriteAllText(Path.Combine(directory, "container.json"), "{}");
        File.WriteAllText(Path.Combine(directory, "inner", "file"), "x");
        // (a sparse disk, as a container's is)
        using (var disk = new FileStream(Path.Combine(directory, "rw.img"), FileMode.CreateNew)) disk.SetLength(1L << 30);
        return directory;
    }

    [Fact]
    public async Task AMovedDirectoryIsGoneAtOnceAndDeletedAfter()
    {
        var trash = new StoreTrash(_store);
        string directory = MakeDirectory("abc");
        Assert.True(trash.TryMove(directory));
        Assert.False(Directory.Exists(directory));
        Assert.Single(Directory.GetFileSystemEntries(trash.Directory));

        trash.Empty();
        await trash.Emptied.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Empty(Directory.GetFileSystemEntries(trash.Directory));
    }

    [Fact]
    public void ADirectoryThatIsNotThereIsNotMoved()
    {
        var trash = new StoreTrash(_store);
        Assert.False(trash.TryMove(Path.Combine(_store, "containers", "nothing")));
    }

    [Fact]
    public async Task OneNameMovedTwiceIsKeptTwiceUntilItIsDeleted()
    {
        var trash = new StoreTrash(_store);
        Assert.True(trash.TryMove(MakeDirectory("named")));
        Assert.True(trash.TryMove(MakeDirectory("named")));
        Assert.Equal(2, Directory.GetFileSystemEntries(trash.Directory).Length);
        trash.Empty();
        await trash.Emptied.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Empty(Directory.GetFileSystemEntries(trash.Directory));
    }

    [Fact]
    public async Task WhatAnotherProcessLeftGoesWithTheNextDeletion()
    {
        // A process that ended before it deleted what it had moved
        Assert.True(new StoreTrash(_store).TryMove(MakeDirectory("left")));

        var trash = new StoreTrash(_store);
        Assert.True(trash.TryMove(MakeDirectory("mine")));
        trash.Empty();
        await trash.Emptied.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Empty(Directory.GetFileSystemEntries(trash.Directory));
    }

    [Fact]
    public async Task EveryDirectoryMovedBeforeADeletionIsAskedForIsDeleted()
    {
        var trash = new StoreTrash(_store);
        var moves = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            Assert.True(trash.TryMove(MakeDirectory($"c{i}")));
            trash.Empty();
        }, TestContext.Current.CancellationToken));
        await Task.WhenAll(moves);
        await trash.Emptied.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Empty(Directory.GetFileSystemEntries(trash.Directory));
    }

    [Fact]
    public async Task NothingToDeleteIsDone()
    {
        var trash = new StoreTrash(_store);
        Assert.True(trash.Emptied.IsCompleted);
        trash.Empty();
        await trash.Emptied.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(trash.Directory));
    }
}
