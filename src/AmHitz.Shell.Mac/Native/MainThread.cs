using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AmHitz.Shell.Mac.Native;

/// <summary>Continues <c>await</c> on the main thread. Only there can windows be used.</summary>
internal sealed unsafe partial class MainThread : SynchronizationContext
{
    private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";

    private static readonly nint Queue = NativeLibrary.GetExport(NativeLibrary.Load(SystemLibrary), "_dispatch_main_q");

    public static void Post(Action work) => dispatch_async_f(Queue, GCHandle.ToIntPtr(GCHandle.Alloc(work)), &Execute);

    public override SynchronizationContext CreateCopy() => this;

    public override void Post(SendOrPostCallback d, object? state) => Post(() => d(state));

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Execute(nint context)
    {
        var handle = GCHandle.FromIntPtr(context);
        var work = (Action)handle.Target!;
        handle.Free();
        work();
    }

#pragma warning disable IDE1006 // Name of the library
    [LibraryImport(SystemLibrary)]
    private static partial void dispatch_async_f(nint queue, nint context, delegate* unmanaged[Cdecl]<nint, void> work);
#pragma warning restore IDE1006
}
