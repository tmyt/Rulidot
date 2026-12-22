// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules.Net;

// Resolve and type-check the six CPU 0 operations once, including on restore.
// Only BCL delegates cross the saved kernel's assembly load context.
internal sealed class NetHost(Func<string, Delegate> resolve)
{
    internal readonly Func<long, long> Init = Get<Func<long, long>>(resolve, nameof(Init));
    internal readonly Func<long> RxLength = Get<Func<long>>(resolve, nameof(RxLength));
    internal readonly Func<long, long, long> BeginBatch = Get<Func<long, long, long>>(resolve, nameof(BeginBatch));
    internal readonly Func<long, long, long> FillBatch = Get<Func<long, long, long>>(resolve, nameof(FillBatch));
    internal readonly Func<long, long, long> Send = Get<Func<long, long, long>>(resolve, nameof(Send));
    internal readonly Func<long, long, long, long> SendVector = Get<Func<long, long, long, long>>(resolve, nameof(SendVector));

    private static T Get<T>(Func<string, Delegate> resolve, string name) where T : Delegate =>
        resolve(name) as T ?? throw new InvalidOperationException($"Expected {NetProvider.ImportModule}.{name} to be {typeof(T)}");
}
