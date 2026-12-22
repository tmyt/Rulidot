using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Rulidot.Bench;

/// <summary>The repository the runner runs from, and where it keeps what it makes (artifacts/bench).</summary>
public sealed class Repo
{
    public string Root { get; }
    public string Bench => Path.Combine(Root, "eng", "bench");
    public string Artifacts => Path.Combine(Root, "artifacts", "bench");
    public string Inputs => Path.Combine(Artifacts, "inputs");
    /// <summary>Worktrees of other commits: outside the checkout, where tools that look for a project by its name
    /// under the checkout (BenchmarkDotNet does, for eng/cpu-bench) would find it twice. RULIDOT_BENCH_BUILDS, else the
    /// user's local data (~/.local/share, ~/Library/Application Support, %LOCALAPPDATA%), one directory a checkout.</summary>
    public string Builds => Environment.GetEnvironmentVariable("RULIDOT_BENCH_BUILDS") is { Length: > 0 } dir ? Path.GetFullPath(dir)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
            "rulidot-bench", "builds", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Root)))[..12]);
    public string Stores => Path.Combine(Artifacts, "stores");
    public string Results => Path.Combine(Artifacts, "results");
    public string Temp => Path.Combine(Artifacts, "tmp");

    Repo(string root) => Root = root;

    /// <summary>The checkout that holds this runner: from the current directory up, else from the program's.</summary>
    public static Repo Find()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "eng", "bench", "Rulidot.Bench.csproj"))) return new Repo(d.FullName);
        }
        throw new BenchException("not in a checkout of Rulidot (no eng/bench/Rulidot.Bench.csproj above the current directory)");
    }

    public string Path_(string relative) => Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));
}

/// <summary>What the host is (docs/benchmarks.md, Running: The host).</summary>
public sealed record HostInfo
{
    public required string Name { get; init; }
    public required string Os { get; init; }
    public required string OsDescription { get; init; }
    public required string Architecture { get; init; }
    public required string Cpu { get; init; }
    public required int Cores { get; init; }
    public required long MemoryBytes { get; init; }
    public required string Dotnet { get; init; }
    public string? Power { get; init; }
    public bool? OnBattery { get; init; }
    public double? Load { get; init; }
    public bool Kvm { get; init; }

    public string Rid => $"{Os switch { "windows" => "win", "macos" => "osx", _ => "linux" }}-{Architecture}";

    public static string CurrentOs => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    public static HostInfo Read()
    {
        string os = CurrentOs;
        string arch = RuntimeInformation.OSArchitecture switch { System.Runtime.InteropServices.Architecture.X64 => "x64", System.Runtime.InteropServices.Architecture.Arm64 => "arm64", var a => a.ToString().ToLowerInvariant() };
        var (power, battery) = PowerState();
        return new HostInfo
        {
            Name = Environment.MachineName,
            Os = os,
            OsDescription = RuntimeInformation.OSDescription,
            Architecture = arch,
            Cpu = CpuModel(),
            Cores = Environment.ProcessorCount,
            MemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            Dotnet = RuntimeInformation.FrameworkDescription,
            Power = power,
            OnBattery = battery,
            Load = ReadLoad(),
            Kvm = OperatingSystem.IsLinux() && File.Exists("/dev/kvm"),
        };
    }

    static string CpuModel()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                    if (line.StartsWith("model name", StringComparison.Ordinal) || line.StartsWith("Model", StringComparison.Ordinal))
                        return line[(line.IndexOf(':') + 1)..].Trim();
            }
            else if (OperatingSystem.IsMacOS()) return Run("sysctl", "-n", "machdep.cpu.brand_string") ?? "?";
            else if (OperatingSystem.IsWindows()) return WindowsCpu() ?? "?";
        }
        catch (IOException) { }
        return RuntimeInformation.ProcessArchitecture.ToString();
    }

    [SupportedOSPlatform("windows")]
    static string? WindowsCpu()
        => Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string;

    static (string?, bool?) PowerState()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                string? governor = File.Exists("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor")
                    ? File.ReadAllText("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor").Trim() : null;
                bool? battery = null;
                if (Directory.Exists("/sys/class/power_supply"))
                    foreach (var supply in Directory.GetDirectories("/sys/class/power_supply"))
                    {
                        var type = Path.Combine(supply, "type");
                        var online = Path.Combine(supply, "online");
                        if (File.Exists(type) && File.ReadAllText(type).Trim() == "Mains" && File.Exists(online))
                            battery = File.ReadAllText(online).Trim() == "0";
                    }
                return (governor is null ? null : $"governor {governor}", battery);
            }
            if (OperatingSystem.IsMacOS())
            {
                string? batt = Run("pmset", "-g", "batt");
                string? low = Run("pmset", "-g");
                bool lowPower = low is not null && low.Split('\n').Any(l => l.Trim().StartsWith("lowpowermode", StringComparison.Ordinal) && l.TrimEnd().EndsWith('1'));
                return ((lowPower ? "low power mode" : "normal") , batt?.Contains("'Battery Power'", StringComparison.Ordinal));
            }
            if (OperatingSystem.IsWindows())
            {
                string? scheme = Run("powercfg", "/getactivescheme")?.Trim();
                return (scheme, WindowsOnBattery());
            }
        }
        catch (IOException) { }
        return (null, null);
    }

    [SupportedOSPlatform("windows")]
    static bool? WindowsOnBattery() => NativeWindows.GetSystemPowerStatus(out var s) ? s.ACLineStatus == 0 : null;

    static double? ReadLoad()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
            if (OperatingSystem.IsMacOS() && Run("sysctl", "-n", "vm.loadavg") is { } l)
                return double.Parse(l.Trim('{', '}', ' ', '\n').Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is IOException or FormatException) { }
        return null;
    }

    static string? Run(string file, params string[] args)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(info)!;
            string text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return p.ExitCode == 0 ? text.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>What to warn of before measuring.</summary>
    public IEnumerable<string> Warnings()
    {
        if (OnBattery == true) yield return "the machine runs on battery: its clocks may be lower, and change";
        if (Load is { } l && l > Cores * 0.25) yield return $"the load is {l:F1} on {Cores} cores: something else runs";
        if (Power is { } p && p.Contains("low power", StringComparison.Ordinal)) yield return "low power mode is on";
        if (Power is { } g && g.StartsWith("governor ", StringComparison.Ordinal) && g != "governor performance" && g != "governor schedutil")
            yield return $"the CPU frequency {g}";
    }
}

[SupportedOSPlatform("windows")]
static partial class NativeWindows
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
}
