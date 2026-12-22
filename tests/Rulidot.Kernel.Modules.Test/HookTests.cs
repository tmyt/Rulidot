using System.Text;
using Rulidot.Kernel.Samples;

namespace Rulidot.Kernel.Modules.Test;

public class HookTests
{
    // A second assembly registering the same path as the example.
    [ProcFile("rulidot_hello")]
    public static int Duplicate(Span<byte> output, long time) => 0;

    public static class Invalid
    {
        [ProcFile("../escape")]
        public static int Path(Span<byte> output, long time) => 0;

        [ProcFile("123")]
        public static int ProcessId(Span<byte> output, long time) => 0;

        [KernelInit, ProcFile("file")]
        public static int Both(Span<byte> output, long time) => 0;

        [KernelInit]
        public static int WrongSignature(byte[] output, int time) => 0;
    }

    [Theory]
    [InlineData(nameof(Invalid.Path))]
    [InlineData(nameof(Invalid.ProcessId))]
    [InlineData(nameof(Invalid.Both))]
    [InlineData(nameof(Invalid.WrongSignature))]
    public void InvalidHooksIdentifyTheOffendingMethod(string name)
    {
        var method = typeof(Invalid).GetMethod(name)!;
        var error = Assert.Throws<InvalidDataException>(() => ModuleCatalog.Read(method));
        Assert.Contains(name, error.Message);
    }

    [Fact]
    public void DuplicatePathsAndEmptyLibrariesFailBeforeEmission()
    {
        var sample = typeof(Example).Assembly;
        var duplicate = Assert.Throws<InvalidDataException>(() => new ModuleCatalog([sample, GetType().Assembly]));
        Assert.Contains("rulidot_hello", duplicate.Message);
        Assert.Throws<InvalidDataException>(() => new ModuleCatalog([sample, sample]));
        Assert.Throws<InvalidDataException>(() => new ModuleCatalog([typeof(ModuleImports).Assembly]));
    }

    [Fact]
    public unsafe void GeneratedFactoryCallsTheSelectedMethods()
    {
        var catalog = new ModuleCatalog([typeof(Example).Assembly]);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var module = catalog.EmitProvider(Path.Combine(directory.FullName, "hooks.dll"));
            var open = module.Provider.GetMethod("Open")!.CreateDelegate<Func<ModuleImports>>();
            var instance = open();
            Assert.NotSame(instance, open());
            byte* page = stackalloc byte[ModuleImports.Capacity];
            instance.Attach((nint)page, ModuleImports.Capacity);
            int init = catalog.Entries.ToList().FindIndex(e => e.Name is null);
            int clock = catalog.Entries.ToList().FindIndex(e => e.Name == "rulidot_clock");
            int size = instance.Invoke(init, 0, 0);
            Assert.Equal("Rulidot C# example initialized", Encoding.UTF8.GetString(page, size));
            Assert.Equal(0, page[size]);
            instance.Name(clock, 0);
            Assert.Equal("rulidot_clock", System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)page));
            size = instance.Invoke(clock, 0, 42);
            Assert.Equal("monotonic_ns 42\n", Encoding.UTF8.GetString(page, size));
            instance.Close();
            Assert.Throws<InvalidOperationException>(() => instance.Invoke(clock, 0, 1));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public unsafe void CallbacksCannotLeakStackDataOrReturnInvalidLengths()
    {
        var module = new ModuleImports(["file", "error", "tooBig", "invalid", "throws", null, null],
        [
            (output, _) => { output[0] = 1; return output.Length; },
            (_, _) => -28,
            (output, _) => output.Length + 1,
            (_, _) => -4096,
            (_, _) => throw new InvalidOperationException(),
            (_, _) => ModuleImports.Capacity,
            (_, _) => 1, // embedded NUL in a printk message
        ]);
        byte* page = stackalloc byte[ModuleImports.Capacity];
        new Span<byte>(page, ModuleImports.Capacity).Fill(0xff);
        module.Attach((nint)page, ModuleImports.Capacity);
        Assert.Equal(ModuleImports.Capacity, module.Invoke(0, 0, 0));
        Assert.Equal(1, page[0]);
        Assert.Equal(0, page[ModuleImports.Capacity - 1]);
        Assert.Equal(-28, module.Invoke(1, 0, 0));
        for (int i = 2; i < 7; i++) Assert.Equal(-5, module.Invoke(i, 0, 0));
        Assert.Throws<InvalidOperationException>(() => module.Invoke(0, 1, 0));
    }
}
