using RDCore.External.Native;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.Memory;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Runtime.InteropServices;
using System.Text;

namespace RDCore.Runtime.Compiled;

// a call of a procedure declared with Declare, made by compiled code in the process that runs the program (ProcedureAnalysis.Declares.cs): each argument
// as the word DeclaredProcedureProvider describes it as, what the function left in a copy given back as the interpreter gives it back, and
// Err.LastDllError recorded after the call.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// Readies the call numbered <paramref name="native"/> of the body (<see cref="CompiledBody.Natives"/>) to be made: its function, found at its first call
    /// in the session as the interpreter's first call of it would find it, in the process that runs the program where the session's trusted libraries run
    /// there (<c>DeclaredProcedureProvider</c>); and nothing of a call before it given to this one.
    /// </summary>
    /// <param name="native">The number of the call among the body's.</param>
    /// <returns>
    /// Whether compiled code makes the call. When not (the session's trusted libraries run in the external host, or the host has no such function), the
    /// interpreter runs the instruction, and makes the call as it always does, raising what it raises.
    /// </returns>
    public bool BindNative(int native)
    {
        var sites = _body.NativeSites;
        if (sites[native] is not { } site || !ReferenceEquals(site.Session, _session))
        {
            site = NativeSite.Bind(_session, _executor, _body.Natives[native]);
            sites[native] = site;
        }

        site.Begin();
        return site.Function is not null;
    }

    /// <summary>
    /// Gives the call numbered <paramref name="native"/> its argument at <paramref name="index"/>, a number passed by value: the payload, of
    /// <paramref name="kind"/>, as the native type it is passed as.
    /// </summary>
    /// <param name="native">The number of the call among the body's.</param>
    /// <param name="index">The argument's position, from 0.</param>
    /// <param name="kind">The kind of the payload.</param>
    /// <param name="integral">The payload, when <paramref name="kind"/> is integral.</param>
    /// <param name="floating">The payload, when <paramref name="kind"/> is floating-point.</param>
    public void SetNativeArgument(int native, int index, ScalarKind kind, long integral, double floating)
        => _body.NativeSites[native]!.Words[index] = NativeSite.WordOf(kind, integral, floating);

    /// <summary>
    /// Gives the call numbered <paramref name="native"/> its argument at <paramref name="index"/>, a number passed by reference: the address of a copy of
    /// the payload, as the native type it is passed as, which the function may write (<see cref="NativeWritten"/>).
    /// </summary>
    /// <param name="native">The number of the call among the body's.</param>
    /// <param name="index">The argument's position, from 0.</param>
    /// <param name="kind">The kind of the payload.</param>
    /// <param name="integral">The payload, when <paramref name="kind"/> is integral.</param>
    /// <param name="floating">The payload, when <paramref name="kind"/> is floating-point.</param>
    public void SetNativeCell(int native, int index, ScalarKind kind, long integral, double floating)
        => _body.NativeSites[native]!.SetCell(index, NativeSite.WordOf(kind, integral, floating));

    /// <summary>
    /// Gives the call numbered <paramref name="native"/> its argument at <paramref name="index"/>, the <c>String</c> variable whose cell is
    /// <paramref name="cell"/> passed by value: the address of an ANSI copy of its text, in the session's code page, which the function may write into, and
    /// which the variable is given back once the function returned (<c>vbNullString</c> is a null pointer, and is given nothing back).
    /// </summary>
    /// <param name="native">The number of the call among the body's.</param>
    /// <param name="index">The argument's position, from 0.</param>
    /// <param name="cell">The cell of the String variable.</param>
    /// <returns>Whether the cell holds a text compiled code reads: when not, the interpreter runs the instruction, nothing called yet.</returns>
    public bool SetNativeText(int native, int index, object? cell) => _body.NativeSites[native]!.SetText(index, cell);

    /// <summary>
    /// Gives the call numbered <paramref name="native"/> its argument at <paramref name="index"/>, the element at <paramref name="flat"/> of
    /// <paramref name="array"/> passed by reference (<see cref="ArrayOperations.ScalarElement"/> found it): its address in a copy of every element of the
    /// array, which the function may read and write past it, and which the array is given back whole once the function returned. Two elements of one array
    /// given to one call are in one copy.
    /// </summary>
    /// <param name="native">The number of the call among the body's.</param>
    /// <param name="index">The argument's position, from 0.</param>
    /// <param name="array">The array, which holds its elements as bytes.</param>
    /// <param name="flat">The element's flat index.</param>
    /// <returns>Whether the elements were copied: when not, the interpreter runs the instruction, nothing called yet.</returns>
    public bool SetNativeElement(int native, int index, object array, int flat) => _body.NativeSites[native]!.SetElement(index, (VBArrayValue)array, flat);

    /// <summary>
    /// Makes the call numbered <paramref name="native"/>, given its arguments: <c>Err.LastDllError</c> is the system error code the function left, and what
    /// it left in the copy of a <c>String</c> or of an array's elements is the variable's, as the interpreter gives it back. In address mode, native code sees
    /// what the session holds where it was given addresses, and the session what native code wrote there (<see cref="SessionStorage.SyncBeforeNative"/>).
    /// </summary>
    /// <param name="native">The number of the call among the body's.</param>
    /// <param name="integral">What the function returned, of the kind it is declared to return, when that is integral.</param>
    /// <param name="floating">What the function returned, when that is floating-point.</param>
    public void CallNative(int native, out long integral, out double floating)
    {
        var sites = _body.NativeSites;
        var site = sites[native]!;

        // the function may run code of the program that makes this very call again: it is given another site, and this one is back once the function returned.
        sites[native] = site.Nested;
        site.Images?.SyncBeforeNative();
        long returned;
        int lastError;
        try
        {
            returned = site.Function!.Call(ref MemoryMarshal.GetArrayDataReference(site.Words), out lastError);
        }
        finally
        {
            site.Images?.SyncAfterNative();
        }

        site.Nested = sites[native];
        sites[native] = site;

        _session.Errors.RecordDllError(lastError);
        site.GiveBack();
        _body.CountNativeCall();
        (integral, floating) = (0, 0);
        if (site.Call.Result is not { } kind)
        {
            return;
        }

        // what a function returns comes back widened to a word: a float or a double as the bits of the double it is.
        if (ScalarKinds.IsIntegral(kind))
        {
            NativeSite.Decode(kind, returned, out integral, out floating);
        }
        else
        {
            floating = BitConverter.Int64BitsToDouble(returned);
        }
    }

    /// <summary>
    /// What the function the call numbered <paramref name="native"/> made left in the copy of its argument at <paramref name="index"/>, a number passed by
    /// reference (<see cref="SetNativeCell"/>), as a payload of <paramref name="kind"/>: a <c>Boolean</c> is <c>True</c> for anything but 0.
    /// </summary>
    /// <param name="native">The number of the call among the body's.</param>
    /// <param name="index">The argument's position, from 0.</param>
    /// <param name="kind">The kind of the variable.</param>
    /// <param name="integral">The payload, when <paramref name="kind"/> is integral.</param>
    /// <param name="floating">The payload, when <paramref name="kind"/> is floating-point.</param>
    public void NativeWritten(int native, int index, ScalarKind kind, out long integral, out double floating)
    {
        var site = _body.NativeSites[native]!;
        NativeSite.Decode(kind, site.Words[site.Words.Length / 2 + index], out integral, out floating);
    }
}

// a call of a Declare as a session found it (CompiledActivation.BindNative): the function, or none when the interpreter makes the calls; and what a call is
// given in, each argument a word, then the copy of each number passed by reference (Words), and the ANSI copy of each String and the copy of each array's
// elements, made again only when what they copy changes. The words and the copies are pinned, so that the function is given their addresses.
internal sealed class NativeSite
{
    private readonly Encoding _ansi;
    private readonly TextCopy?[] _texts;
    private readonly ElementCopy?[] _elements;

    private NativeSite(IRuntimeSession session, CompiledNativeCall call, NativeFunction? function)
    {
        (Session, Call, Function) = (session, call, function);
        Words = GC.AllocateArray<long>(Math.Max(2 * call.Takes.Length, 1), pinned: true);
        Images = session.Storage is SessionStorage { GivesProcessAddresses: true } addressed ? addressed : null;
        _texts = new TextCopy?[call.Takes.Length];
        _elements = new ElementCopy?[call.Takes.Length];
        _ansi = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(session.Environment.AnsiCodePage) ?? Encoding.Latin1;
    }

    public IRuntimeSession Session { get; }

    public CompiledNativeCall Call { get; }

    public NativeFunction? Function { get; }

    // the session's storage in address mode, whose images native code reads and writes; none outside it. A session that enters address mode compiles its
    // procedures again (ProcedureCompiler.Compile), so a site is of one mode.
    public SessionStorage? Images { get; }

    public long[] Words { get; }

    // what a call of the same instruction made while this one's function ran was given in (a callback's, a message pump's): kept for the next such call, so
    // that a loop of them makes one. None until there is one.
    public NativeSite? Nested { get; set; }

    // the function a call of the Declare makes in the process that runs the program, found as the interpreter's call finds where to make it: through the
    // pipeline, which no interceptor but the policy sees and the policy lets through (ExternalCallPipeline.InProcessDeclaresOf), in the process the session's
    // trusted libraries run in (DeclaredProcedureProvider.TryBindInProcess).
    public static NativeSite Bind(IRuntimeSession session, ProcedureExecutor executor, CompiledNativeCall call)
    {
        var function = executor.Expressions.Bindings is RuntimeCallableBindingFactory { External: ExternalCallPipeline pipeline }
            && pipeline.InProcessDeclaresOf(call.Procedure) is { } declared
                ? declared.TryBindInProcess(new ExternalCallRequest(call.Procedure, [], call.Site), call.Returns, [.. call.Takes])
                : null;
        return new NativeSite(session, call, function);
    }

    // a payload of the kind as the word of the native type it is passed as: an integer as itself, whose low bytes are the narrower types; a Single as its
    // bits; a Double or a Date as its bits.
    public static long WordOf(ScalarKind kind, long integral, double floating) => kind switch
    {
        ScalarKind.Single => (uint)BitConverter.SingleToInt32Bits((float)floating),
        ScalarKind.Double or ScalarKind.Date => BitConverter.DoubleToInt64Bits(floating),
        _ => integral,
    };

    // the integer a function returned, or the word of the copy of a number it left, as a payload of the kind: the low bytes of a narrower integer, as the
    // type it is (NativeValues.Typed), a Boolean True for anything but 0; a Single and a Double in the copy as their bits.
    public static void Decode(ScalarKind kind, long word, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        switch (kind)
        {
            case ScalarKind.Single:
                floating = BitConverter.Int32BitsToSingle((int)word);
                break;
            case ScalarKind.Double or ScalarKind.Date:
                floating = BitConverter.Int64BitsToDouble(word);
                break;
            case ScalarKind.Byte:
                integral = (byte)word;
                break;
            case ScalarKind.Integer:
                integral = (short)word;
                break;
            case ScalarKind.Boolean:
                integral = (short)word != 0 ? -1 : 0;
                break;
            case ScalarKind.Long:
                integral = (int)word;
                break;
            default:
                integral = word;
                break;
        }
    }

    // what a call before this one was given is no longer anything's: a call that declined after its first arguments gave back nothing.
    public void Begin()
    {
        for (var index = 0; index < _texts.Length; index++)
        {
            if (_texts[index] is { } text)
            {
                text.Cell = null;
            }

            if (_elements[index] is { } elements)
            {
                elements.Array = null;
            }
        }
    }

    // the argument at index: the address of its copy, which holds word.
    public void SetCell(int index, long word)
    {
        var cell = (Words.Length / 2) + index;
        Words[cell] = word;
        Words[index] = (long)Marshal.UnsafeAddrOfPinnedArrayElement(Words, cell);
    }

    public bool SetText(int index, object? cell)
    {
        if (!StringOperations.TryRead(cell, out var text))
        {
            return false;
        }

        // vbNullString is "a string whose value is zero" to the function: a null pointer, which nothing is given back of.
        if (text is null)
        {
            Words[index] = 0;
            return true;
        }

        var copy = _texts[index] ??= new TextCopy();
        copy.Take(text, _ansi);
        copy.Cell = cell;
        Words[index] = (long)Marshal.UnsafeAddrOfPinnedArrayElement(copy.Buffer, 0);
        return true;
    }

    public bool SetElement(int index, VBArrayValue array, int flat)
    {
        if (ArrayOperations.BytesKindOf(array) is not { } kind)
        {
            return false;
        }

        var width = RecordShape.WidthOf(ScalarKinds.EncodingOf(kind));

        // an element of an array an argument before it gave is in that argument's copy, which is given back once, as the interpreter shares one block.
        for (var other = 0; other < index; other++)
        {
            if (_elements[other] is { Array: { } given } earlier && ReferenceEquals(given, array))
            {
                Words[index] = (long)Marshal.UnsafeAddrOfPinnedArrayElement(earlier.Buffer, flat * width);
                return true;
            }
        }

        var copy = _elements[index] ??= new ElementCopy();
        if (!copy.Take(array, array.Length * width, kind))
        {
            return false;
        }

        Words[index] = (long)Marshal.UnsafeAddrOfPinnedArrayElement(copy.Buffer, flat * width);
        return true;
    }

    // what the function left in each copy is its variable's: a String's text, an array's elements, in the order of the arguments.
    public void GiveBack()
    {
        for (var index = 0; index < _texts.Length; index++)
        {
            if (_texts[index] is { Cell: { } cell } text)
            {
                text.GiveBack(cell, _ansi);
            }

            if (_elements[index] is { Array: not null } elements)
            {
                elements.GiveBack();
            }
        }
    }

    // a byte array that does not move, at least length long, grown from buffer when it is too short.
    private static byte[] AtLeast(byte[]? buffer, int length)
        => buffer is not null && buffer.Length >= length ? buffer : GC.AllocateArray<byte>(Math.Max(length, 16), pinned: true);

    // the ANSI copy of a String: its bytes, then a 0. The copy of the String it was last made of is kept, and made again only of another String.
    private sealed class TextCopy
    {
        private string? _held;
        private byte[] _bytes = [];
        private bool _roundTrips;

        public byte[] Buffer { get; private set; } = [];

        public object? Cell { get; set; }

        public void Take(string text, Encoding ansi)
        {
            if (!ReferenceEquals(text, _held))
            {
                _bytes = ansi.GetBytes(text);
                _roundTrips = string.Equals(ansi.GetString(_bytes), text, StringComparison.Ordinal);
                _held = text;
            }

            Buffer = AtLeast(Buffer, _bytes.Length + 1);
            _bytes.CopyTo(Buffer, 0);
            Buffer[_bytes.Length] = 0;
        }

        // the text of the copy, as long as the String was, is the variable's: what the function wrote, or what of the String the code page holds. A copy the
        // function left as it was, of a String the code page holds whole, is the String the variable holds already.
        public void GiveBack(object cell, Encoding ansi)
        {
            Cell = null;
            var left = Buffer.AsSpan(0, _bytes.Length);
            if (_roundTrips && left.SequenceEqual(_bytes))
            {
                return;
            }

            _ = StringOperations.Write(cell, ansi.GetString(left));
            _held = null;
        }
    }

    // the copy of an array's elements, as the array holds them as bytes, side by side (VBArrayValue.TryCopyElementBytesTo).
    private sealed class ElementCopy
    {
        private int _length;
        private ScalarKind _kind;

        public byte[] Buffer { get; private set; } = [];

        public VBArrayValue? Array { get; set; }

        public bool Take(VBArrayValue array, int length, ScalarKind kind)
        {
            Buffer = AtLeast(Buffer, Math.Max(length, 1));
            if (!array.TryCopyElementBytesTo(Buffer.AsSpan(0, length)))
            {
                return false;
            }

            (Array, _length, _kind) = (array, length, kind);
            return true;
        }

        // every element is what the function left in the copy; a Boolean True for anything but 0, as the interpreter takes it back (NativeRecords).
        public void GiveBack()
        {
            var left = Buffer.AsSpan(0, _length);
            if (_kind is ScalarKind.Boolean)
            {
                Execution.External.Native.NativeRecords.TrueAsMinusOne(left);
            }

            _ = Array!.TryLetElementBytesFrom(left);
            Array = null;
        }
    }
}
