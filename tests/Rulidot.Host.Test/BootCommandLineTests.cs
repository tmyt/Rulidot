using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

public class BootCommandLineTests
{
    [Theory]
    [InlineData(true, 2, "kw.smp=5000000 console=hvc0 quiet")]
    [InlineData(true, 1, "console=hvc0 quiet")]
    [InlineData(false, 2, "console=hvc0 quiet")]
    public void OnlyLinkedKernelsWithSeveralCpusGetTheShorterIdle(bool linked, int cpus, string expected)
    {
        var options = new KernelOptions { ExtraCommandLine = "quiet" };
        Assert.Equal(expected, KernelHost.BootCommandLine(options, "console=hvc0", cpus, linked));
    }

    [Theory]
    [InlineData("kw.smp=boot", null, null, "kw.smp=boot")]
    [InlineData("quiet", "console=hvc0\tkw.smp=0", null, "console=hvc0\tkw.smp=0")]
    [InlineData("console=hvc0", null, "kw.smp=20000000", "console=hvc0 kw.smp=20000000")]
    [InlineData("kw.smp=boot", "quiet", null, "kw.smp=5000000 quiet")]
    [InlineData(null, null, null, "kw.smp=5000000")]
    [InlineData("quiet -- kw.smp=0", null, null, "kw.smp=5000000 quiet -- kw.smp=0")]
    [InlineData("msg=\"test kw.smp=0\"", null, null, "kw.smp=5000000 msg=\"test kw.smp=0\"")]
    public void TheEffectiveKernelArgumentsTakePrecedence(string? bundled, string? commandLine, string? extra, string expected)
    {
        var options = new KernelOptions { CommandLine = commandLine, ExtraCommandLine = extra };
        Assert.Equal(expected, KernelHost.BootCommandLine(options, bundled, 2, linked: true));
    }

    [Fact]
    public void TheDefaultNeverTruncatesTheCallersArguments()
    {
        const string prefix = "kw.smp=5000000 ";
        string fits = new('x', 511 - prefix.Length);
        Assert.Equal(prefix + fits, KernelHost.BootCommandLine(new(), fits, 2, linked: true));
        string tooLong = fits[..^1] + "あ";
        Assert.Equal(tooLong, KernelHost.BootCommandLine(new(), tooLong, 2, linked: true));
    }

    [Fact]
    public void AResumeGetsNoBootDefault()
    {
        using var memory = LinearMemory.Allocate(1);
        var snapshot = new KernelSnapshot { Fingerprint = "f", Cpus = 2, Memory = SnapshotMemory.Copy(memory, default, 0, out _) };
        Assert.Equal("quiet", KernelHost.BootCommandLine(new() { Restore = snapshot }, "quiet", 2, linked: true));
    }
}
