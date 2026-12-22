// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Net;

internal readonly struct Exports(Func<string, Delegate>? resolve, Action<string, Type>? check)
{
    public T Get<T>(string name) where T : Delegate
    {
        string symbol = NetProvider.ImportModule + "_" + name;
        if (resolve is not null) return (T)resolve(symbol);
        check!(symbol, typeof(T));
        return null!; // link-time signature check only
    }
}

// Cached delegates to this CPU's Linux exports. No name lookup in packet loops.
internal sealed class Linux(Exports exports)
{
    internal readonly Func<long> Alloc = exports.Get<Func<long>>("alloc");
    internal readonly Func<long, int, int> Buffer = exports.Get<Func<long, int, int>>("buffer");
    internal readonly Action<long> Release = exports.Get<Action<long>>("release");
    internal readonly Action<long, long, int, int> Configure = exports.Get<Action<long, long, int, int>>("configure");
    internal readonly Action<long> AddNapi = exports.Get<Action<long>>("add_napi");
    internal readonly Action<long> DelNapi = exports.Get<Action<long>>("del_napi");
    internal readonly Func<long, int> Request = exports.Get<Func<long, int>>("request");
    internal readonly Action<long> Unrequest = exports.Get<Action<long>>("unrequest");
    internal readonly Func<long, int> RegisterDev = exports.Get<Func<long, int>>("register_dev");
    internal readonly Action<long> Enable = exports.Get<Action<long>>("enable");
    internal readonly Action<long> Disable = exports.Get<Action<long>>("disable");
    internal readonly Action<long> CarrierOn = exports.Get<Action<long>>("carrier_on");
    internal readonly Action<long> CarrierOff = exports.Get<Action<long>>("carrier_off");
    internal readonly Action<long> Start = exports.Get<Action<long>>("start");
    internal readonly Action<long> Stop = exports.Get<Action<long>>("stop");
    internal readonly Action<long> Schedule = exports.Get<Action<long>>("schedule");
    internal readonly Action Kick = exports.Get<Action>("kick");
    internal readonly Func<long, int, int> Complete = exports.Get<Func<long, int, int>>("complete");
    internal readonly Func<long, int, int, long> AllocateSkb = exports.Get<Func<long, int, int, long>>("allocate_skb");
    internal readonly Action<long, int> Gro = exports.Get<Action<long, int>>("gro");
    internal readonly Action<long, int, int, int> RxStats = exports.Get<Action<long, int, int, int>>("rx_stats");
    internal readonly Func<long, int> Queued = exports.Get<Func<long, int>>("queued");
    internal readonly Action<long, long> Enqueue = exports.Get<Action<long, long>>("enqueue");
    internal readonly Action<long> QueueWork = exports.Get<Action<long>>("queue_work");
    internal readonly Func<long, long> Dequeue = exports.Get<Func<long, long>>("dequeue");
    internal readonly Action<long> Cancel = exports.Get<Action<long>>("cancel");
    internal readonly Action<long> Purge = exports.Get<Action<long>>("purge");
    internal readonly Action BhDisable = exports.Get<Action>("bh_disable");
    internal readonly Action BhEnable = exports.Get<Action>("bh_enable");
    internal readonly Func<long, int> Length = exports.Get<Func<long, int>>("length");
    internal readonly Func<long, long> Linear = exports.Get<Func<long, long>>("linear");
    internal readonly Func<long, long, int> Head = exports.Get<Func<long, long, int>>("head");
    internal readonly Func<long, long, int, int> Fragment = exports.Get<Func<long, long, int, int>>("fragment");
    internal readonly Func<long, long, long> Copy = exports.Get<Func<long, long, long>>("copy");
    internal readonly Action<long, int> Sent = exports.Get<Action<long, int>>("sent");
    internal readonly Action<long> Dropped = exports.Get<Action<long>>("dropped");
    internal readonly Action<long> Consume = exports.Get<Action<long>>("consume");
}
