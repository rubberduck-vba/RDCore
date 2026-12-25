using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Native;
using RDCore.External.Windows.Automation;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// The program's own objects handed to a COM server, as MS-VBA hands them: an object of a class module, or the standard library's <c>Collection</c>, is held by
/// the server (<c>s.Add "key", w</c>), is the same object when it comes back (<c>s("key").Value Is w</c>), and is called as itself. In the process, on one
/// apartment, and through an external host, as <c>rdc</c> runs a program.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.2 Object References")]
[SupportedOSPlatform("windows")]
public sealed class SessionObjectTests
{
    private static DirectoryLibrarySource Shipped => new(new System.IO.Abstractions.FileSystem(), ShippedLibrariesTests.Symbols);

    private static readonly (string Name, string Source) Widget = ("Widget", ModuleWorkspace.ClassModule("Widget",
        "Option Explicit",
        "Public Value As Long",
        "Public Function Twice() As Long",
        "    Twice = Value * 2",
        "End Function"));

    private static string Program(params string[] body)
        => ModuleWorkspace.StandardModule("Program", ["Option Explicit", "Public Sub Main()", .. body, "End Sub"]);

    private static async Task<string[]> RunAsync(bool external, params string[] body)
    {
        using var apartment = new ComApartment();
        using var host = external ? ExternalHosts.New() : null;
        var world = host is null ? new ExternalWorld(new ComAutomationServer(apartment), UnavailableNativeLibraryHost.Instance) : ExternalHosts.WorldOf(host);
        return await ModuleWorkspace.RunAsync([Widget], Program(body), new ModuleWorkspace.WorkspaceLibraries([], Shipped, Outside: world));
    }

    // what answers for the objects a test hands a server: it records the calls and the releases, and answers each call with what it is told to.
    private sealed class RecordingHost(Func<SessionObjectCall, object?> answer) : ISessionObjectHost
    {
        public List<SessionObjectCall> Calls { get; } = [];

        public System.Collections.Concurrent.ConcurrentQueue<(string SessionObject, int Crossings)> Releases { get; } = new();

        public object? Invoke(SessionObjectCall call)
        {
            Calls.Add(call);
            return answer(call);
        }

        public void Release(string sessionObject, int crossings) => Releases.Enqueue((sessionObject, crossings));
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIDsOfNames(IntPtr self, ref Guid riid, IntPtr names, int count, int locale, IntPtr identifiers);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Invoke(IntPtr self, int member, ref Guid riid, int locale, ushort flags, ref DispatchParameters parameters, IntPtr result, IntPtr exception, IntPtr argumentError);

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatchParameters
    {
        public IntPtr Arguments;
        public IntPtr NamedArgumentIds;
        public int ArgumentCount;
        public int NamedArgumentCount;
    }

    // calls an object through its IDispatch, as a COM server does: by a name, or by a dispatch identifier when the name is null; DISPATCH_METHOD | PROPERTYGET.
    private static (int Status, object? Result) CallThroughDispatch(object target, string? name, int dispatchId, params object?[] arguments)
    {
        var dispatch = Marshal.GetIDispatchForObject(target);
        try
        {
            var table = Marshal.ReadIntPtr(dispatch);
            var noInterface = Guid.Empty;
            if (name is not null)
            {
                var names = Marshal.AllocCoTaskMem(IntPtr.Size);
                var text = Marshal.StringToCoTaskMemUni(name);
                var identifiers = Marshal.AllocCoTaskMem(sizeof(int));
                Marshal.WriteIntPtr(names, text);
                _ = Marshal.GetDelegateForFunctionPointer<GetIDsOfNames>(Marshal.ReadIntPtr(table, 5 * IntPtr.Size))(dispatch, ref noInterface, names, 1, 0, identifiers);
                dispatchId = Marshal.ReadInt32(identifiers);
                Marshal.FreeCoTaskMem(identifiers);
                Marshal.FreeCoTaskMem(text);
                Marshal.FreeCoTaskMem(names);
            }

            // the arguments are given last first.
            var size = IntPtr.Size == 8 ? 24 : 16;
            var variants = Marshal.AllocCoTaskMem(Math.Max(1, arguments.Length) * size);
            for (var index = 0; index < arguments.Length; index++)
            {
                Marshal.GetNativeVariantForObject(arguments[arguments.Length - 1 - index], variants + (index * size));
            }

            var result = Marshal.AllocCoTaskMem(size);
            Marshal.GetNativeVariantForObject<object?>(null, result);
            var parameters = new DispatchParameters { Arguments = variants, ArgumentCount = arguments.Length };
            var status = Marshal.GetDelegateForFunctionPointer<Invoke>(Marshal.ReadIntPtr(table, 6 * IntPtr.Size))(
                dispatch, dispatchId, ref noInterface, 0, 3, ref parameters, result, IntPtr.Zero, IntPtr.Zero);
            var returned = Marshal.GetObjectForNativeVariant(result);
            Marshal.FreeCoTaskMem(result);
            Marshal.FreeCoTaskMem(variants);
            return (status, returned);
        }
        finally
        {
            _ = Marshal.Release(dispatch);
        }
    }

    // calls an object's default member through its IDispatch with one argument the caller passes by reference, as a VT_DISPATCH (9) or in a VARIANT (12): what
    // its location holds after the call, and how many times what it held before was let go of.
    private static (object? Left, int LetGoOf) PassByReference(object target, object passed, ushort kind)
    {
        var size = IntPtr.Size == 8 ? 24 : 16;
        var dispatch = Marshal.GetIDispatchForObject(target);
        var reference = Marshal.GetIDispatchForObject(passed);
        var held = Marshal.AddRef(reference);
        var location = Marshal.AllocCoTaskMem(size);
        var argument = Marshal.AllocCoTaskMem(size);
        try
        {
            for (var offset = 0; offset < size; offset += sizeof(int))
            {
                Marshal.WriteInt32(location, offset, 0);
                Marshal.WriteInt32(argument, offset, 0);
            }

            var valueAt = kind == 12 ? 8 : 0;
            if (kind == 12)
            {
                Marshal.WriteInt16(location, 9);
            }

            Marshal.WriteIntPtr(location, valueAt, reference);
            Marshal.WriteInt16(argument, (short)(0x4000 | kind));
            Marshal.WriteIntPtr(argument, 8, location);

            var noInterface = Guid.Empty;
            var parameters = new DispatchParameters { Arguments = argument, ArgumentCount = 1 };
            var status = Marshal.GetDelegateForFunctionPointer<Invoke>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(dispatch), 6 * IntPtr.Size))(
                dispatch, 0, ref noInterface, 0, 1, ref parameters, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Assert.AreEqual(0, status);

            var left = Marshal.ReadIntPtr(location, valueAt);
            var found = left == IntPtr.Zero ? null : Marshal.GetObjectForIUnknown(left);
            if (left != IntPtr.Zero)
            {
                _ = Marshal.Release(left);
            }

            return (found, held - 1 - Marshal.Release(reference));
        }
        finally
        {
            Marshal.FreeCoTaskMem(argument);
            Marshal.FreeCoTaskMem(location);
            _ = Marshal.Release(dispatch);
        }
    }

    // an object of the program's a server passes it by reference, and is left where it was: the server is not handed it again, and the session is told of the
    // one time it was.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AnObjectAServerPassesByReference_LeftWhereItWas_IsHandedOverOnce()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        RecordingHost? host = null;
        host = new RecordingHost(call =>
        {
            call.Arguments[0] = new SessionObjectReference("object-1", host!);
            return null;
        });

        HoldAndPass(server, host);
        for (var attempt = 0; attempt < 20 && host.Releases.IsEmpty; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        CollectionAssert.AreEqual(new[] { ("object-1", 1) }, host.Releases.ToArray());
    }

    // what the session leaves in an object argument the server passed by reference is what the server finds there: another object, or Nothing, whether the
    // server's location is an interface pointer or a VARIANT. What it held is let go of, once.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow((ushort)9, true)]
    [DataRow((ushort)9, false)]
    [DataRow((ushort)12, true)]
    [DataRow((ushort)12, false)]
    public void WhatTheSessionLeavesInAnObjectArgumentPassedByReference_IsWhatTheServerFinds(ushort kind, bool another)
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        RecordingHost? host = null;
        host = new RecordingHost(call =>
        {
            call.Arguments[0] = another ? new SessionObjectReference("object-2", host!) : new DispatchWrapper(null);
            return null;
        });
        var dictionary = server.CreateObject("Scripting.Dictionary");
        _ = server.Invoke(dictionary, "Add", AutomationInvocation.Method, ["k", new SessionObjectReference("object-1", host)], [false, false], CultureInfo.InvariantCulture);
        var standIn = server.Invoke(dictionary, "Item", AutomationInvocation.Get, ["k"], [false], CultureInfo.InvariantCulture)!;

        var (left, letGoOf) = PassByReference(standIn, standIn, kind);

        Assert.AreEqual(another ? "object-2" : null, (left as ISessionObjectStandIn)?.SessionObject);
        Assert.AreEqual(1, letGoOf, "what the location held is let go of once");
        _ = server.Invoke(dictionary, "RemoveAll", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);
        server.Release(dictionary);
    }

    [DllImport("oleaut32.dll")]
    private static extern IntPtr SafeArrayCreateVector(ushort kind, int lowerBound, uint count);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayPutElement(IntPtr array, in int index, IntPtr element);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayDestroy(IntPtr array);

    // an array of objects a server passes by reference, given back with the objects it has, is not written: the server's stays the array of objects it is,
    // where one written would be an array of Variants. The session gives an array of objects back as one of anything, an external host as one of wrappers.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow(false, DisplayName = "as the session gives it")]
    [DataRow(true, DisplayName = "as an external host gives it")]
    public void AnArrayOfObjectsAServerPassesByReference_LeftWithItsObjects_IsNotWritten(bool wrapped)
    {
        const ushort Dispatch = 9;
        const int ArrayOfObjects = 0x2000 | Dispatch;
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        RecordingHost? host = null;
        host = new RecordingHost(call =>
        {
            var own = new SessionObjectReference("object-1", host!);
            call.Arguments[0] = wrapped
                ? new[] { new UnknownWrapper(null), new UnknownWrapper(own) }
                : new object?[] { new DispatchWrapper(null), own };
            return null;
        });
        var dictionary = server.CreateObject("Scripting.Dictionary");
        _ = server.Invoke(dictionary, "Add", AutomationInvocation.Method, ["k", new SessionObjectReference("object-1", host)], [false, false], CultureInfo.InvariantCulture);
        var standIn = server.Invoke(dictionary, "Item", AutomationInvocation.Get, ["k"], [false], CultureInfo.InvariantCulture)!;

        var target = Marshal.GetIDispatchForObject(standIn);
        var array = SafeArrayCreateVector(Dispatch, 0, 2);
        var location = Marshal.AllocCoTaskMem(24);
        var argument = Marshal.AllocCoTaskMem(24);
        try
        {
            Assert.AreEqual(0, SafeArrayPutElement(array, 1, target));
            Marshal.Copy(new byte[24], 0, location, 24);
            Marshal.Copy(new byte[24], 0, argument, 24);
            Marshal.WriteInt16(location, ArrayOfObjects);
            Marshal.WriteIntPtr(location, 8, array);
            Marshal.WriteInt16(argument, 0x4000 | 12);
            Marshal.WriteIntPtr(argument, 8, location);

            var noInterface = Guid.Empty;
            var parameters = new DispatchParameters { Arguments = argument, ArgumentCount = 1 };
            var status = Marshal.GetDelegateForFunctionPointer<Invoke>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(target), 6 * IntPtr.Size))(
                target, 0, ref noInterface, 0, 1, ref parameters, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            Assert.AreEqual(0, status);
            Assert.HasCount(1, host.Calls);
            Assert.AreEqual(ArrayOfObjects, (int)(ushort)Marshal.ReadInt16(location));
            Assert.AreEqual(array, Marshal.ReadIntPtr(location, 8));
        }
        finally
        {
            // an array the test's server was given in place of its own has let go of that one.
            if (Marshal.ReadIntPtr(location, 8) == array)
            {
                _ = SafeArrayDestroy(array);
            }

            Marshal.FreeCoTaskMem(argument);
            Marshal.FreeCoTaskMem(location);
            _ = Marshal.Release(target);
        }

        _ = server.Invoke(dictionary, "RemoveAll", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);
        server.Release(dictionary);
    }

    // a frame of its own, as HoldAndCall's is. The call is kept by the host, which would keep the stand-in it was given.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void HoldAndPass(ComAutomationServer server, RecordingHost host)
    {
        var dictionary = server.CreateObject("Scripting.Dictionary");
        _ = server.Invoke(dictionary, "Add", AutomationInvocation.Method, ["k", new SessionObjectReference("object-1", host)], [false, false], CultureInfo.InvariantCulture);
        var standIn = server.Invoke(dictionary, "Item", AutomationInvocation.Get, ["k"], [false], CultureInfo.InvariantCulture)!;

        Assert.AreSame(standIn, PassByReference(standIn, standIn, 9).Left);

        host.Calls.Clear();
        _ = server.Invoke(dictionary, "RemoveAll", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);
        server.Release(dictionary);
    }

    // the stand-in a server holds answers its IDispatch by calling the session: by the name the server asked for, by the default member's 0; and tells the session
    // when nothing holds it any more, with the crossings it was made or found for.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void TheStandInAServerHolds_IsCalledThroughItsDispatch_AndLetGoOf()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var host = new RecordingHost(call => call.Name is "Twice" ? (int)call.Arguments[0]! * 2 : "default");

        HoldAndCall(server, host);
        for (var attempt = 0; attempt < 20 && host.Releases.IsEmpty; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        CollectionAssert.AreEqual(new[] { ("object-1", 2) }, host.Releases.ToArray());
    }

    // a server calls the program's object on a thread of its own, which the apartment waits for only when the server was called.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ACallAServerMakesToTheProgramsObject_SaysWhetherTheApartmentWaitsForIt()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var seen = new List<(bool IsHere, bool IsWaitedFor)>();
        var host = new RecordingHost(_ =>
        {
            seen.Add((EventThread.IsHere, EventThread.IsWaitedFor));
            return null;
        });
        var dictionary = server.CreateObject("Scripting.Dictionary");
        _ = server.Invoke(dictionary, "Add", AutomationInvocation.Method, ["k", new SessionObjectReference("object-1", host)], [false, false], CultureInfo.InvariantCulture);
        var standIn = server.Invoke(dictionary, "Item", AutomationInvocation.Get, ["k"], [false], CultureInfo.InvariantCulture)!;
        void Call()
        {
            var calling = new Thread(() =>
            {
                _ = CallThroughDispatch(standIn, null, 0);
                seen.Add((EventThread.IsHere, EventThread.IsWaitedFor));
            }) { IsBackground = true };
            calling.Start();
            calling.Join();
        }

        Call();
        _ = apartment.Invoke(() => apartment.Counted(() =>
        {
            Call();
            return true;
        }));

        CollectionAssert.AreEqual(new[] { (true, false), (false, false), (true, true), (false, false) }, seen);
        server.Release(dictionary);
    }

    // a frame of its own, so that nothing of the test's holds the stand-in once the dictionary lets go of it.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void HoldAndCall(ComAutomationServer server, RecordingHost host)
    {
        var dictionary = server.CreateObject("Scripting.Dictionary");
        _ = server.Invoke(dictionary, "Add", AutomationInvocation.Method, ["k", new SessionObjectReference("object-1", host)], [false, false], CultureInfo.InvariantCulture);
        _ = server.Invoke(dictionary, "Add", AutomationInvocation.Method, ["again", new SessionObjectReference("object-1", host)], [false, false], CultureInfo.InvariantCulture);
        var standIn = server.Invoke(dictionary, "Item", AutomationInvocation.Get, ["k"], [false], CultureInfo.InvariantCulture);

        Assert.IsInstanceOfType<ISessionObjectStandIn>(standIn);
        Assert.AreEqual("object-1", ((ISessionObjectStandIn)standIn!).SessionObject);
        Assert.AreSame(standIn, server.Invoke(dictionary, "Item", AutomationInvocation.Get, ["again"], [false], CultureInfo.InvariantCulture), "one object, one stand-in");
        Assert.AreEqual((0, (object?)42), CallThroughDispatch(standIn!, "Twice", 0, 21));
        Assert.AreEqual((0, (object?)"default"), CallThroughDispatch(standIn!, null, 0));
        Assert.AreEqual("Twice", host.Calls[0].Name);
        Assert.IsNull(host.Calls[1].Name, "the default member is called by its identifier");
        Assert.AreEqual(0, host.Calls[1].DispatchId);

        _ = server.Invoke(dictionary, "RemoveAll", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);
        server.Release(dictionary);
    }

    // a server that calls the program with an Error passes VT_ERROR, which the runtime's own conversion makes a number - the same as a Long: the session is given
    // what it is, the HRESULT whole. An argument the server left out is VT_ERROR too, DISP_E_PARAMNOTFOUND, and is an argument left out.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AnErrorAServerPassesTheProgram_IsAnError_AndAnArgumentLeftOut_IsLeftOut()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var host = new RecordingHost(_ => null);

        var dictionary = server.CreateObject("Scripting.Dictionary");
        _ = server.Invoke(dictionary, "Add", AutomationInvocation.Method, ["k", new SessionObjectReference("object-1", host)], [false, false], CultureInfo.InvariantCulture);
        var standIn = server.Invoke(dictionary, "Item", AutomationInvocation.Get, ["k"], [false], CultureInfo.InvariantCulture);
        Assert.AreEqual(0, CallThroughDispatch(standIn!, "Take", 0, new ErrorWrapper(unchecked((int)0x800A07D7)), System.Reflection.Missing.Value, 5).Status);
        _ = server.Invoke(dictionary, "RemoveAll", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);
        server.Release(dictionary);

        var arguments = host.Calls.Single().Arguments;
        Assert.AreEqual(unchecked((int)0x800A07D7), Assert.IsInstanceOfType<ErrorWrapper>(arguments[0]).ErrorCode);
        Assert.AreSame(System.Reflection.Missing.Value, arguments[1]);
        Assert.AreEqual(5, arguments[2]);
    }

    // the runtime's own conversion makes a decimal of a Currency, the same as of a Decimal, and a number of an Error: alone, or in an array of Variants.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ACurrencyAServerPassesTheProgram_IsACurrency_AloneAndInAnArray()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var host = new RecordingHost(_ => null);

        // CS0618: a Currency is a CurrencyWrapper, as the automation servers' values have one.
#pragma warning disable CS0618
        var dictionary = server.CreateObject("Scripting.Dictionary");
        _ = server.Invoke(dictionary, "Add", AutomationInvocation.Method, ["k", new SessionObjectReference("object-1", host)], [false, false], CultureInfo.InvariantCulture);
        var standIn = server.Invoke(dictionary, "Item", AutomationInvocation.Get, ["k"], [false], CultureInfo.InvariantCulture);
        var array = new object[] { new CurrencyWrapper(12.5m), 12.5m, new ErrorWrapper(unchecked((int)0x800A07D7)) };
        Assert.AreEqual(0, CallThroughDispatch(standIn!, "Take", 0, new CurrencyWrapper(12.5m), 12.5m, array).Status);
        _ = server.Invoke(dictionary, "RemoveAll", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);
        server.Release(dictionary);

        var arguments = host.Calls.Single().Arguments;
        Assert.AreEqual(12.5m, Assert.IsInstanceOfType<CurrencyWrapper>(arguments[0]).WrappedObject);
        Assert.AreEqual(12.5m, arguments[1]);
        var elements = Assert.IsInstanceOfType<object?[]>(arguments[2]);
        Assert.AreEqual(12.5m, Assert.IsInstanceOfType<CurrencyWrapper>(elements[0]).WrappedObject);
        Assert.AreEqual(12.5m, elements[1]);
        Assert.AreEqual(unchecked((int)0x800A07D7), Assert.IsInstanceOfType<ErrorWrapper>(elements[2]).ErrorCode);
#pragma warning restore CS0618
    }

    // a server that holds what it is given and gives it back: WMI's named values, which every Windows machine has. The Scripting library's Dictionary is the
    // platform's own, which no server holds.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public Task AnObjectOfTheProgram_HeldByAServer_IsItselfWhenItComesBack() => AnObjectOfTheProgram_HeldByAServer_IsItselfWhenItComesBackAsync(false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    public Task AnObjectOfTheProgram_HeldByAServer_IsItselfWhenItComesBack_ThroughAnExternalHost() => AnObjectOfTheProgram_HeldByAServer_IsItselfWhenItComesBackAsync(true);

    private async Task AnObjectOfTheProgram_HeldByAServer_IsItselfWhenItComesBackAsync(bool external)
    {
        var printed = await RunAsync(external,
            "Dim s As Object",
            "Set s = CreateObject(\"WbemScripting.SWbemNamedValueSet\")",
            "Dim w As New Widget",
            "w.Value = 21",
            "s.Add \"w\", w",
            "Debug.Print TypeName(s(\"w\").Value)",
            "Debug.Print s(\"w\").Value Is w",
            "Debug.Print s(\"w\").Value.Twice",
            "s(\"w\").Value.Value = 5",
            "Debug.Print w.Value",
            "Dim c As New Collection",
            "c.Add \"one\"",
            "s.Add \"c\", c",
            "Debug.Print s(\"c\").Value.Count",
            "Debug.Print s(\"c\").Value.Item(1)");

        CollectionAssert.AreEqual(new[] { "Widget", "True", "42", "5", "1", "one" }, printed, string.Join(" | ", printed));
    }
}
