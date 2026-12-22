namespace Rulidot.Containers.Store;

/// <summary>
/// The store's <c>trash/</c>: a container's or a volume's directory that goes is moved there (a rename within the
/// store, which takes it out of sight at once) and deleted after, on the thread pool. Deleting can take
/// milliseconds where moving takes microseconds: a disk image's blocks are freed as it goes, and a file system that
/// discards online may trim them before the unlink returns. Whatever a process left there (it ended first) goes
/// with the next deletion of any process; a process waits for its own before it ends (<see cref="Emptied"/>).
/// </summary>
internal sealed class StoreTrash(string storeDirectory)
{
    private readonly string _directory = Path.Combine(storeDirectory, "trash");
    private readonly Lock _lock = new();
    private Task _emptying = Task.CompletedTask;
    private bool _queued;

    /// <summary>The directory of the trash.</summary>
    public string Directory => _directory;

    /// <summary>
    /// Moves a directory into the trash, to be deleted by <see cref="Empty"/>; false when it could not be moved
    /// (it is where it was, or there is none): the caller deletes it in place.
    /// </summary>
    public bool TryMove(string directory)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            System.IO.Directory.Move(directory, Path.Combine(_directory, $"{Path.GetFileName(directory)}.{Guid.NewGuid():N}"));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Gone already, held open (Windows renames no directory with an open file in it), or on another file system
            return false;
        }
    }

    /// <summary>Deletes what is in the trash on the thread pool: what was moved before this call, at least.</summary>
    public void Empty()
    {
        lock (_lock)
        {
            // A pass that has not started yet deletes what was moved by now as well
            if (_queued) return;
            _queued = true;
            _emptying = _emptying.ContinueWith(_ =>
            {
                lock (_lock) _queued = false;
                DeleteAll();
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>Ends when what <see cref="Empty"/> was asked for so far has been deleted.</summary>
    public Task Emptied
    {
        get { lock (_lock) return _emptying; }
    }

    private void DeleteAll()
    {
        string[] entries;
        try { entries = System.IO.Directory.GetFileSystemEntries(_directory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        foreach (string entry in entries)
        {
            try { System.IO.Directory.Delete(entry, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Another process deletes it meanwhile, or a file in it is still open (Windows): the next pass
            }
        }
    }
}
