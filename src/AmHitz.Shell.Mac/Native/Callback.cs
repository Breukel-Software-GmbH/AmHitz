using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AmHitz.Shell.Mac.Native;

/// <summary>
/// Ways in which macOS calls the program. An object of macOS always belongs to a receiver in .NET. Everything here runs
/// on the main thread.
/// </summary>
internal static unsafe partial class Callback
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";
    private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";

    private static readonly Dictionary<nint, object> Receivers = [];
    private static readonly nint StackBlock = NativeLibrary.GetExport(NativeLibrary.Load(SystemLibrary), "_NSConcreteStackBlock");
    private static readonly BlockDescriptor* Descriptor = CreateDescriptor();

    /// <summary>Creates a class of macOS whose methods are implemented here.</summary>
    /// <param name="methods">Name, signature in the notation of the runtime, and implementation.</param>
    public static nint CreateClass(string name, params ReadOnlySpan<(string Name, string Signature, nint Implementation)> methods)
    {
        var created = objc_allocateClassPair(ObjectiveC.Class("NSObject"), name, 0);
        foreach (var (method, signature, implementation) in methods)
            class_addMethod(created, ObjectiveC.Selector(method), implementation, signature);
        objc_registerClassPair(created);
        return created;
    }

    public static nint CreateObject(nint type, object receiver)
    {
        var created = type.Send("alloc").Send("init");
        Receivers.Add(created, receiver);
        return created;
    }

    public static T Get<T>(nint target) => (T)Receivers[target];

    /// <summary>The object must no longer be registered anywhere.</summary>
    public static void Remove(nint target)
    {
        Receivers.Remove(target);
        target.Send("release");
    }

    /// <summary>Calls a block that macOS has passed. It ignores surplus values.</summary>
    public static void Invoke(nint block, nint value1 = 0, nint value2 = 0) => ((Block*)block)->Function((Block*)block, value1, value2);

    /// <summary>Keeps a block that is answered only after the current call.</summary>
    public static nint Keep(nint block) => _Block_copy(block);

    public static void Release(nint block) => _Block_release(block);

    /// <summary>Waits for an answer that macOS gives through a block.</summary>
    /// <param name="call">Gets the block, which macOS calls exactly once.</param>
    /// <param name="read">Reads the values as long as they are valid.</param>
    public static Task<T> WaitAsync<T>(Action<nint> call, Func<nint, nint, T> read)
    {
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<nint, nint> finish = (value1, value2) => answer.SetResult(read(value1, value2));
        var block = new Block
        {
            Class = StackBlock,
            Function = &Answered,
            Descriptor = Descriptor,
            Target = GCHandle.ToIntPtr(GCHandle.Alloc(finish)),
        };
        call((nint)(&block));
        return answer.Task;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Answered(Block* block, nint value1, nint value2)
    {
        var target = GCHandle.FromIntPtr(block->Target);
        var finish = (Action<nint, nint>)target.Target!;
        target.Free();
        finish(value1, value2);
    }

    private static BlockDescriptor* CreateDescriptor()
    {
        var descriptor = (BlockDescriptor*)NativeMemory.Alloc((nuint)sizeof(BlockDescriptor));
        *descriptor = new BlockDescriptor(0, (nuint)sizeof(Block));
        return descriptor;
    }

    /// <summary>Layout of a block according to Clang; <c>Target</c> is its only value of its own.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        public nint Class;
        public int Flags;
        public int Reserved;
        public delegate* unmanaged[Cdecl]<Block*, nint, nint, void> Function;
        public BlockDescriptor* Descriptor;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BlockDescriptor(nuint Reserved, nuint Size);

#pragma warning disable IDE1006 // Names of the library
    [LibraryImport(Runtime, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_allocateClassPair(nint parent, string name, nuint extra);

    [LibraryImport(Runtime)]
    private static partial void objc_registerClassPair(nint type);

    [LibraryImport(Runtime, StringMarshalling = StringMarshalling.Utf8)]
    private static partial byte class_addMethod(nint type, nint selector, nint implementation, string signature);

    [LibraryImport(SystemLibrary)]
    private static partial nint _Block_copy(nint block);

    [LibraryImport(SystemLibrary)]
    private static partial void _Block_release(nint block);
#pragma warning restore IDE1006
}
