// SPDX-License-Identifier: GPL-2.0-only
using Rulidot.Kernel.Modules;
using Rulidot.Runtime.Wasm;
using static Rulidot.Runtime.Wasm.ValType;

/// <summary>Only this glue needs the Linux ABI. Callbacks receive a buffer and guest time.</summary>
internal static class HookLinker
{
    public static void Link(KernelLinker link, WasmModule kernel, string module, IReadOnlyList<ModuleCatalog.Entry> entries)
    {
        int name = link.Binding(module, nameof(ModuleImports.Name), new([I32, I64], []));
        int invoke = link.Binding(module, nameof(ModuleImports.Invoke), new([I32, I64, I64], [I32]));
        int init = link.Symbol("proc_version_init", new([], [I32]));
        int clock = link.Symbol("ktime_get", new([], [I64]));
        int sp = kernel.GlobalNames.Single(p => p.Value == "__stack_pointer").Key;
        if (kernel.GetGlobalType(sp) != new GlobalType(I64, true))
            throw new InvalidDataException("Expected a mutable i64 kernel stack pointer");

        // Preserve the original initcall and its position in Linux's init sequence. procfs is ready
        // here. proc_create_single_data copies the name, so all files can reuse this stack frame.
        var register = link.Function("rulidot_modules_init", new([], [I32]), out int registerIndex, I32);
        link.ReplaceTableEntry(init, registerIndex);
        register.Call(init);
        register.Op(0x22, 0, 0x04, 0x40); // local.tee 0, if (error)
        register.Local(0); register.Op(0x0f, 0x0b);
        Reserve(register);

        if (entries.Any(e => e.Name is null))
        {
            int print = link.Symbol("_printk", new([I64, I64], []));
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Name is not null) continue;
                Invoke(register, i);
                register.Op(0x22, 0); // local.tee 0
                register.Const32(0); register.Op(0x48, 0x04, 0x40); // if (count < 0)
                Release(register);
                register.Local(0); register.Op(0x0f, 0x0b);
                register.Local(0); register.Op(0x04, 0x40); // if (count != 0)

                // wasm64 varargs: a pointer to the first argument. Keep the format constant
                // so a '%' in the hook's output can never direct printk to read more arguments.
                // Linux passes 64-bit pointers; stores address a memory64 with them, and the lowered
                // 32-bit memory with their low half.
                register.Global(sp); Address(register); register.Global(sp);
                register.Op(0x37, 3); register.U(ModuleImports.Capacity); // i64.store buffer pointer
                register.Global(sp); Address(register); register.Const32(0x000a7325); // "%s\n\0"
                register.Op(0x36, 2); register.U(ModuleImports.Capacity + 8); // i32.store
                register.Global(sp); register.Const64(ModuleImports.Capacity + 8); register.Op(0x7c);
                register.Global(sp); register.Const64(ModuleImports.Capacity); register.Op(0x7c);
                register.Call(print);
                register.Op(0x0b);
            }
        }

        if (entries.Any(e => e.Name is not null))
        {
            int create = link.Symbol("proc_create_single_data", new([I64, I32, I64, I64, I64], [I64]));
            int write = link.Symbol("seq_write", new([I64, I64, I64], []));
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Name is null) continue;
                var read = link.Function($"rulidot_proc_show_{i}", new([I64, I64], [I32]), out int callback);
                int slot = link.AppendTableEntry(callback);
                // show(struct seq_file *m, void *unused). Reuse the second argument as an i64 count.
                Reserve(read);
                Invoke(read, i);
                read.Op(0xac, 0x22, 1); // extend_i32_s, local.tee 1
                read.Const64(0); read.Op(0x55, 0x04, 0x7f); // if (count > 0), result i32
                read.Local(0); read.Global(sp); read.Local(1); read.Call(write);
                read.Const32(0);
                read.Op(0x05); // else return zero or the negative errno
                read.Local(1); read.Op(0xa7, 0x0b);
                Release(read);

                register.Const32(i); register.Global(sp); register.Call(name);
                register.Global(sp); register.Const32(0x124); // mode 0444
                register.Const64(0); register.Const64(slot); register.Const64(0);
                register.Call(create);
                register.Op(0x50, 0x04, 0x40); // if (!entry)
                Release(register);
                register.Const32(-12); register.Op(0x0f, 0x0b); // -ENOMEM
            }
        }
        Release(register);
        register.Const32(0);

        // A pointer as a store's address: wrapped to the lowered kernel's 32-bit memory (i32.wrap_i64)
        void Address(WasmBytes code)
        {
            if (!link.Memory64) code.Op(0xa7);
        }

        void Invoke(WasmBytes code, int index)
        {
            code.Const32(index); code.Global(sp); code.Call(clock); code.Call(invoke);
        }

        // 16-byte aligned, with room after the borrowed buffer for printk's arguments.
        const int frame = ModuleImports.Capacity + 16;
        void Reserve(WasmBytes code)
        {
            code.Global(sp); code.Const64(frame); code.Op(0x7d); code.SetGlobal(sp);
        }

        void Release(WasmBytes code)
        {
            code.Global(sp); code.Const64(frame); code.Op(0x7c); code.SetGlobal(sp);
        }
    }
}
