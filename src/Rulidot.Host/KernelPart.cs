using System.Reflection;
using System.Runtime.Loader;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host;

/// <summary>
/// A part of a kernel that is not in the kernel's module and not the host's either: the kernel's side brings it,
/// and it answers one of the kernel's import modules. The host discovers parts from the kernel's files.
/// The import module identifies the control exports and the optional host services available to the part.
/// The standard kernel has a CPU, an input driver and a network driver.
/// </summary>
/// <remarks>
/// <para>
/// A saved assembly records the provider for each import module (<see cref="CompiledModule.StaticImports"/>).
/// Its compiled code calls the provider directly. An instance provider receives its memory in Start. An
/// assembly beside the application may bring it (<see cref="BesidePattern"/>), which names the module and the
/// type in its metadata (<see cref="ProviderMetadata"/>: "module=Namespace.Type"); the host then binds the
/// kernel's imports to it and tells it where the instance's memory is, as it does with any imports of a kernel
/// compiled when it starts (<c>static object Open()</c>, which gives <c>IReadOnlyDictionary&lt;string,
/// Delegate&gt; Imports</c> and <c>void Attach(nint memory, ulong size)</c>). An instance can also provide
/// <c>void BindExports(Func&lt;string, Delegate&gt; exports)</c> to call back into its Linux instance and
/// <c>void BindHostServices(Func&lt;string, Delegate&gt; resolve)</c> to bind the host operations
/// offered to this module on this CPU. Resolvers are scoped to a machine and never stored in a snapshot.
/// </para>
/// <para>
/// What the host must know of a part before it loads a kernel it asks the part's type, by name: the static
/// properties <c>bool IsSupported</c> and <c>string Unsupported</c>, and the constant <c>string SourceHash</c>.
/// </para>
/// <para>
/// Everything else is said through the kernel, as text in a page of the kernel's memory, by the kernel's exports
/// named after the import module M (for the repository's kernel: eng/kernel-modules). <c>M_words</c> gives the
/// page's address. <c>M_option</c>: the page has "name=value", something the machine was asked for; 0, or -1
/// with why in the page. <c>M_text(kind, index)</c>: a line of a kind into the page, and its length, or -1 for no
/// such line; kinds 0, what the part is in a few words; 1, what the log should say when it starts; 2, what it
/// did; 3, what it counts, "name=number". <c>M_close</c>: the instance runs no more. The instances of an SMP
/// kernel have one memory and so one page: the host uses it for one of them at a time.
/// </para>
/// </remarks>
internal sealed class KernelPart
{
    /// <summary>The assemblies beside the application that may bring parts of a kernel's side.</summary>
    public const string BesidePattern = "Rulidot.Kernel.*.dll";

    /// <summary>The key of the assembly metadata by which such an assembly names its part: the import module, "=", the type.</summary>
    public const string ProviderMetadata = "Rulidot.ImportProvider";

    private static readonly Lazy<IReadOnlyDictionary<string, Type>> s_beside = new(FindBeside);

    private static IReadOnlyDictionary<string, Type> FindBeside()
    {
        var found = new Dictionary<string, Type>(StringComparer.Ordinal);
        void Look(Assembly assembly)
        {
            foreach (var metadata in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (metadata.Key != ProviderMetadata || metadata.Value is not { } value) continue;
                int eq = value.IndexOf('=');
                if (eq > 0 && assembly.GetType(value[(eq + 1)..]) is { } type) found.TryAdd(value[..eq], type);
            }
        }
        // Already in the process (a program that brought it), or beside the application
        // (a process that can load no assembly has what is linked into it: its kernel's own part, LinkedKernel)
        if (LinkedKernel.IsTheOnlyWay) return found;
        foreach (Assembly loaded in AssemblyLoadContext.Default.Assemblies)
            if (!loaded.IsDynamic) Look(loaded);
        foreach (string path in Directory.EnumerateFiles(AppContext.BaseDirectory, BesidePattern))
        {
            try
            {
                Look(AssemblyLoadContext.Default.LoadFromAssemblyPath(path));
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException)
            {
            }
        }
        return found;
    }

    /// <summary>The parts that assemblies beside the application bring, by the import module each answers.</summary>
    public static IReadOnlyDictionary<string, Type> Beside => s_beside.Value;

    private static T Static<T>(Type type, string property) => (T)type.GetProperty(property, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>Whether this process can have a part.</summary>
    public static bool IsSupported(Type provider) => Static<bool>(provider, "IsSupported");

    /// <summary>Why not, for the log.</summary>
    public static string Unsupported(Type provider) => Static<string>(provider, "Unsupported");

    private static string? SourcesOf(Type provider) => provider.GetField("SourceHash", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string;

    /// <summary>
    /// Whether a part that a kernel's assembly holds is of other sources than the one an assembly beside the
    /// application brings for the same module, which then is newer than the kernel's assembly was saved (somebody
    /// is at work on that part).
    /// </summary>
    public static bool IsOlder(string module, Type inKernel)
        => Beside.TryGetValue(module, out Type? beside) && SourcesOf(beside) != SourcesOf(inKernel);

    private const int TextDescription = 0, TextNotes = 1, TextReport = 2, TextCounters = 3;

    private readonly object? _beside;
    private WasmInstance? _instance;
    private Func<int>? _option;
    private Func<int, int, int>? _text;
    private Action? _close;
    private ulong _words;

    /// <param name="module">The import module it answers.</param>
    /// <param name="provider">Its type: of the kernel's own assembly, or of one beside the application.</param>
    /// <param name="inKernel">The type is of the kernel's own assembly, whose code calls it.</param>
    public KernelPart(string module, Type provider, bool inKernel)
    {
        Module = module;
        InTheKernelsAssembly = inKernel;
        if (!inKernel) _beside = provider.GetMethod("Open", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
    }

    /// <summary>The import module it answers.</summary>
    public string Module { get; }

    /// <summary>Whether it is the one in the kernel's own assembly, and not of an assembly beside the application.</summary>
    public bool InTheKernelsAssembly { get; }

    /// <summary>It in a few words, for the log, as the part says it once its instance of the kernel is there.</summary>
    public string? Description { get; private set; }

    /// <summary>What the log should say of it when it starts.</summary>
    public string[] Notes { get; private set; } = [];

    /// <summary>Binds the kernel's imports of the module to the functions of a part beside the application (a kernel whose code calls the part itself asks for none).</summary>
    public void AddImports(WasmImports imports)
    {
        if (_beside is null) return;
        var functions = (IReadOnlyDictionary<string, Delegate>)_beside.GetType().GetProperty("Imports")!.GetValue(_beside)!;
        foreach (var (name, function) in functions) imports.AddFunction(Module, name, function);
    }

    /// <summary>
    /// The instantiated kernel, before it runs: the part is told what the machine was asked for, through the
    /// kernel, and says what it is. A part beside the application is first told where the kernel's memory is.
    /// </summary>
    /// <param name="options">What the machine was asked for, by names that a part knows or leaves alone.</param>
    /// <exception cref="ArgumentException">The part has no such value of an option; the message is the part's.</exception>
    public unsafe void Start(WasmInstance instance, IReadOnlyDictionary<string, string> options, Func<string, Delegate>? services)
    {
        // A saved kernel can open a provider in either state mode. Older static-method
        // bindings find the memory in the kernel's own fields and have no object to attach.
        object? told = _beside ?? instance.GetStaticImports(Module);
        told?.GetType().GetMethod("Attach")!.Invoke(told, [(nint)instance.Memory.Pointer, instance.Memory.Size]);
        // A driver can call typed Linux bindings in its own instance. A restored machine gets
        // fresh delegates here too, before resuming at kw_resume instead of its initcalls.
        if (told?.GetType().GetMethod("BindExports", [typeof(Func<string, Delegate>)]) is { } bind)
            bind.Invoke(told, [new Func<string, Delegate>(instance.GetFunction<Delegate>)]);
        if (services is not null && told?.GetType().GetMethod("BindHostServices", [typeof(Func<string, Delegate>)]) is { } connect)
            connect.Invoke(told, [services]);
        foreach (string export in (string[])["words", "option", "text", "close"])
        {
            if (!instance.HasExport($"{Module}_{export}"))
                throw new InvalidOperationException($"the kernel has no export {Module}_{export}: its host has no way to speak with the kernel's part for its imports of \"{Module}\" (a kernel built before that part spoke through the kernel)");
        }
        _words = (ulong)instance.GetFunction<Func<long>>($"{Module}_words")();
        _option = instance.GetFunction<Func<int>>($"{Module}_option");
        _text = instance.GetFunction<Func<int, int, int>>($"{Module}_text");
        _close = instance.GetFunction<Action>($"{Module}_close");
        lock (instance.Memory)
        {
            foreach (var (name, value) in options)
            {
                instance.Memory.Write(_words, [.. System.Text.Encoding.UTF8.GetBytes($"{name}={value}"), 0]);
                if (_option() != 0) throw new ArgumentException(instance.Memory.ReadCString(_words, PageSize), nameof(options));
            }
            // (from here on it is asked for its lines, which makes it what it was asked to be)
            _instance = instance;
        }
        if (Lines(TextDescription) is [string said, ..])
            Description = said + (InTheKernelsAssembly ? ", in the kernel's own assembly" : "");
        Notes = Lines(TextNotes);
    }

    /// <summary>
    /// Something more that the part must know before the kernel runs, or the same again with another value: said
    /// as an option is (<see cref="Start"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The part has no such value of the option; the message is the part's.</exception>
    public void Tell(string name, string value)
    {
        if (_instance is not { } instance) return;
        lock (instance.Memory)
        {
            instance.Memory.Write(_words, [.. System.Text.Encoding.UTF8.GetBytes($"{name}={value}"), 0]);
            if (_option!() != 0) throw new ArgumentException(instance.Memory.ReadCString(_words, PageSize), nameof(value));
        }
    }

    private const int PageSize = 4096;

    // (the lines of a kind: made by the part at the first, read out of the page one by one)
    private string[] Lines(int kind)
    {
        if (_instance is not { } instance) return [];
        List<string> lines = [];
        lock (instance.Memory)
        {
            for (int index = 0; _text!(kind, index) >= 0; index++) lines.Add(instance.Memory.ReadCString(_words, PageSize));
        }
        return [.. lines];
    }

    /// <summary>What it counts, by its own names.</summary>
    public IReadOnlyDictionary<string, long> Counters
    {
        get
        {
            var counters = new Dictionary<string, long>();
            foreach (string line in Lines(TextCounters))
            {
                int eq = line.LastIndexOf('=');
                if (eq > 0 && long.TryParse(line.AsSpan(eq + 1), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out long count))
                    counters[line[..eq]] = count;
            }
            return counters;
        }
    }

    /// <summary>What it did, as lines for the log.</summary>
    public string[] Report() => Lines(TextReport);

    /// <summary>The instance of the kernel runs no more: the part lets go of what it holds. Nothing is asked of it afterwards.</summary>
    public void Close()
    {
        if (_instance is not { } instance) return;
        _instance = null;
        lock (instance.Memory) _close!();
    }
}
