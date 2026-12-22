using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Rulidot.Bench;

/// <summary>A command to run on the host.</summary>
public sealed record ProcessSpec(string FileName, IReadOnlyList<string> Args)
{
    public string? WorkingDirectory { get; init; }
    /// <summary>Environment for the command; null as a value removes the variable.</summary>
    public IReadOnlyDictionary<string, string?> Env { get; init; } = new Dictionary<string, string?>();

    public string Display
    {
        get
        {
            var env = string.Concat(Env.Where(e => e.Value is not null).Select(e => $"{e.Key}={Quote(e.Value!)} "));
            return env + string.Join(' ', new[] { FileName }.Concat(Args).Select(Quote));
        }
    }

    static string Quote(string s) => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:=@,+%".Contains(c)) ? s : $"'{s.Replace("'", "'\\''")}'";
}

/// <summary>What a command did: its exit status, output, wall time and the memory of its process tree.</summary>
public sealed record ProcessResult(int ExitCode, bool TimedOut, string Stdout, string Stderr, TimeSpan Elapsed)
{
    /// <summary>The largest sum of the resident memory of the tree's processes, sampled.</summary>
    public long PeakTreeBytes { get; init; }
    /// <summary>The largest resident memory of one process of the tree, sampled.</summary>
    public long PeakProcessBytes { get; init; }
    /// <summary>The tree's resident memory at the last sample before it ended.</summary>
    public long LastTreeBytes { get; init; }
    /// <summary>Windows: the job's peak of committed memory (PeakJobMemoryUsed).</summary>
    public long? PeakCommitBytes { get; init; }
    /// <summary>What the memory figures are on this host.</summary>
    public string MemoryMeasure { get; init; } = "";

    public bool Ok => ExitCode == 0 && !TimedOut;
}

public static class ProcessRunner
{
    const int MaxCapture = 32 << 20;

    /// <summary>Runs a command to its end or its timeout (then its whole tree is killed), sampling its memory.</summary>
    public static async Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancel,
        Action<string>? onLine = null, TimeSpan? sampleEvery = null, Action<int>? started = null)
    {
        var info = new ProcessStartInfo(spec.FileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            WorkingDirectory = spec.WorkingDirectory ?? Environment.CurrentDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in spec.Args) info.ArgumentList.Add(a);
        foreach (var (k, v) in spec.Env)
        {
            if (v is null) info.Environment.Remove(k);
            else info.Environment[k] = v;
        }
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Append(stdout, e.Data, onLine);
        process.ErrorDataReceived += (_, e) => Append(stderr, e.Data, onLine);
        var clock = Stopwatch.StartNew();
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new BenchException($"cannot start {spec.FileName}: {e.Message}");
        }
        using var tree = ProcessTree.Watch(process);
        started?.Invoke(process.Id);
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        long peakTree = 0, peakOne = 0, last = 0;
        using var stopSampling = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            var every = sampleEvery ?? TimeSpan.FromMilliseconds(100);
            while (!stopSampling.IsCancellationRequested)
            {
                try
                {
                    var (sum, max) = tree.Sample();
                    if (sum > 0)
                    {
                        last = sum;
                        peakTree = Math.Max(peakTree, sum);
                        peakOne = Math.Max(peakOne, max);
                    }
                }
                catch (Exception) when (!process.HasExited)
                {
                    // a process of the tree ended while it was read
                }
                catch (Exception)
                {
                    break;
                }
                try { await Task.Delay(every, stopSampling.Token); } catch (OperationCanceledException) { break; }
            }
        });

        bool timedOut = false;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = !cancel.IsCancellationRequested;
                tree.Kill();
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)); } catch (TimeoutException) { }
            }
        }
        // (the output's last lines arrive after the exit)
        try { process.WaitForExit(); } catch (InvalidOperationException) { }
        clock.Stop();
        stopSampling.Cancel();
        await sampler;
        cancel.ThrowIfCancellationRequested();
        lock (stdout) lock (stderr)
            return new ProcessResult(timedOut ? 124 : process.ExitCode, timedOut, stdout.ToString(), stderr.ToString(), clock.Elapsed)
            {
                PeakTreeBytes = peakTree,
                PeakProcessBytes = peakOne,
                LastTreeBytes = last,
                PeakCommitBytes = tree.PeakCommitBytes,
                MemoryMeasure = tree.Measure,
            };
    }

    static void Append(StringBuilder to, string? line, Action<string>? onLine)
    {
        if (line is null) return;
        lock (to)
        {
            if (to.Length < MaxCapture) to.Append(line).Append('\n');
        }
        onLine?.Invoke(line);
    }

    /// <summary>Runs a command and returns its standard output, or throws with its error.</summary>
    public static async Task<string> OutputAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancel)
    {
        var r = await RunAsync(spec, timeout, cancel, sampleEvery: TimeSpan.FromSeconds(5));
        if (!r.Ok) throw new BenchException($"{spec.Display} failed ({(r.TimedOut ? "timed out" : $"exit {r.ExitCode}")}):\n{Tail(r.Stderr + r.Stdout, 20)}");
        return r.Stdout;
    }

    public static string Tail(string text, int lines)
    {
        var all = text.TrimEnd().Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
    }
}

/// <summary>A command's process tree: its resident memory sampled, and all of it killed (docs/benchmarks.md, Hosts).</summary>
public abstract partial class ProcessTree(Process root) : IDisposable
{
    protected Process Root { get; } = root;

    public static ProcessTree Watch(Process process)
    {
        if (OperatingSystem.IsWindows()) return new WindowsTree(process);
        if (OperatingSystem.IsLinux()) return new LinuxTree(process);
        if (OperatingSystem.IsMacOS()) return new MacTree(process);
        return new RootOnly(process);
    }

    /// <summary>The sum and the largest of the resident memory of the tree's processes.</summary>
    public abstract (long Sum, long Max) Sample();

    public virtual long? PeakCommitBytes => null;
    public abstract string Measure { get; }

    public virtual void Kill()
    {
        try { Root.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    public virtual void Dispose() { }

    sealed class RootOnly(Process p) : ProcessTree(p)
    {
        public override (long, long) Sample()
        {
            Root.Refresh();
            return (Root.WorkingSet64, Root.WorkingSet64);
        }

        public override string Measure => "the command's own working set, sampled";
    }

    /// <summary>Linux: the tree from /proc/*/stat (parent and resident pages).</summary>
    sealed class LinuxTree(Process p) : ProcessTree(p)
    {
        public override string Measure => "resident memory (RSS) of the process tree from /proc, sampled every 100 ms";

        public override (long, long) Sample()
        {
            var parent = new Dictionary<int, int>();
            var rss = new Dictionary<int, long>();
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
                string stat;
                try { stat = File.ReadAllText(Path.Combine(dir, "stat")); } catch (IOException) { continue; } catch (UnauthorizedAccessException) { continue; }
                int close = stat.LastIndexOf(')');
                if (close < 0) continue;
                // after "pid (comm) ": state ppid pgrp session tty_nr tpgid flags minflt cminflt majflt cmajflt utime
                // stime cutime cstime priority nice num_threads itrealvalue starttime vsize rss
                var f = stat[(close + 2)..].Split(' ');
                if (f.Length < 22) continue;
                parent[pid] = int.Parse(f[1]);
                rss[pid] = long.Parse(f[21]) * Environment.SystemPageSize;
            }
            return SumTree(Root.Id, parent, rss);
        }
    }

    static (long, long) SumTree(int root, Dictionary<int, int> parent, Dictionary<int, long> rss)
    {
        var children = parent.GroupBy(e => e.Value).ToDictionary(g => g.Key, g => g.Select(e => e.Key).ToList());
        long sum = 0, max = 0;
        var todo = new Stack<int>([root]);
        var seen = new HashSet<int>();
        while (todo.Count > 0)
        {
            int pid = todo.Pop();
            if (!seen.Add(pid)) continue;
            if (rss.TryGetValue(pid, out long r)) { sum += r; max = Math.Max(max, r); }
            if (children.TryGetValue(pid, out var list)) foreach (var c in list) todo.Push(c);
        }
        return (sum, max);
    }

    /// <summary>macOS: children by proc_listpids(PROC_PPID_ONLY), resident memory by the runtime (proc_pidinfo).</summary>
    [SupportedOSPlatform("macos")]
    sealed partial class MacTree(Process p) : ProcessTree(p)
    {
        const uint PROC_PPID_ONLY = 6;

        [LibraryImport("libproc.dylib")]
        private static partial int proc_listpids(uint type, uint typeinfo, [Out] int[] buffer, int buffersize);

        public override string Measure => "resident memory of the process tree (proc_listpids, the runtime's working set), sampled every 100 ms";

        public override (long, long) Sample()
        {
            long sum = 0, max = 0;
            var todo = new Stack<int>([Root.Id]);
            var seen = new HashSet<int>();
            var buffer = new int[4096];
            while (todo.Count > 0)
            {
                int pid = todo.Pop();
                if (!seen.Add(pid)) continue;
                try
                {
                    using var one = Process.GetProcessById(pid);
                    long ws = one.WorkingSet64;
                    sum += ws;
                    max = Math.Max(max, ws);
                }
                catch (ArgumentException) { continue; }
                catch (InvalidOperationException) { continue; }
                int bytes = proc_listpids(PROC_PPID_ONLY, (uint)pid, buffer, buffer.Length * sizeof(int));
                for (int i = 0; i < bytes / sizeof(int); i++) if (buffer[i] > 0) todo.Push(buffer[i]);
            }
            return (sum, max);
        }
    }

    /// <summary>Windows: the command in a job object; its processes' working sets sampled, the job's peak commit, and
    /// the job killed whole.</summary>
    [SupportedOSPlatform("windows")]
    sealed partial class WindowsTree : ProcessTree
    {
        const int JobObjectBasicProcessIdList = 3, JobObjectExtendedLimitInformation = 9;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
        readonly nint job;

        public WindowsTree(Process p) : base(p)
        {
            job = CreateJobObjectW(0, null);
            if (job == 0) return;
            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            unsafe { SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)); }
            // (a process the command starts before this is not in the job; the commands here start theirs later)
            AssignProcessToJobObject(job, p.Handle);
        }

        public override string Measure => "working sets of the job's processes, sampled every 100 ms; the job's peak commit (PeakJobMemoryUsed)";

        public override (long, long) Sample()
        {
            long sum = 0, max = 0;
            foreach (int pid in Pids())
            {
                try
                {
                    using var one = Process.GetProcessById(pid);
                    long ws = one.WorkingSet64;
                    sum += ws;
                    max = Math.Max(max, ws);
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            return (sum, max);
        }

        unsafe List<int> Pids()
        {
            var list = new List<int>();
            if (job == 0) { list.Add(Root.Id); return list; }
            const int Slots = 1024;
            var buffer = new byte[8 + Slots * 8];
            fixed (byte* b = buffer)
            {
                if (!QueryInformationJobObject(job, JobObjectBasicProcessIdList, b, (uint)buffer.Length, out _)) return list;
                uint count = *(uint*)(b + 4);
                for (uint i = 0; i < count && i < Slots; i++) list.Add((int)*(ulong*)(b + 8 + i * 8));
            }
            return list;
        }

        public override long? PeakCommitBytes
        {
            get
            {
                if (job == 0) return null;
                var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                unsafe
                {
                    return QueryInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION), out _)
                        ? (long)limits.PeakJobMemoryUsed : null;
                }
            }
        }

        public override void Kill()
        {
            if (job != 0) TerminateJobObject(job, 124);
            base.Kill();
        }

        public override void Dispose()
        {
            if (job != 0) CloseHandle(job);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial nint CreateJobObjectW(nint attributes, string? name);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool SetInformationJobObject(nint job, int infoClass, void* info, uint length);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool QueryInformationJobObject(nint job, int infoClass, void* info, uint length, out uint returned);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool AssignProcessToJobObject(nint job, nint process);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool TerminateJobObject(nint job, uint exitCode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint handle);
    }
}
