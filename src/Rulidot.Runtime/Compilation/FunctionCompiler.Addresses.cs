using System.Reflection.Emit;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Compilation;

/// <summary>
/// What the address of a load or a store is made of, where the code before the access says so: a constant, or a
/// small constant added to something else. Both are a kernel's usual accesses (a variable at its address, a field of
/// what a pointer points to: the kernel is compiled with wrapping pointer arithmetic, so its compiler leaves a
/// field's offset as an add before the access and not as the access's own offset), and on a guarded memory64 each
/// cost a mask of the whole address (<see cref="EmitAddress(long, int)"/>).
/// </summary>
/// <remarks>
/// <para>
/// A constant address below 4 GiB is inside every guarded memory's span: the mask takes nothing off it, and the
/// access is the memory's base and a displacement.
/// </para>
/// <para>
/// A constant below <see cref="WasmCompilerOptions.UnusedLowMemory"/> that is added to the address is left to the
/// access's offset, which is added after the mask (or, on a checked memory, to the address as a number that does
/// not wrap): one mask then serves every field reached through the same pointer, and the constant is part of the
/// instruction that accesses the memory. See the option for when the two differ and why that is no valid access.
/// </para>
/// <para>
/// Nothing is emitted for such a constant, nor for its add: the access that takes the value is found by reading
/// ahead (<see cref="FindAddressUse"/>), only through straight code, and forms its address with what was left to
/// it (<see cref="EmitAddress(in Instruction, int)"/>). A constant address has no value on the IL stack in between,
/// which nothing but the access would touch: every instruction in between takes its operands from above it.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    // How far an address's use is looked for (instructions). A store's value is seldom longer; a constant whose
    // use is farther is compiled as any other
    private const int MaxAddressUseDistance = 64;

    // By the offset of the access in the code being compiled: the constant that was added to its address and is left
    // to its offset, and the constant that is its address
    private Dictionary<int, long>? _addedToAddress;
    private Dictionary<int, long>? _constantAddress;
    // The add that goes with a constant left to an access (its offset; -1: none)
    private int _elidedAdd = -1;
    // The code being compiled, in the function's: all of it, or a region method's region. Instructions' offsets are from its start
    private int _codeStart, _codeEnd = -1;

    /// <summary>
    /// A constant of the address type: whether it is left to the load or store whose address it is, or is added to.
    /// Nothing is emitted for it then.
    /// </summary>
    private bool TryLeaveConstantToAccess(ValType t, long value)
    {
        if (t != _ctx.AddressType || value < 0) return false;
        if (_nextOpcode == (t == ValType.I64 ? 0x7C : 0x6A))
        {
            // x + constant (compilers put the constant second)
            if (value == 0 || value >= _ctx.UnusedLowMemory) return false;
            // (the access's offset stays one of 32 bits, which a guarded memory's reservation holds past its span)
            if (!FindAddressUse(_nextOffset + 1, out int use, out long offset) || (ulong)offset > uint.MaxValue - (ulong)value) return false;
            (_addedToAddress ??= []).Add(use, value);
            _elidedAdd = _nextOffset;
            return true;
        }
        if (_ctx.GuardedMemory && _ctx.Memory64 && value <= uint.MaxValue
            && FindAddressUse(_nextOffset, out int at, out long o) && (ulong)o <= uint.MaxValue)
        {
            (_constantAddress ??= []).Add(at, value);
            return true;
        }
        return false;
    }

    /// <summary>Whether the add at <paramref name="offset"/> is the one of a constant that was left to an access: it has nothing to add.</summary>
    private bool IsElidedAdd(int offset)
    {
        if (offset != _elidedAdd) return false;
        _elidedAdd = -1;
        return true;
    }

    /// <summary>
    /// Whether the value that is on top of the stack before the instruction at <paramref name="position"/> ends as
    /// the address of a load or a store (an atomic or a SIMD one too), with straight code in between that leaves it
    /// where it is: that instruction's offset and its memory offset.
    /// </summary>
    private bool FindAddressUse(int position, out int at, out long offset)
    {
        at = -1;
        offset = 0;
        var code = _body.Code.Span[_codeStart..(_codeEnd < 0 ? _body.Code.Length : _codeEnd)];
        if (position >= code.Length) return false;
        var reader = new InstructionReader(code[position..]);
        int above = 0; // the values on the stack above the one that is followed
        for (int n = 0; n < MaxAddressUseDistance && reader.Read(out var ins); n++)
        {
            if (!TryGetStackUse(in ins, out int pops, out int pushes)) return false;
            if (pops > above)
            {
                // The instruction that takes the value. An access's address is the lowest of its operands
                bool access = ins.Opcode is >= 0x28 and <= 0x3E || IsSimdAccess(in ins) || IsAtomicAccess(in ins);
                if (!access || above != pops - 1) return false;
                at = position + ins.Offset;
                offset = ins.Imm;
                return true;
            }
            above += pushes - pops;
        }
        return false;
    }

    /// <summary>
    /// What an instruction of straight code takes off the stack and puts on it. False for control flow (blocks,
    /// branches, returns, unreachable) and for what is not known here.
    /// </summary>
    private bool TryGetStackUse(in Instruction ins, out int pops, out int pushes)
    {
        if (TryGetSimdStackUse(in ins, out pops, out pushes) || TryGetAtomicStackUse(in ins, out pops, out pushes)) return true;
        switch (ins.Opcode)
        {
            case 0x10:
                {
                    var f = _ctx.Module.GetFunctionType((int)ins.Imm);
                    (pops, pushes) = (f.Params.Length, f.Results.Length);
                    return true;
                }
            case 0x11:
                {
                    var f = _ctx.Module.Types[(int)ins.Imm];
                    (pops, pushes) = (f.Params.Length + 1, f.Results.Length);
                    return true;
                }
        }
        (pops, pushes) = ins.Opcode switch
        {
            0x01 => (0, 0),                               // nop
            0x1A => (1, 0),                               // drop
            0x1B or 0x1C => (3, 1),                       // select
            0x20 or 0x23 => (0, 1),                       // local.get, global.get
            0x21 or 0x24 => (1, 0),                       // local.set, global.set
            0x22 => (1, 1),                               // local.tee
            >= 0x28 and <= 0x35 => (1, 1),                // loads
            >= 0x36 and <= 0x3E => (2, 0),                // stores
            0x3F => (0, 1),                               // memory.size
            0x40 => (1, 1),                               // memory.grow
            >= 0x41 and <= 0x44 => (0, 1),                // constants
            0x45 or 0x50 => (1, 1),                       // eqz
            >= 0x46 and <= 0x66 => (2, 1),                // comparisons
            >= 0x67 and <= 0x69 => (1, 1),                // i32 clz, ctz, popcnt
            >= 0x6A and <= 0x78 => (2, 1),                // i32 arithmetic
            >= 0x79 and <= 0x7B => (1, 1),                // i64 clz, ctz, popcnt
            >= 0x7C and <= 0x8A => (2, 1),                // i64 arithmetic
            >= 0x8B and <= 0x91 => (1, 1),                // f32 unary
            >= 0x92 and <= 0x98 => (2, 1),                // f32 binary
            >= 0x99 and <= 0x9F => (1, 1),                // f64 unary
            >= 0xA0 and <= 0xA6 => (2, 1),                // f64 binary
            >= 0xA7 and <= 0xC4 => (1, 1),                // conversions, sign extensions
            >= 0xFC00 and <= 0xFC07 => (1, 1),            // saturating truncations
            0xFC08 or 0xFC0A or 0xFC0B => (3, 0),         // memory.init, memory.copy, memory.fill
            0xFC09 => (0, 0),                             // data.drop
            _ => (-1, -1),
        };
        return pops >= 0;
    }

    /// <summary>
    /// The native address of the access <paramref name="ins"/>, whose address has been popped and is on top of the
    /// IL stack unless it is a constant that was left to the access: as <see cref="EmitAddress(long, int)"/>, with
    /// what was left to it.
    /// </summary>
    private void EmitAddress(in Instruction ins, int size)
    {
        if (_constantAddress is not null && _constantAddress.Remove(ins.Offset, out long address))
        {
            // Below 4 GiB, as the offset is: inside the reservation, with nothing for the mask to take off
            _il.Emit(OpCodes.Ldloc, _memBase!);
            EmitOffset(address + ins.Imm);
            return;
        }
        long offset = ins.Imm;
        if (_addedToAddress is not null && _addedToAddress.Remove(ins.Offset, out long added)) offset += added;
        EmitAddress(offset, size);
    }
}
