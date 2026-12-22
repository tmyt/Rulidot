using System.Globalization;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

/// <summary>
/// Snapshots of a running machine (<see cref="LinuxMachine.SnapshotAsync"/>) and their restore
/// (<see cref="LinuxMachineOptions.Restore"/>).
/// </summary>
public class SnapshotTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string> RunAsync(LinuxMachine m, string script)
    {
        var r = await m.ExecuteAsync("sh", ["-c", BootedMachine.Script(script)], cancellationToken: Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.StandardError}");
        return r.StandardOutput;
    }

    private static async Task<double> UptimeAsync(LinuxMachine m)
        => double.Parse((await RunAsync(m, "cat /proc/uptime")).Split(' ')[0], CultureInfo.InvariantCulture);

    /// <summary>Through the file format, as a snapshot saved to a file and loaded again.</summary>
    private static KernelSnapshot RoundTrip(KernelSnapshot snapshot)
    {
        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        stream.Position = 0;
        return KernelSnapshot.ReadFrom(stream);
    }

    private static async Task<LinuxMachine> StartWithShellAsync(Func<LinuxMachineOptions, LinuxMachineOptions>? configure = null)
    {
        var m = BootedMachine.CreateOrSkip(configure);
        await m.StartAsync(Token);
        await BootedMachine.WaitForShellAsync(m);
        // The first prompt can reach the host while init is still doing I/O and cannot park.
        // Let the guest service a request before asking for a snapshot.
        await RunAsync(m, "true");
        return m;
    }

    [Fact]
    public async Task AStoppedMachineResumesWhereItWas()
    {
        KernelSnapshot snapshot;
        double before;
        await using (var m = await StartWithShellAsync())
        {
            await RunAsync(m, "echo kept > /tmp/state");
            m.SkipConsoleOutput();
            m.SendConsoleInput("sleep 1000 &\r");
            await m.WaitForConsoleOutputAsync(BootedMachine.Prompt, BootedMachine.CommandTimeout, Token);
            before = await UptimeAsync(m);

            snapshot = await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            var exit = await m.Completion.WaitAsync(BootedMachine.CommandTimeout, Token);
            Assert.Equal(ExitKind.Stopped, exit.Kind);
            Assert.Equal("stopped after a snapshot", exit.Reason);
            Assert.Equal(LinuxMachineState.Stopped, m.State);
            Assert.Equal(m.Banner, snapshot.Fingerprint);
        }
        Assert.Equal(128L << 20, snapshot.Memory.Size);
        Assert.True(snapshot.FreeBytes > 0, "the kernel reported no free pages");
        Assert.True(snapshot.Memory.StoredBytes + snapshot.FreeBytes <= snapshot.Memory.Size);
        Assert.True(snapshot.Memory.StoredBytes < snapshot.Memory.Size / 2, $"{snapshot.Memory.StoredBytes} bytes stored");
        Assert.True(snapshot.Devices.Vsock is { Started: true }, "the vsock driver had started");

        // Another memory size, command line and CPU count do not apply: the machine is the snapshot's
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = RoundTrip(snapshot), MemoryMiB = 64, ExtraCommandLine = "quiet" }))
        {
            await m.StartAsync(Token);
            Assert.Equal(LinuxMachineState.Running, m.State);
            Assert.Equal("kept\n", await RunAsync(m, "cat /tmp/state"));
            Assert.Equal("1\n", await RunAsync(m, "pidof sleep | wc -w"));
            Assert.Equal("1\n", await RunAsync(m, "awk '/^MemTotal/ { print ($2 > 65536) }' /proc/meminfo")); // more than the 64 MiB asked for
            // The monotonic clock goes on from the snapshot
            double after = await UptimeAsync(m);
            Assert.True(after >= before, $"uptime {after} after the restore, {before} before the snapshot");
            Assert.True(after < before + 60, $"uptime {after} after the restore, {before} before the snapshot");
            // The console's shell is still there
            m.SkipConsoleOutput();
            m.SendConsoleInput("echo restored-$((20 + 22))\r");
            await m.WaitForConsoleOutputAsync("restored-42", BootedMachine.CommandTimeout, Token);

            await m.ExecuteAsync("poweroff", cancellationToken: Token).ContinueWith(_ => { }, Token);
            var exit = await m.Completion.WaitAsync(BootedMachine.BootTimeout, Token);
            Assert.Equal(ExitKind.Halt, exit.Kind);
        }
    }

    [Fact]
    public async Task AMachineRunsOnAfterASnapshot()
    {
        await using var m = await StartWithShellAsync();
        await RunAsync(m, "echo before > /tmp/state");
        var snapshot = await m.SnapshotAsync(cancellationToken: Token);
        Assert.Equal(LinuxMachineState.Running, m.State);
        await RunAsync(m, "echo after > /tmp/state");
        Assert.Equal("after\n", await RunAsync(m, "cat /tmp/state"));

        // A second snapshot of the same machine, and the first restored next to it
        var second = await m.SnapshotAsync(cancellationToken: Token);
        Assert.Equal(snapshot.Memory.Size, second.Memory.Size);
        await using var restored = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot });
        await restored.StartAsync(Token);
        Assert.Equal("before\n", await RunAsync(restored, "cat /tmp/state"));
        Assert.Equal("after\n", await RunAsync(m, "cat /tmp/state"));
    }

    [Fact]
    public async Task ACommittedSnapshotStopsTheMachine()
    {
        var file = new MemoryStream();
        await using (var m = await StartWithShellAsync())
        {
            await RunAsync(m, "echo committed > /tmp/state");
            bool running = false;
            var snapshot = await m.SnapshotAsync(new SnapshotOptions
            {
                Commit = (s, ct) =>
                {
                    running = m.State == LinuxMachineState.Running; // the kernel waits for the commit
                    s.WriteTo(file);
                    return Task.CompletedTask;
                },
            }, Token);
            Assert.True(running);
            var exit = await m.Completion.WaitAsync(BootedMachine.CommandTimeout, Token);
            Assert.Equal(ExitKind.Stopped, exit.Kind);
        }
        file.Position = 0;
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = KernelSnapshot.ReadFrom(file) }))
        {
            await m.StartAsync(Token);
            Assert.Equal("committed\n", await RunAsync(m, "cat /tmp/state"));
        }
    }

    [Fact]
    public async Task AFailedCommitLeavesTheMachineRunning()
    {
        await using var m = await StartWithShellAsync();

        var failed = await Assert.ThrowsAsync<SnapshotCommitException>(() => m.SnapshotAsync(new SnapshotOptions
        {
            Commit = (_, _) => throw new IOException("disk full"),
        }, Token));
        Assert.False(failed.TimedOut);
        Assert.IsType<IOException>(failed.InnerException);
        Assert.Equal(LinuxMachineState.Running, m.State);
        Assert.Equal("ok\n", await RunAsync(m, "echo ok"));

        CancellationToken given = default;
        var timedOut = await Assert.ThrowsAsync<SnapshotCommitException>(() => m.SnapshotAsync(new SnapshotOptions
        {
            Commit = (_, ct) => Task.Delay(Timeout.Infinite, given = ct),
            CommitTimeout = TimeSpan.FromSeconds(1),
        }, Token));
        Assert.True(timedOut.TimedOut);
        Assert.True(given.IsCancellationRequested);
        Assert.Equal(LinuxMachineState.Running, m.State);
        Assert.Equal("ok\n", await RunAsync(m, "echo ok"));
    }

    [Fact]
    public async Task ARestoreNeedsTheDataDiskAsItWasSaved()
    {
        string dir = Directory.CreateTempSubdirectory("rulidot-test-").FullName;
        try
        {
            string data = Path.Combine(dir, "data.img");
            KernelSnapshot snapshot;
            await using (var m = await StartWithShellAsync(o => o with { DataDiskPath = data }))
            {
                await RunAsync(m, "echo saved > /data/x");
                snapshot = await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            }
            var disk = Assert.Single(snapshot.Disks);
            Assert.Equal(Path.GetFullPath(data), disk.Name);
            Assert.Equal(1, disk.Generation);
            Assert.True(File.Exists(data + ".kwsnap"));

            // Restored twice: nothing wrote the disk after the snapshot
            for (int i = 0; i < 2; i++)
            {
                await using var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = data, Restore = snapshot });
                await m.StartAsync(Token);
                Assert.Equal("saved\n", await RunAsync(m, "cat /data/x"));
                if (i == 1) await RunAsync(m, "echo later > /data/x && sync");
            }

            // The machine restored the second time wrote it: the snapshot no longer matches the disk
            await using (var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = data, Restore = snapshot }))
            {
                var e = await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
                Assert.Contains("written after the snapshot (generation 2, the snapshot has 1)", e.Message);
            }
            // Nor does a snapshot of another disk, or none
            await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot }))
                await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
            string other = Path.Combine(dir, "other.img");
            Assert.Throws<SnapshotException>(() => BootedMachine.CreateOrSkip(o => o with { DataDiskPath = other, Restore = snapshot })); // not made for a restore
            File.Copy(data, other); // a copy is another disk: its writes are not counted in the snapshot's
            await using (var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = other, Restore = snapshot }))
            {
                var e = await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
                Assert.Contains("is not the disk of the snapshot", e.Message);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AMachineSavedWithAPlaceholderResumesWithADiskOfItsOwn()
    {
        // The disk a resumed machine brings: nothing of it was there when the saved machine booted
        using var disk = new MemoryBlockDevice(8 << 20);
        var block = new byte[MemoryBlockDevice.OverlayBlockSize];
        "disk-of-its-own\n"u8.CopyTo(block);
        disk.LoadBlock(0, block);

        KernelSnapshot snapshot;
        await using (var m = await StartWithShellAsync(o => o with { Disks = [PlaceholderBlockDevice.For(disk)] }))
        {
            // The guest reads the placeholder, all zeros, and its page cache keeps what it read
            Assert.Equal("0\n", await RunAsync(m, "head -c 4096 /dev/wda | tr -d '\\0' | wc -c"));
            await RunAsync(m, "echo kept > /tmp/state");
            // The machine runs on and nothing is asked of its caches: with a placeholder they are dropped all the same
            snapshot = RoundTrip(await m.SnapshotAsync(cancellationToken: Token));
            Assert.Equal("kept\n", await RunAsync(m, "cat /tmp/state"));
        }
        Assert.Equal("placeholder size=8388608 block=512 rw features=14", Assert.Single(snapshot.Disks).Identity);

        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, Disks = [disk] }))
        {
            await m.StartAsync(Token);
            Assert.Equal("kept\n", await RunAsync(m, "cat /tmp/state"));
            // What the disk holds, not the zeros the saved machine had read there
            Assert.Equal("disk-of-its-own\n", await RunAsync(m, "head -c 16 /dev/wda"));
            await RunAsync(m, "echo written-by-the-guest | dd of=/dev/wda bs=4096 seek=5 conv=notrunc 2>/dev/null && sync");
            var written = new byte[21];
            await disk.ReadAsync(5 * 4096, written, Token);
            Assert.Equal("written-by-the-guest\n", System.Text.Encoding.ASCII.GetString(written));
        }

        // Only a disk of the placeholder's shape takes its place
        using var larger = new MemoryBlockDevice(16 << 20);
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, Disks = [larger] }))
        {
            var e = await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
            Assert.Contains("not of the shape of the snapshot's placeholder", e.Message);
        }
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot }))
            await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
    }

    [Fact]
    public async Task ARestoreNeedsTheSameKernelAndDevices()
    {
        KernelSnapshot snapshot;
        await using (var m = await StartWithShellAsync())
            snapshot = await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);

        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, EnableVsock = false }))
        {
            var e = await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
            Assert.Contains("vsock", e.Message);
        }
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, EnableShm = true }))
            await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));

        var otherKernel = new KernelSnapshot
        {
            Fingerprint = snapshot.Fingerprint + " (another build)",
            Memory64 = snapshot.Memory64,
            Memory = snapshot.Memory,
            Devices = snapshot.Devices,
        };
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = otherKernel }))
        {
            var e = await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
            Assert.Contains("another kernel build", e.Message);
        }
    }

    [Fact]
    public async Task ASnapshotOfSeveralCpusResumesOnAsMany()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found");
        Assert.SkipWhen(KernelPatch.SmpKernelFromBundle(File.ReadAllBytes(kernel)) is null, "this kernel file carries no SMP kernel");

        KernelSnapshot snapshot;
        await using (var m = await StartWithShellAsync(o => o with { Cpus = 2 }))
        {
            await RunAsync(m, "echo smp > /tmp/state");
            // Busy on both CPUs while the snapshot is taken
            m.SendConsoleInput("(while :; do :; done) & echo $! > /tmp/p; (while :; do :; done) & echo $! >> /tmp/p\r");
            await m.WaitForConsoleOutputAsync(BootedMachine.Prompt, BootedMachine.CommandTimeout, Token);
            Assert.Equal("2\n", await RunAsync(m, "wc -l < /tmp/p"));
            snapshot = RoundTrip(await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token));
        }
        Assert.Equal(2, snapshot.Cpus);

        // The CPU count comes from the snapshot
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot }))
        {
            await m.StartAsync(Token);
            Assert.Equal(2, m.Cpus);
            Assert.Equal("2\nsmp\n", await RunAsync(m, "nproc; cat /tmp/state"));
            Assert.Equal(2, m.CpusStarted);
            Assert.Equal("alive\n", await RunAsync(m, "for p in $(cat /tmp/p); do kill -0 $p || exit 1; done; echo alive; kill $(cat /tmp/p)"));
        }
    }

    [Fact]
    public async Task AMountSurvivesARestoreWithItsOpenFiles()
    {
        string dir = Directory.CreateTempSubdirectory("rulidot-test-").FullName;
        string other = Directory.CreateTempSubdirectory("rulidot-test-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "held.txt"), "held-1\nheld-2\n");
            KernelSnapshot snapshot;
            await using (var m = await StartWithShellAsync())
            {
                var mount = await m.MountAsync(dir, "/mnt/share", cancellationToken: Token);
                Assert.Same(mount, Assert.Single(m.Mounts));
                // The console's shell holds a file open and works in the mount
                m.SkipConsoleOutput();
                m.SendConsoleInput("exec 3< /mnt/share/held.txt; read -r l <&3; echo got-$l; cd /mnt/share\r");
                await m.WaitForConsoleOutputAsync("got-held-1", BootedMachine.CommandTimeout, Token);
                await m.WaitForConsoleOutputAsync("/mnt/share # ", BootedMachine.CommandTimeout, Token);
                snapshot = RoundTrip(await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token));
            }
            var saved = Assert.Single(snapshot.Devices.Vsock!.Mounts);
            Assert.Equal(("/mnt/share", false), (saved.GuestPath, saved.ReadOnly));
            Assert.Equal(Path.GetFullPath(dir), saved.HostDirectory);

            // Without the directory, or read-only where it was not, the restore is refused
            await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot }))
            {
                var e = await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
                Assert.Contains("mounted at /mnt/share", e.Message);
            }
            await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, RestoreMounts = [new HostMount(dir, "/mnt/share", ReadOnly: true)] }))
                await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
            await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, RestoreMounts = [new HostMount(dir, "/mnt/share"), new HostMount(other, "/mnt/other")] }))
                await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));

            File.AppendAllText(Path.Combine(dir, "held.txt"), "held-3\n"); // the host changes it meanwhile
            await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, RestoreMounts = [new HostMount(dir, "/mnt/share")] }))
            {
                await m.StartAsync(Token);
                var mount = Assert.Single(m.Mounts);
                Assert.Equal(("/mnt/share", Path.GetFullPath(dir)), (mount.GuestPath, mount.HostPath));
                // The open file reads on from where it was (with the size the guest knew: it looks again at an open)
                m.SkipConsoleOutput();
                m.SendConsoleInput("read -r l <&3; echo got-$l; pwd\r");
                await m.WaitForConsoleOutputAsync("got-held-2", BootedMachine.CommandTimeout, Token);
                await m.WaitForConsoleOutputAsync("/mnt/share # ", BootedMachine.CommandTimeout, Token);
                // New requests through the kept connection, both ways
                await RunAsync(m, "echo from-guest > /mnt/share/new.txt");
                Assert.Equal("from-guest\n", File.ReadAllText(Path.Combine(dir, "new.txt")));
                // The host's change shows once the guest's attributes of the file are a second old, as without a snapshot
                Assert.Equal("held-1\nheld-2\nheld-3\nnew.txt\n", await RunAsync(m, "sleep 1.2; cat /mnt/share/held.txt; ls /mnt/share | grep new"));
                // Another mount next to it, and the restored one unmounted once nothing uses it
                await using var second = await m.MountAsync(other, "/mnt/other", cancellationToken: Token);
                await RunAsync(m, "echo second > /mnt/other/x");
                Assert.Equal("second\n", File.ReadAllText(Path.Combine(other, "x")));
                m.SkipConsoleOutput();
                m.SendConsoleInput("exec 3<&-; cd ~\r");
                await m.WaitForConsoleOutputAsync("~ # ", BootedMachine.CommandTimeout, Token);
                await mount.UnmountAsync(Token);
                Assert.Same(second, Assert.Single(m.Mounts));
                Assert.Equal("0\n", await RunAsync(m, "grep -c ' /mnt/share ' /proc/mounts || true"));

                // A mount the guest unmounted by itself is not in a snapshot (once its connection ended)
                await RunAsync(m, "umount /mnt/other");
                KernelSnapshot? after = null;
                for (int i = 0; after is null; i++)
                {
                    try
                    {
                        after = await m.SnapshotAsync(cancellationToken: Token);
                    }
                    catch (SnapshotException) when (i < 10)
                    {
                        await Task.Delay(200, Token); // its connection is still closing
                    }
                }
                Assert.Empty(after.Devices.Vsock!.Mounts);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            Directory.Delete(other, recursive: true);
        }
    }

    /// <summary>
    /// A mount of a managed file system survives a restore given the file system again: the guest's open files are
    /// opened again on it by path (one whose open completes only later included), and the tree keeps what the guest
    /// and the host changed.
    /// </summary>
    [Fact]
    public async Task AManagedMountSurvivesARestore()
    {
        var tree = new ManagedFileTree();
        tree.WriteFile("/held.txt", "held-1\nheld-2\n");
        int opens = 0;
        // Opened after a while: at the restore, the kernel starts before this file is open again
        tree.AddFile("/slow", async (context, ct) =>
        {
            Interlocked.Increment(ref opens);
            await Task.Delay(300, ct);
            return ManagedFile.FromBytes("slow-1\nslow-2\n"u8.ToArray());
        });
        KernelSnapshot snapshot;
        await using (var m = await StartWithShellAsync())
        {
            await m.MountAsync(tree, "/srv/tree", cancellationToken: Token);
            await RunAsync(m, "echo before > /srv/tree/made.txt");
            m.SkipConsoleOutput();
            m.SendConsoleInput("exec 3< /srv/tree/held.txt 4< /srv/tree/slow; read -r l <&3; read -r s <&4; echo got-$l-$s\r");
            await m.WaitForConsoleOutputAsync("got-held-1-slow-1", BootedMachine.CommandTimeout, Token);
            await m.WaitForConsoleOutputAsync(BootedMachine.Prompt, BootedMachine.CommandTimeout, Token);
            snapshot = RoundTrip(await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token));
        }
        var saved = Assert.Single(snapshot.Devices.Vsock!.Mounts);
        Assert.Equal(("/srv/tree", true, false), (saved.GuestPath, saved.IsManaged, saved.ReadOnly));
        Assert.Equal(1, opens);

        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot }))
        {
            var e = await Assert.ThrowsAsync<SnapshotException>(() => m.StartAsync(Token));
            Assert.Contains($"a {nameof(ManagedFileSystem)} mounted at /srv/tree", e.Message);
        }

        tree.WriteFile("/host.txt", "from-host\n"); // the host changes it meanwhile
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, RestoreMounts = [new HostMount(tree, "/srv/tree")] }))
        {
            await m.StartAsync(Token);
            var mount = Assert.Single(m.Mounts);
            Assert.Equal(("/srv/tree", (string?)null), (mount.GuestPath, mount.HostPath));
            Assert.Same(tree, mount.FileSystem);
            // The open files read on from where they were
            m.SkipConsoleOutput();
            m.SendConsoleInput("read -r l <&3; read -r s <&4; echo got-$l-$s; exec 3<&- 4<&-\r");
            await m.WaitForConsoleOutputAsync("got-held-2-slow-2", BootedMachine.CommandTimeout, Token);
            await m.WaitForConsoleOutputAsync(BootedMachine.Prompt, BootedMachine.CommandTimeout, Token);
            Assert.Equal(2, opens);
            Assert.Equal("before\nfrom-host\n", await RunAsync(m, "cat /srv/tree/made.txt /srv/tree/host.txt"));
            await RunAsync(m, "echo after > /srv/tree/new.txt");
            Assert.Equal("after\n", tree.ReadText("/new.txt"));
        }
    }
}
