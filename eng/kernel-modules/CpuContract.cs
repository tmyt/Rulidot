// SPDX-License-Identifier: GPL-2.0-only
using System.Text;
using System.Text.RegularExpressions;
using Rulidot.GuestCpu;
using Seat = Rulidot.GuestCpu.KernelCpu.Seat;

/// <summary>
/// Generate the archive required by Linux's link from the patched header. Clang checks the
/// prototypes. After lowering to wasm32 the linker checks the actual Wasm types against Seat.
/// </summary>
internal static class CpuContract
{
    private static readonly Dictionary<string, string> Operations = new()
    {
        ["kw_cpu_init"] = nameof(Seat.CpuInit),
        ["kw_run"] = nameof(Seat.Run),
        ["kw_set_pgd"] = nameof(Seat.SetPgd),
        ["kw_flush_tlb_all"] = nameof(Seat.FlushAll),
        ["kw_flush_tlb_range"] = nameof(Seat.FlushRange),
        ["kw_flush_icache"] = nameof(Seat.FlushIcache),
        ["kw_clear_reservation"] = nameof(Seat.ClearReservation),
        ["kw_isa_supported"] = nameof(Seat.IsaSupported),
        ["kw_set_isa"] = nameof(Seat.SetIsa),
        ["kw_host_reset"] = nameof(Seat.Reset),
        ["kw_counter_is_clock"] = nameof(Seat.CounterIsClock),
        ["kw_crc32c"] = nameof(Seat.Crc32c),
    };

    public static void Generate(string header, string output)
    {
        string text = File.ReadAllText(header);
        var module = KernelCpu.ImportModule;
        var code = new StringBuilder($$"""
            /* SPDX-License-Identifier: GPL-2.0-or-later */
            /* Generated from the Linux CPU contract by eng/kernel-modules. */
            #include "kw_emu.h"
            _Static_assert(KW_ABI_VERSION == {{KernelCpu.AbiVersion}}, "CPU ABI mismatch");
            uint32_t kw_abi_version(void) { return KW_ABI_VERSION; }
            uint32_t kw_debug_last_stop(struct kw_cpu *cpu, uint64_t *block) { *block = 0; return 0; }

            static char words[4096];
            __attribute__((export_name("{{module}}_words"), used))
            char *{{module}}_words(void) { return words; }

            """);
        foreach (var (symbol, method) in Operations)
        {
            var match = Regex.Match(text, $@"(?m)^(void|uint32_t|uint64_t) {symbol}\(([^()]*)\);");
            if (!match.Success) throw new InvalidDataException($"Missing prototype for {symbol} in {header}");
            string result = match.Groups[1].Value, parameters = match.Groups[2].Value;
            string arguments = parameters == "void" ? "" : string.Join(", ",
                parameters.Split(',').Select(p => Regex.Match(p, @"\w+$").Value));
            bool init = method == nameof(Seat.CpuInit);
            string import = $"{module}_{method}";
            code.AppendLine($"__attribute__((import_module(\"{module}\"), import_name(\"{method}\")))");
            code.AppendLine($"{result} {import}({parameters}{(init ? ", uint64_t size, uint32_t abi" : "")});");
            code.AppendLine($"{result} {symbol}({parameters}) {{");
            code.AppendLine($"    {(result == "void" ? "" : "return ")}{import}({arguments}{(init ? ", KW_CPU_SIZE, KW_ABI_VERSION" : "")});");
            code.AppendLine("}");
        }
        File.WriteAllText(output, code.ToString().ReplaceLineEndings("\n"));
    }
}
