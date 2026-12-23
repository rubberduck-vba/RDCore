using RDCore.External.Windows.Automation;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// An object of an automation server that says which calls reached it: its <c>IDispatch</c>, reached from another apartment through COM's own proxy, as an object
/// of a server in another process is. It is not registered, and starts nothing.
/// </summary>
/// <param name="calls">Where the calls are said, by this object and by the ones it gives.</param>
/// <param name="members">The members, by the dispatch identifier each has in this object: what calling one gives, for its arguments, first to last.</param>
/// <param name="describes">The interface its type information says it is of.</param>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[SupportedOSPlatform("windows")]
internal sealed class CountedServerObject(
    ConcurrentQueue<string> calls, IReadOnlyDictionary<int, (string Name, Func<object?[], object?> Call)> members, Guid describes)
    : CountedServerObject.IDispatchTable, ICustomQueryInterface
{
    private const int NotImplemented = unchecked((int)0x80004001);
    private const int UnknownName = unchecked((int)0x80020006);
    private const int MemberNotFound = unchecked((int)0x80020003);

    private static readonly Guid Dispatch = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid Marshalling = new("00000003-0000-0000-C000-000000000046");

    /// <summary>
    /// The object as a program on <paramref name="apartment"/> has it: a proxy, each call of which crosses to this one.
    /// </summary>
    /// <param name="apartment">The apartment the proxy is made on.</param>
    public object SeenFrom(ComApartment apartment)
    {
        var dispatch = DispatchOf(this);
        var identifier = Dispatch;
        try
        {
            Marshal.ThrowExceptionForHR(CoMarshalInterThreadInterfaceInStream(ref identifier, dispatch, out var stream));
            return apartment.Invoke(() =>
            {
                Marshal.ThrowExceptionForHR(CoGetInterfaceAndReleaseStream(stream, ref identifier, out var proxy));
                try
                {
                    return Marshal.GetObjectForIUnknown(proxy);
                }
                finally
                {
                    _ = Marshal.Release(proxy);
                }
            })!;
        }
        finally
        {
            _ = Marshal.Release(dispatch);
        }
    }

    private static IntPtr DispatchOf(CountedServerObject target)
        => Marshal.GetComInterfaceForObject(target, typeof(IDispatchTable), CustomQueryInterfaceMode.Ignore);

    // the runtime's own marshalling of a managed object hands it to another apartment as it is: without it, COM makes a proxy.
    CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out IntPtr interfacePointer)
    {
        interfacePointer = IntPtr.Zero;
        if (iid == Dispatch)
        {
            interfacePointer = DispatchOf(this);
            return CustomQueryInterfaceResult.Handled;
        }

        if (iid == Marshalling)
        {
            return CustomQueryInterfaceResult.Failed;
        }

        calls.Enqueue($"QueryInterface {iid}");
        return CustomQueryInterfaceResult.NotHandled;
    }

    int IDispatchTable.GetTypeInfoCount(out int count)
    {
        calls.Enqueue("GetTypeInfoCount");
        count = 1;
        return 0;
    }

    int IDispatchTable.GetTypeInfo(int index, int locale, out IntPtr typeInfo)
    {
        calls.Enqueue("GetTypeInfo");
        typeInfo = Marshal.GetComInterfaceForObject<TypeInformation, ITypeInfo>(new TypeInformation(calls, describes));
        return 0;
    }

    int IDispatchTable.GetIDsOfNames(ref Guid identifier, IntPtr names, int count, int locale, IntPtr identifiers)
    {
        var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names));
        calls.Enqueue($"GetIDsOfNames {name}");
        var found = members.Where(member => string.Equals(member.Value.Name, name, StringComparison.OrdinalIgnoreCase)).Select(member => (int?)member.Key).FirstOrDefault();
        Marshal.WriteInt32(identifiers, found ?? -1);
        return found is null ? UnknownName : 0;
    }

    int IDispatchTable.Invoke(
        int member, ref Guid identifier, int locale, ushort flags, ref DispatchParameters parameters, IntPtr result, IntPtr exception, IntPtr argumentError)
    {
        if (!members.TryGetValue(member, out var called))
        {
            calls.Enqueue($"Invoke {member}");
            return MemberNotFound;
        }

        calls.Enqueue($"Invoke {called.Name}");
        var size = IntPtr.Size == 8 ? 24 : 16;
        var arguments = new object?[parameters.ArgumentCount];
        for (var index = 0; index < arguments.Length; index++)
        {
            // the arguments are in the order they are written in, last first.
            arguments[arguments.Length - 1 - index] = Marshal.GetObjectForNativeVariant(parameters.Arguments + (index * size));
        }

        var returned = called.Call(arguments);
        if (result == IntPtr.Zero)
        {
            return 0;
        }

        if (returned is CountedServerObject given)
        {
            Marshal.WriteInt16(result, 9); // VT_DISPATCH
            Marshal.WriteIntPtr(result, 8, DispatchOf(given));
        }
        else
        {
            Marshal.GetNativeVariantForObject(returned, result);
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DispatchParameters
    {
        public IntPtr Arguments;
        public IntPtr NamedArgumentIds;
        public int ArgumentCount;
        public int NamedArgumentCount;
    }

    [ComImport]
    [Guid("00020400-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDispatchTable
    {
        [PreserveSig]
        int GetTypeInfoCount(out int count);

        [PreserveSig]
        int GetTypeInfo(int index, int locale, out IntPtr typeInfo);

        [PreserveSig]
        int GetIDsOfNames(ref Guid identifier, IntPtr names, int count, int locale, IntPtr identifiers);

        [PreserveSig]
        int Invoke(int member, ref Guid identifier, int locale, ushort flags, ref DispatchParameters parameters, IntPtr result, IntPtr exception, IntPtr argumentError);
    }

    [DllImport("ole32.dll")]
    private static extern int CoMarshalInterThreadInterfaceInStream(ref Guid identifier, IntPtr unknown, out IntPtr stream);

    [DllImport("ole32.dll")]
    private static extern int CoGetInterfaceAndReleaseStream(IntPtr stream, ref Guid identifier, out IntPtr unknown);

    // the type information of an object: the interface it is of, and nothing else.
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class TypeInformation(ConcurrentQueue<string> calls, Guid describes) : ITypeInfo, ICustomQueryInterface
    {
        CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out IntPtr interfacePointer)
        {
            interfacePointer = IntPtr.Zero;
            return iid == Marshalling ? CustomQueryInterfaceResult.Failed : CustomQueryInterfaceResult.NotHandled;
        }

        public void GetTypeAttr(out IntPtr attributes)
        {
            calls.Enqueue("GetTypeAttr");
            attributes = Marshal.AllocCoTaskMem(Marshal.SizeOf<TYPEATTR>());
            Marshal.StructureToPtr(new TYPEATTR { guid = describes, typekind = TYPEKIND.TKIND_DISPATCH }, attributes, fDeleteOld: false);
        }

        public void ReleaseTypeAttr(IntPtr attributes) => Marshal.FreeCoTaskMem(attributes);

        public void AddressOfMember(int member, INVOKEKIND kind, out IntPtr address) => throw new NotImplementedException();

        public void CreateInstance(object? outer, ref Guid identifier, out object created) => throw new NotImplementedException();

        public void GetContainingTypeLib(out ITypeLib library, out int index) => throw new NotImplementedException();

        public void GetDllEntry(int member, INVOKEKIND kind, IntPtr library, IntPtr name, IntPtr ordinal) => throw new NotImplementedException();

        public void GetDocumentation(int index, out string name, out string text, out int context, out string file) => throw new NotImplementedException();

        public void GetFuncDesc(int index, out IntPtr description) => throw new NotImplementedException();

        public void GetIDsOfNames(string[] names, int count, int[] identifiers) => throw new NotImplementedException();

        public void GetImplTypeFlags(int index, out IMPLTYPEFLAGS flags) => throw new NotImplementedException();

        public void GetMops(int member, out string? mops) => throw new NotImplementedException();

        public void GetNames(int member, string[] names, int most, out int count) => throw new NotImplementedException();

        public void GetRefTypeInfo(int reference, out ITypeInfo information) => throw new NotImplementedException();

        public void GetRefTypeOfImplType(int index, out int reference) => throw new NotImplementedException();

        public void GetTypeComp(out ITypeComp comparer) => throw new NotImplementedException();

        public void GetVarDesc(int index, out IntPtr description) => throw new NotImplementedException();

        public void Invoke(object instance, int member, short flags, ref DISPPARAMS parameters, IntPtr result, IntPtr exception, out int argument)
            => throw new NotImplementedException();

        public void ReleaseFuncDesc(IntPtr description) => throw new NotImplementedException();

        public void ReleaseVarDesc(IntPtr description) => throw new NotImplementedException();
    }
}
