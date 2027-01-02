# 3.5.6 Compiled Execution

A procedure can run as IL instead of in the interpreter ([**RD-VBAL §3.5.4** Execution](rd-vbal.3.5.4.execution.md)). The setting
`Environment.ExecutionEngine` decides it ([**RD-VBAL §2.3.3** Configuration](rd-vbal.2.3.3.configuration.md#build-configuration)):

- `Compiled`, the default, compiles a procedure when compiled code can do enough of it. Any other procedure runs in the interpreter. A procedure with a
  loop is compiled the first time it is called. The interpreter runs the first 30 calls of any other procedure, and the next one compiles it: most procedures
  of a program are called a few times, and compiling one takes longer than those calls.
- `Interpreter` runs every procedure in the interpreter.

A program whose external calls are seen by an interceptor other than the execution policy runs in the interpreter, whatever the setting: compiled code works
out many functions of the standard library without a call, which no interceptor would see
([**RD-VBAL §5.4.2.1** Call Statement](rd-vbal.5.4.2.1.call-statement.md#external-calls-and-interceptors)).

A program does the same thing in either engine: what it prints, the errors it raises, and where it raises them.

## When a procedure is compiled

A loop is any instruction that goes back in the procedure: `For`, `For Each`, `Do`, `While`, or a jump, such as a `GoTo` or a `Resume`, to a label above
it. A procedure that a compiled one calls is compiled when its own calls say so, and not with its caller. One given an element of an array by reference is
the exception: it is compiled with its caller, which has to know whether a copy of the element is enough.

Any `Sub`, `Function` or `Property` procedure can be compiled, in a standard module or in a class. Compiled code holds the procedure's scalar parameters,
passed `ByVal` or `ByRef`, its scalar variables, and the result of a function that returns a scalar. The scalars are `Byte`, `Integer`, `Long`, `LongLong`,
`Boolean`, `Currency`, `Single`, `Double` and `Date`. An enumeration is a `Long` (MS-VBAL §5.2.3.4): a variable, a parameter, a field or a function
result declared as one is held as a `Long`. Compiled code also holds the references of the procedure's object parameters and variables, and of the
result of a function that returns an object (see Objects, below), and the text of its `String` parameters and variables (see Strings, below).
Everything else the procedure has stays in its frame, as in the interpreter: `Me`, a `ParamArray`, a fixed-length `String`, a `Variant`, an array and
a record.

A `LongPtr` is a scalar too. It is the integer type it is an alias of (MS-VBAL §2.2): a `LongLong` in a 64-bit environment and a `Long` in a 32-bit
one. The session's environment decides it, whatever the process RDCore runs in, so in a 32-bit environment a `LongPtr` past the range of a `Long`
overflows (error 6). A variable declared as a `LongPtr` holds a value of the type it is an alias of, and so does a `Variant` assigned one: `VarType`,
`LenB`, `Hex$` and a `Declare` see a `LongLong` or a `Long`, in either engine. Code that `rdc build` compiled for one
environment never runs in a session of the other: there, each procedure is compiled again at its first call.

### Variants

Compiled code reads and writes a `Variant` parameter or variable where its frame keeps it, whenever the `Variant` holds a value of a scalar type. A frame
keeps a `Variant` parameter given a scalar, `Empty`, `Null`, a `String`, an error value or no argument (`Missing`) by value, but not one given an object,
an array or a record. An operation with a `Variant` operand is worked out for the type of the value the `Variant` holds when it runs, as the interpreter
works it out (MS-VBAL §5.6.9), so `V + 1` adds two `Integer`s while `V` holds an `Integer`, and two `Double`s once it holds a `Double`. A `Variant`
assigned a scalar holds it as its own type (MS-VBAL §5.5.1.2.12). When the `Variant` holds anything else (`Empty`, `Null`, a `String`, an object, an
array), or the operation would overflow its type, the interpreter runs that statement on its own and compiled code goes on after it. That is where the
interpreter widens an `Integer` that overflows to a `Long`, and where a `Variant` that held an object lets go of it. A `Variant` holding a `Single` or a
`Double` assigned to a variable of an integer type is rounded as any `Single` or `Double` is (see below).

A `Single` or a `Double` assigned to a variable of an integer type, or given to a parameter of one, is rounded to the nearest whole number, ties to even
(MS-VBAL §5.5.1.2.1, §5.5.1.2.1.1): `L = 2.5` makes `L` 2 and `L = 3.5` makes it 4, as the interpreter rounds them. The range of the type is checked on
the whole number the value rounds to, so an `Integer` can be given 32767.4 and -32768.5. A value past the range is given to the interpreter, which raises
error 6 (Overflow). The operands of `\`, `Mod`, the logical operators, and the value of a `Case` compared with a selector of an integer type are rounded
the same way ([**RD-VBAL §5.4.2.10**](rd-vbal.5.4.2.10.select-case-statement.md#the-value-of-a-clause-is-converted-to-the-selectors-type)).

A `Double` assigned to a variable of the `Single` type, or given to a parameter of one, is the `Single` nearest it, ties to even (MS-VBAL §5.5.1.2.1). So
is a `Date` assigned to one, as its serial (MS-VBAL §5.5.1.2.3), and a `Variant` that holds a `Double` or a `Date`. A value past the magnitude range of a
`Single` is given to the interpreter, which raises error 6 (Overflow). A `Currency` assigned to a variable of the `Single` or `Double` type, or given to a
parameter of one, and a `Variant` that holds a `Currency`, is the value of that type nearest it, ties to even, rounded once from the `Currency`'s decimal
value (MS-VBAL §5.5.1.2.1).

When a procedure is compiled, the compiler also guesses the type each of its `Variant`s holds. The guess comes from what the procedure assigns the
`Variant` and from the type a `For` loop of a `Variant` counter counts in. For `S = 0#` and then `S = S + I` with `I` an `Integer`, it guesses `Double`. An
operation on `Variant`s that hold the types they are guessed to hold is then compiled as an operation on those types, using the same operations as the
interpreter (`PayloadOperations`). The `Next` of a `For` loop of a `Variant` counter, and a condition such as `S > 100`, are compiled the same way. Each
time it runs, compiled code first checks the type the `Variant` holds. When it does not hold the guessed type, the operation is worked out as above, for
the type it does hold. That is the case for an `Empty` `Variant` before its first assignment, a `Variant` that came to hold a `String` or `Null`, and a sum
that has overflowed to a wider type. A wrong guess makes the operation slower; its result is the same.

### Variant function results

The result of a function of the `Variant` type, or declared without a type, stays in its frame like a `Variant` variable. Compiled code assigns it and
reads it there whenever it holds a value of a scalar type, as above.

A `Let` of what a call returns to a `Variant` variable or to the function's own `Variant` result (`V = F()`, `V = C.Item(K)`) is compiled whatever the
call returns, a function of the `String` type included. Compiled code makes the call, then assigns its result as the interpreter assigns the value of
the statement's expression:

- a value of any type is assigned as it is (MS-VBAL §5.5.1.2.12): `Empty` and `Null` stay `Empty` and `Null`, a `String` and an error value keep their
  type, and an array is copied;
- for an object, its default member's value is assigned. An object with no default member raises error 438 at that statement, and the procedure's error handler gets
  the error. The call is not made again.

What the call returned is let go of when its statement is over, as in the interpreter. An object only the result held is destroyed there, and its
`Class_Terminate` runs before the next statement. A function of the `Variant` type called as a statement (`F 1`) is compiled too, and its result is let
go of the same way.

A `Variant` result assigned to a variable of a scalar type (`N = F()`) is the interpreter's, and so is a `Set` of a function's `Variant` result.

### Strings

Compiled code reads and writes the text of a `String` parameter or variable in the cell that holds it: the activation's own, or its frame's once it has
one. A `String` field of variable length, of a class or of a standard module, is read and written the same way, in the cell where the object or the session
keeps it. `Mid` on such a field stays the interpreter's, and text joined to it in a loop is not accumulated in an appender: another activation can reach a field
while the procedure runs, so compiled code keeps nothing of one across a call. A fixed-length `String`, which pads or truncates what it is assigned,
stays in its frame, and so does a fixed-length `String` field. A `Let` of a literal, of another `String` variable,
or of `String`s joined by `&` (or by `+`, of two `String`s) assigns the text it is (MS-VBAL §5.6.9.4, §5.6.5), and two such `String`s are
compared under the module's `Option Compare` (MS-VBAL §5.6.9.5), as the interpreter compares them. So is the text of a `Variant` variable or element joined
by `&` (`If V(I) & "" = "" Then`), compared with such a `String` or with another such text (see below for what the `Variant` can hold).
`Like` matches such a `String`, a whole number, a `Single` or a `Double` as its text, or a `Variant` that holds one of these, against a pattern that is any of
them, with the matcher the interpreter uses ([**RD-VBAL §5.6.9.6**](rd-vbal.5.6.9.6.like-operator.md)); an invalid pattern's error 93 is the interpreter's.
A `String` constant is the text it holds (MS-VBAL §5.2.3.2). `vbNullString` reads as the zero-length string, and a copy of it is still `vbNullString`.
Compiled code also reads, as such `String`s, `Err.Description` and `Err.Source` (MS-VBAL §6.1.3.2.2.1, §6.1.3.2.2.6), where the session keeps the
error, a `String` public variable of an object (see Objects, below), and an element of an array of `String`s (see Arrays, below). A `String` that ends
with a lone byte (`ChrB(65)`) is the interpreter's to join and compare: compiled code hands it each statement that reads one. So is a call of a
library function that takes or returns a `String`, except those that have a typed form and `TypeName` (below).

These functions of the library (MS-VBAL §6.1.2.11.1, §6.1.2.3.1.21) have a typed form, which compiled code calls with no call of the library when each
argument is a `String` it reads, as above, or a whole number where the function takes a number:

- `Len` and `LenB`.
- `Mid`, `Left`, `Right`, `Trim`, `LTrim`, `RTrim`, `UCase` and `LCase`, each with its `$` form. `UCase` and `LCase` case the text by the session's
  regional settings.
- `StrComp`. A call that leaves out its `Compare` compares under the calling module's `Option Compare` (MS-VBAL §5.2.1.1).
- `InStr` with no `Compare`, from the first character or from a start, in a module that compares `Binary`.
- `Asc` of a text whose first character is ASCII, and `AscW`.
- `Val`.
- `Replace` of three `String`s, in a module that compares `Binary` (below).
- `Chr$` of a whole number (below), and `CStr` of one, which is its digits.
- `Format` and `Format$` of a `Double`, a `Long` or a `Date` and a format, with `FirstDayOfWeek` and `FirstWeekOfYear` left out, in the session's
  regional settings and calendar.

An argument the function refuses (a start below 1, a negative length, the zero-length text of `Asc`, a `Val` that overflows), a non-ASCII first character
of `Asc`, a zero-length format, and `InStr` or `Replace` in a module that compares `Text` are the interpreter's at that statement.

A `Byte`, an `Integer`, a `Long` or a `LongLong` joined to a `String`, or assigned to one, is its digits, after a minus sign when it is negative
(MS-VBAL §5.5.1.2.4): `"(" & X & "," & Y & ")"`. Regional settings do not change how a whole number is written. A `Single` or a `Double` is written
as the let-coercion writes it: at most 7 significant digits of a `Single` and 15 of a `Double`, with the decimal symbol of the session's regional settings.
A `Currency`, a `Boolean` and a `Date` are written in the session's regional settings, which the interpreter applies: a statement that joins one is the
interpreter's.

`Chr$` of a whole number is the character the code names in the session's code page, as the library makes it (MS-VBAL §6.1.2.11.1.4). A code that names
no character is error 5, which the interpreter raises at that statement.

`TypeName` of one of the procedure's object variables, of an object field of one of its records (`TypeName(this.Strategy)`), of `Me` or of `Nothing` is
the name the library gives (MS-VBAL §6.1.2.7.1.12): compiled code calls it, so a form or a class is named as in the interpreter. A field is read where
the record holds it as `TypeName` is called, in a statement that calls inside an expression too (see Calls inside an expression, below), after the calls
left of it; the interpreter reads one left of a call (`S = TypeName(this.G) & Replaced()`), which may put another object in it.
`TypeName` of a `Variant` that compiled code reads as it does for `IsEmpty` (see Functions of the standard library, below) is the name the library gives
what it holds, read in the `Variant`.
Any other function that returns a `String`, such as `Replace`, `Hex$` or `Space$`, or a `Variant` that holds one, such as `Hex`, is called as the section
Functions of the standard library, below, says. `Null`, which no `String` holds, and an error the function raises are the interpreter's at that statement.

The result of a function of the `String` type stays in its frame too. Compiled code assigns it the text a `Let` gives it, as above, and reads it where the
function names it in its own body (`F = F & "x"`, MS-VBAL §5.3.1): the zero-length string before it is first assigned, then the text it was last
assigned. Each call of a recursive function reads its own result. A `Let` of what a call returns to it or to a `String` variable
(`F = G(N)`, `S = Me.ToString`) is compiled as the `Let` of a call to a `Variant` is (see Variant function results, above).

A `Let` of such a `String`, or of `Null`, to a `Variant` variable of the procedure is compiled too: the `Variant` then holds a copy of the `String`, or
`Null` (MS-VBAL §5.5.1.2.12). `V = "x"`, `V = "a" & S` and `U = Null` assign what they assign in the interpreter. A `Variant` that holds an object, an
array or a record is the interpreter's to assign, since the assignment lets go of what it holds, and compiled code goes on after the statement.

A `Variant` variable of the procedure, or an element of an array of `Variant`s, assigned to a `String` (`R = V`) or joined to one (`R = V(I) & ""`) is the text
the interpreter's let-coercion writes of it: a copy of the `String` it holds (MS-VBAL §5.5.1.2.4), the zero-length string of `Empty` (MS-VBAL §5.5.1.2.11),
the digits of the whole number it holds, or a `Single` or a `Double` written in the session's regional settings. A `Variant` that holds any other value is the
interpreter's to let-coerce: `Null` assigned to a `String` is error 94 (MS-VBAL §5.5.1.2.10), and a `Currency`, a `Decimal`, a `Boolean` and a `Date` are
written in the session's regional settings. In a statement that calls inside an expression (see Calls inside an expression, below), a `Variant` let-coerced to
a `String` is the interpreter's.

Compiled code calls a procedure of a standard module with a `String` parameter as the interpreter does (MS-VBAL §5.3.1.11). Given by value, the
parameter gets the text of the `String`s given (`vbNullString` stays `vbNullString`). Given by reference, it is a second name for the `String`
variable given, a `String` field of `Me` or of a module among them. It is given the same way in a statement that calls inside an expression
(`If IsVowel(C) Then`, see Calls inside an expression, below). Either way the callee gets the frame the interpreter would make once something needs it
(see What compiled code does itself, below). A whole number given by value is given its digits, and a `Variant` variable or element the text it is
let-coerced to, as above. Any other number given to a `String` parameter, a `Variant` that holds anything else, a fixed-length `String`, and a field of a
record or an element of an array given by reference are the interpreter's to give, and it makes the call.

### `Debug.Print`

Compiled code writes a `Debug.Print` whose items are `String`s, as above, or numbers of a whole type, `Single` or `Double`, separated by `;` or by
nothing (MS-VBAL §5.4.5.8.1). A `String` is written as it is, and a number as its text (see Strings, above) with a space on each side: the first
is where a positive number's sign would be, and a negative number's sign takes it (`-1` is written `-1 `). The line is ended when no separator follows
the last item. Compiled code evaluates every item before it writes any. When one fails (an overflow, for example), the interpreter runs the statement:
it writes the items before that one, then raises the error, and a call compiled code already made is given to it as its result, not made again. A break
asked for while it writes is answered before the next statement, as the interpreter answers it. An item of another type (a `Currency`, a `Date`, a
`Boolean`, a `Variant` or an object), a `,`, `Spc` and `Tab` are the interpreter's: it runs the statement on its own. The first item can contain a
call of a whole-number type, or one that returns a `String` (`Debug.Print "(" & G.Size & ")"`, `Debug.Print G.Size`, `Debug.Print G.Name`, see
Calls inside an expression, below). A call in an item after the first makes the statement the interpreter's (`Debug.Print "x"; G.Size & ""`): the
interpreter writes each item before it evaluates the next (MS-VBAL §5.4.5.8), so what the call writes, or an error it raises, comes after the items
left of it are written.

### Fields of `Me`

In a procedure of a class, compiled code reads and writes a field of `Me` of a scalar type where the object keeps it, so the member's code and a caller
outside the class (`C.Total = 10`) see the same field. It reaches a scalar or `String` field in the same place whether the field is named alone (`Total`)
or through `Me` (`Me.Total`). Passed `ByRef`, `Total` is the field itself: what the callee assigns its parameter, it assigns the field. `Me.Total` is a
copy. Each object has its own fields, and a member called on one reads and writes that object's.

Compiled code also reads and writes, where the interpreter keeps it, a variable of a scalar type that outlives the activation (MS-VBAL §2.3): a field of a
standard module, the procedure's own module or another, which the session keeps; and a `Static` variable of the procedure, which the session keeps in a
standard module, and the object in a class, each object its own, as in MS-VBA. What another procedure, the interpreter, a debugger or `CopyMemory` writes
there, compiled code reads, and the other way around, from one call and one run to the next. A procedure with a `Static` is always called with its frame:
the call that first needs the `Static` gives it its storage, and so does the first call after `End`, which resets every `Static` of the program. A `For`
whose counter is such a variable is the interpreter's.

A `String` field of variable length, of a class or of a standard module, is read and written in the cell that holds it (see Strings, below). A
fixed-length `String` field stays the interpreter's.

### Objects

Compiled code holds the reference of an object parameter or variable (declared `As Object`, or as a class or an interface), and of the result of a
function that returns an object, and counts it as the frame counts it. When the procedure returns, it lets go of what its variables hold, in the order
they are declared, then of what `Me` and the parameters given by value hold, as the interpreter does (MS-VBAL §5.3.1.10): an object only they held is
destroyed there, and its `Class_Terminate` runs. What a function returns is held by the statement that called it before the function's variables let go
of it, so it outlives the variable that held it. A variable declared `As New` stays in the frame.

Compiled code reads the reference held by an object field of `Me` or of a standard module, or by an object `Static`, where the interpreter keeps it, as
it does a scalar one. It compares two such references with `Is`, or one with `Nothing`, and tests one with `TypeOf`, as the interpreter does
(MS-VBAL §5.6.9.7, §5.6.7). `TypeOf` of `Nothing` is the interpreter's, which raises error 91. So is a variable or field declared `As New`, which the
interpreter makes when it is read.

Compiled code also tests a `Variant` parameter or variable of the procedure with `TypeOf`, where its frame keeps it. A `Variant` that holds an object is
tested for that object, and one that holds no object (a number, `Empty`, `Null`, a `String` or an error value, `Missing` among them) is an instance of no
class, so the test is `False`. A `Variant` that holds `Nothing` is the interpreter's, which raises error 91. So is a `Variant`
parameter given an object by value.

Compiled code does a `Set` of such a variable or field, or of the result of a function that returns an object, to another such variable or field, to `Me` or to `Nothing`
(MS-VBAL §5.4.3.9). It Set-coerces the object to the declared type of what it is assigned to, stores it, and counts the reference as the interpreter does
(MS-VBAL §5.3.1.10), so the object lives exactly as long as in the interpreter. The interpreter runs these `Set`s on its own, and compiled code reads the
variable again after each:

- one whose object does not Set-coerce, an object of another class: the interpreter raises the error there;
- one that lets go of the last reference to an object: the interpreter runs its `Class_Terminate` there.

The interpreter runs these `Set`s as a call that compiled code makes (see What compiled code does itself, below), and compiled code reads every variable
again after each:

- one of a `WithEvents` field: the interpreter detaches its handlers from the object it held and attaches them to the one it is given;
- one of a parameter passed `ByRef`, or to anything else, such as a public variable of an object.

A `Set` to what a call returns, or to a `New`, is compiled too: the call is made, or the object is, then the `Set`.

Compiled code also calls a member of such a variable declared as a class or an interface (`C.Add 1`, `N = C.Total()`). It reads a `Property Get` of it
(`N = C.Count`, `If C.IsEmpty Then`) the same way, as a call of a function (MS-VBAL §5.3.1.7). Each time, it finds the member the
object's class has for it, as the interpreter does (MS-VBAL §5.3.1.9): the member itself, or, for a variable declared as an interface, the member the
object's class implements it with. It then calls that member as the interpreter calls it, with the object as `Me`, so the object lives at least as long as
the call. A call on `Nothing` is the interpreter's, which raises error 91, and so is a call of a variable declared `Variant`.

A call of a variable declared `Object` is late-bound (MS-VBAL §5.6.12). Compiled code makes it when it is a call statement (`O.Touch I`) or the whole
value of a `Let` to a variable of the procedure of a scalar type, `Variant` or `String`, or to the function's result of one of those types
(`S = O.AddL(I, 1)`, `V = O.Total()`), and it calls a `Sub`, `Function` or `Property Get`.
The call is compiled for the first member of that name a class of the workspace has. When it runs, compiled code evaluates the arguments left to right
as they are written, as MS-VBA does ([**RD-VBAL §5.3.1.11** Order of
Evaluation](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md#order-of-evaluation)), and let-coerces each value to its parameter's type. It
then finds the member of that name the object's class has, as the interpreter does, and calls it when it takes the arguments as compiled. The
interpreter makes the call instead:

- on `Nothing` (error 91), on an object with no member of that name (error 438), and on an object whose member takes the arguments otherwise, such as
  one of a library's class;
- with a named or omitted argument, a variable given `ByRef` that is not of the parameter's very type, or for a parameter that is a `ParamArray` or an
  object;
- when an argument's let-coercion fails: the interpreter raises its error where MS-VBA raises it;
- within an expression (`S = 1 + O.Count`), where its result is a `Variant` operand.

When a statement reads a variable and also passes it `ByRef` to such a call, the rules are those of any call (see Calls inside an expression, below).

Compiled code calls a member of the default instance of a class (MS-VBAL §5.2.4.1.2, `Board.Grow 1`, `N = Board.Size`) the same way, on the object
the default instance holds. A default instance that holds no object yet, or holds none since a `Set` of it to `Nothing`, is the interpreter's: it makes
the object, and runs its `Class_Initialize`, as it does for any variable declared `As New` (MS-VBAL §5.2.3.1.4). Compiled code calls the members of the
object it made.

Compiled code reads a public variable of a scalar type of an object variable declared as a class, of the default instance of a class, or of the
object of a `With` block (`N = C.Size`, `.X + 1`) where the object keeps it (MS-VBAL §5.6.12). Each time, it finds the variable the object's class
has for it, as the interpreter does. It reads a `String` public variable the same way (`S = C.Name`), unless it is a fixed-length `String`. A read of a
variable of `Nothing` is the interpreter's, which raises error 91, and so is a read of a variable given arguments, which index it.

In a procedure of a class, compiled code calls a member of `Me` the same way, whether the call names `Me` (`Me.Add 1`) or only the member
(`Add 1`, `N = Twice(N)`, `If IsEmpty Then`). A member named alone is a member of the current instance (MS-VBAL §5.6.10). Either way it is the class's own
member, called with the procedure's own `Me`.

Compiled code gives an object to a procedure or a member it calls as the interpreter does (MS-VBAL §5.3.1.11):

- By value, the parameter gets the object held by a variable or field of the procedure, by an object field of one of its records, by an element of one of
  its arrays, by `Me`, or `Nothing`, Set-coerced to the parameter's declared type. The parameter holds and counts the reference while the callee runs, so the object lives at least as long as the call.
- By reference, the parameter is a second name for an object variable of the procedure of exactly the parameter's type. Whatever the callee `Set`s it to,
  the variable holds after the call.

What a function or a `Property Get` returns is given by value the same way (`N = Doubled(S.Pos)`), in a statement that calls inside an expression (see
Calls inside an expression, below). So is the object a `New` given as an argument makes (`Keep New Widget`): it runs its `Class_Initialize` where the
argument is evaluated, and the statement holds it until it is over, as the interpreter does. An object field or an element of an array of objects given by
reference, a `WithEvents` variable or a member given as an argument, and a call given as one in any other statement, are the interpreter's to give, and it makes the call. A call of a compiled
procedure of a module, or of a member, that gives an object or a `String` of variable length goes
straight into the callee's compiled code, which holds the reference or the text the parameter is given, or, by reference, the variable's own. A call of a
member that gives a `Variant`, a record or an array goes through the interpreter's binding of the member.

When the member is compiled too, compiled code calls the member's compiled code directly. A member that keeps nothing in its frame but `Me`, values of
scalar types and object references runs without a frame, as a compiled procedure called directly does. The object it runs on lives at least until the
member returns, even when the last variable that held it lets go of it meanwhile: it is let go of, and its `Class_Terminate` runs, exactly when the
interpreter would do it. The activation gets the frame the interpreter would have made as soon as anything needs it: an error, a statement the
interpreter runs, another object's `Class_Terminate`. Under a debugger, every member gets its frame when it is called.

A short member with no loop and no error handling, which holds nothing but scalar parameters, locals, fields of `Me` and result, may be called with no
activation at all, as a procedure of a module of that kind is. When an operation of it would fail, it gives up before anything it did can be seen, and the
call is made again, from its start, as any other. Under a debugger, no call is made so.

Such a procedure of a module may also be given records by reference, variables or elements of an array of records, when it only reads and writes their
scalar fields. It works on a copy of the fields it uses, and writes those it assigned as it returns. It gives up as it begins when a field it
writes has another name in the call: when it is given one record twice, a record and a record inside it, or a field that was passed by reference.

Compiled code remembers where it last found an object's fields, and looks for them again for another object. An object keeps the same place for each
field for as long as it lives, and a procedure is compiled again when its class is edited. What compiled code remembers never keeps an object alive: once
nothing else holds the object, it is gone.

### Records

Compiled code reads and writes the fields of a record where the record is kept: a record parameter or variable of the procedure, where its frame keeps
it, and a record field of `Me` (`this`, of `Private this As TState`) or of a standard module, where the interpreter keeps it. For a field of a scalar type
of a record parameter or variable, it finds the record once and keeps it; for any other field, it finds the record at each access. After the interpreter
assigns the whole record (`A = B`, or `LSet A = B`) compiled code reads the record as assigned, since the assignment writes into the same record. A
field of a record that is itself a record (`P.Inner.X`) is read and written in place, and so is a field of a record that is an element of an array
(`Points(I).X`, `this.Items(I).X`, `A(I).Items(J).X`): compiled code finds the element in its array each time, after it evaluates the value a `Let`
assigns the field. A subscript that calls a procedure or may run a default member makes the statement the interpreter's.

- A field of a scalar type is read and written as a variable of that type, a `String` field of variable length as a `String` variable (see Strings,
  above), and a `Variant` field as a `Variant` (see Variants, above).
- A field of a fixed-width type of an element of an array of records (`Points(I).X`) is read and written in the array's storage while nothing has been given the element or the field, and no cell is made of the element.
- An object field is compared with `Is`, tested with `TypeOf`, and Set as an object variable is (see Objects, above): to an object variable or field,
  to another object field of a record, to an element of an array, to `Me`, to `Nothing`, to what a call returns or to a `New`. An object variable, or the result of a function that returns an object
  (`Set Owner = this.Owner`, in a `Property Get`), is Set to the object a field holds. Each object field holds its object in a place of its own, where
  the reference is counted, so the object lives exactly as long as in the interpreter. The interpreter runs on its own the same `Set`s of a field as of
  a variable: one whose object does not Set-coerce, and one that lets go of the last reference to an object.
- A member of the object an object field holds is called, and a scalar public variable of it read, as a member of an object variable is (see Objects,
  above): `this.Random.Maybe(Sometimes)`, `If this.Player.Kind = Human Then`.
- A scalar field is an operand of a statement that calls inside an expression (`Equal = Other.X = this.X`, see Calls inside an expression, below).
- A field is assigned what a call returns (`this.Count = Grid.PerGrid`) as it is assigned an expression that calls (see Calls inside an expression, below),
  when compiled code converts the result to the field's type itself. Otherwise (a `Currency` given to an integer field, a `String` given to a `Variant`
  field, a `Variant` given to a `Variant` or a `String` field) compiled code makes the call, then the interpreter assigns the result, let-coerced to the
  field's declared type, as it assigns the value of any `Let` (see Variant function results, above). When the field is one of an element of an array of
  records, the interpreter runs the whole statement instead.
- An array field (`this.State(X, Y)`, `UBound(this.State, 1)`) is an array compiled code handles (see Arrays, below).

The interpreter does the rest on its own: a fixed-length `String` field, a field declared `As New`, and a field passed to a procedure, which the
interpreter binds to the field itself when it is passed `ByRef`.

### Members of objects and `With` blocks

A `Let` of a member of an object declared as a class is compiled (MS-VBAL §5.4.3.8). The object can be held by one of the procedure's object variables
or fields (`P.X = 1`) or by an element of one of its arrays (`A(I).X = 1`), be `Me` (`Me.X = 1`), or be the object of the enclosing `With` block (`.X = 1`).
Compiled code writes a public field of a scalar type itself, and a `String` field named through `Me` (see Fields of `Me`, above), when it evaluates the
value, what a call returns included. It calls a `Property Let` itself as described below. Otherwise it evaluates the value, then the interpreter
assigns it, as it assigns the value of any `Let`. The interpreter evaluates the object after the value, then finds the member on the object:

- a public field is assigned the value, let-coerced to the field's declared type;
- a `Property Let` is called with the value, let-coerced to the type of its last parameter.

So a call that gives the value runs first, even when it `Set`s the variable the object is read from to another object: the new object's member is
assigned. A member of `Nothing` raises error 91 after the value is evaluated. Compiled code writes every variable into the frame before the assignment and
reads them back after it, as around a call, because a `Property Let` runs code of its own. An error the assignment raises goes to the procedure's error
handler, and the statement is not run again. What the statement held while it ran is let go of when it is over, as in the interpreter.

A `Let` of a member of any other object (what a call, a property or a default member returns, or an object declared `Object`: `Label.Font.Size = 9`,
`Items(I).Visible = False`) is assigned the same way, when the value calls nothing and is a value compiled code evaluates. The interpreter runs the
statement instead for a `String`, for a `Single`, `Double` or `Date` expression, and when a call among the arguments of the object could change the value.
For an object declared `Object`, a value that isn't a constant is compiled only when the object is found without running code: it
is a variable or a parameter, a field of a record or an element of an array, each part before it one of these too, and each subscript is a literal, a `Const`
named alone or a variable of a number type. A variable given to such a member is read after the object is found (RD-VBAL §5.3.1.11), and code that runs to find
it could change the variable.

A `Let` or `Set` of a property of one of the procedure's object variables, of `Me` (`Me.X = A`, or `X = A` with the property named alone), or of the object
of the enclosing `With` block (`.X = A`, `Set .Strategy = S`), is a call compiled code makes (MS-VBAL §5.4.3.8, §5.4.3.9): it calls the `Property Let` or
`Property Set` of the class the object is declared as, or the one implementing it when the object's class implements that class as an interface, with the
value as its last argument. The value is passed as a value, even to a parameter declared `ByRef`: what the property procedure writes to its parameter is not written to the variable the value was
read from. While the property procedure runs, its caller is located at the statement. Compiled code makes this call only for a value it converts to the
parameter's type itself: a value of the parameter's type, an integer or a `Boolean` (except a `LongLong` given to a `Single`), or a `Single` or `Double`
given to a `Single`, a `Double`, a `Boolean` or an integer type, which it rounds (above), or a `Currency` given to a `Single`, a `Double` or a
`Boolean`. Any other value (a `Currency` given to an integer type, a `Variant`, a `Date`) is assigned by the interpreter, as above.

Compiled code also calls a member of the object of a `With` block (`.Add 1`, `N = .Total()`, `If .IsSunken Then`) as it calls a member of an object
variable (see Objects, above), inside an expression too (see Calls inside an expression, below). It runs the `With` statement of an object variable or
`Me`, an object field, an element of an array of objects, a `New`, or a call that returns an object: it evaluates the object and holds it for the block where the interpreter holds it
(MS-VBAL §5.4.2.21). The block keeps the reference it read, which a `Set` of the variable inside the block does not change. The interpreter runs the
`With` instead under a debugger, for a `Variant` or any other value, and when opening the block again before its `End With` would destroy the
object it holds. The `End With` is compiled code's: the block has no object from there on, and what it held is let go of. The interpreter runs the
`End With` instead under a debugger, and when letting go of the object destroys it, whose `Class_Terminate` then runs.
What the block holds is also let go of when the procedure is left. Compiled code reads the object where the interpreter holds it, each time it needs it,
so a jump out of the block and back in finds the same object. A block whose `With` statement did not run (jumped into), or whose object raised an error
that `On Error Resume Next` went past, has no object, and neither does a block of `Nothing`: a member of it raises error 91, as in the interpreter.

Compiled code also runs the `With` statement of a record: a record variable of the procedure, a `ByRef` record parameter, a record of a module, or a
field of one of them that is a record (`With R.P`, or `With .P` in such a block). A member of the block (`.X = 1`, `For I = .X To .Y`) is that field of
the variable, read and written in place as compiled code reads and writes a field of the variable itself (see Records, above). The interpreter runs the
`With` of a record instead under a debugger, and in a procedure that may enter the block without running its `With` statement: one with an
`On Error GoTo` a label, an `On Error Resume Next`, a `Resume` or a `GoSub`, or a `GoTo` from outside the block to a label inside it. Such a block has
no record when entered that way, and a member of it raises error 91.

Compiled code also runs the `With` statement of an element of an array of records that a variable holds: a local, a parameter, a `Static`, or an array field of
a module or of `Me`, with subscripts that call nothing (`With A(I)`, `With A(I, J)`). It evaluates the subscripts once and locks the array until the
`End With`, or until the procedure returns ([**RD-VBAL §5.4.2.21** With Statement](rd-vbal.5.4.2.21.with-statement.md)). A member of the block is that field
of the element, read and written in place. An element outside the array raises error 9 at the `With`.

The interpreter runs the `With` statement of any other element of an array of records: one with a subscript that calls, an element of an array field of a
record (`With A(I).P`, `With R.Rows(I)`), or a field of an element in the block of one (`With .P`). It evaluates the subscripts once and locks the arrays the
subject subscripts until the `End With`. Compiled code runs the rest of the block as above.

The interpreter keeps the rest:

- a member of an object declared `Variant`, and a late-bound call compiled code does not make (see Objects, above);
- a `With` block of a record that compiled code does not run (see above);
- a `Set` of a public field of an object (`Set .Other = Q`), and a `Set` of a variable to a member of the object of a `With` block (`Set F = .Self`),
  which it runs as a call compiled code makes (see What compiled code does itself, below);
- a `String` assigned to a public field of an object, unless the field is named through `Me`.

### Arrays

Compiled code handles an array parameter or local array variable of the procedure, except an array declared `As New`. It also handles an array field
of `Me` or of a standard module and a `Static` array, where the interpreter keeps them (see the fields above), and an array field of a record it handles
(see Records, above): of a record variable of the procedure, or of the record `Me` or a standard module keeps (`this.State`, of `Private this As TState`).

A `ParamArray` is a 0-based array of `Variant`s whose elements are the caller's arguments (**MS-VBAL §5.3.1.5**). An element given a `Variant` variable
is that variable, so a `Let` of the element writes the variable. Compiled code also handles the array that a `Variant` variable of the procedure holds,
and reads its elements as `Variant`s: an element of a scalar type as a `Variant` of that subtype, which a `Let` assigns the value converted to that type
(**MS-VBAL §5.5.1.2**).

- `LBound` and `UBound` read the array's bounds, whatever its element type (**MS-VBAL §3.3.5.2**).
- It finds an element in the array the frame, the field, the record or the `Variant` holds (**MS-VBAL §5.6.13**). It keeps that array from one element to the
  next while nothing it runs can give the variable another array: a `Let` of a scalar, of a `String` or of an element, a branch, a loop. After a statement
  that can (a `ReDim`, an `Erase`, a `Let` of the whole array, a call, anything the interpreter runs) it finds the array again, so after a `ReDim` it
  finds the element in the new array, and after the interpreter assigns the whole record it finds the element in the record as assigned. Each subscript is converted to a `Long`, and checked against its dimension at each access. The array has up to three dimensions.
- A `Let` whose value reads the element it writes, at the same subscripts (`V(R, C) = V(R, C) * 2`), finds that element once. An element read at
  other subscripts (`A(R) = A(R - 1) + A(R)`) is found at its own.
- A `Let` of an element, where neither the subscripts nor the value call, finds the element first and then evaluates the value. When an operation in a
  subscript and the value both raise an error (`A(1 \ Z) = V(I) & ""` with `Z` at 0 and `I` out of range), compiled code raises the
  subscript's, 11, and the interpreter the value's, 9.
- An element of an array of a scalar type is read and written as a variable of that type, and an element of an array of `Variant`s as a `Variant`,
  which holds a copy of a `String` assigned to it.
  An element of an array of an enumeration is a `Long` (**MS-VBAL §5.2.3.4**). An element of an array of variable-length `String`s is read and written as
  a `String` variable (see Strings, above).
- An element of an array of objects is an object variable (see Objects, above): it is compared with `Is`, tested with `TypeOf`, named by `TypeName`, `Set`
  and given to a `Set`, called on (`A(I).Grow 1`, `N = A(I).Size`, `A(I)(K)` for its default member), and given to an object parameter by value. The element
  holds its object in a place of its own, where the reference is counted, so the object lives exactly as long as in the interpreter. A subscript that
  calls, or that may run a default member, makes the statement the interpreter's.
- The interpreter runs these statements for compiled code, which calls the interpreter's statement and copies nothing itself:
  - a `ReDim` of an array variable of the procedure, of an array field of `Me` or of a standard module, or of a `Static` array, whose bounds compiled
    code computes, with `Preserve` or without (**MS-VBAL §5.4.3.3**);
  - an `Erase` of one (**MS-VBAL §5.4.3.4**);
  - the `Let` of an array variable to a `Variant` variable of the procedure (`V = A`), which gives the `Variant` a copy of the array
    (**MS-VBAL §5.4.3.8**, **§5.5.1.2.12**);
  - the `Let` of what a function or a `Property Get` of an object returns, called with no argument and its result indexed (`Kind = Kinds.Names(N)`):
    the function is called once, and its result is indexed (an array for its element, an object through its default member) and let-coerced to the
    variable's type (**MS-VBAL §5.6.13**, **§5.5.1.2**).

  The statement can let go of an object: of an array of `Variant`s or of objects, and in the `Let` to a `Variant`. The object is terminated in the
  statement, as the interpreter terminates it, and compiled code reads its variables back after it, as after a call. An error the statement raises
  goes to the procedure's error handler, as an error of a call does.

The interpreter does the rest on its own:

- A subscript outside its dimension, which raises error 9 at that statement, and `LBound` or `UBound` of a dimension the array does not have.
- `LBound` or `UBound` of a `Variant` that holds no array, which raises error 13.
- An element of an array a `Variant` holds whose elements are neither `Variant`s nor of a scalar type, and a `String` assigned to one of a scalar type.
- A value its element type cannot hold, which raises error 6 (**MS-VBAL §5.5.1.2.1**).
- An element of a `ParamArray` given a variable of another type than `Variant`, which converts what is assigned to it to the variable's type.
- A `Set` of an element of an array of objects that lets go of the last reference to an object whose class has a `Class_Terminate`, and a late-bound call of
  a member of an element declared `As Object`.
- An element passed `ByRef` that compiled code gives no copy of (see Parameters passed by reference, below): the array cannot be resized while the callee holds its element.
- An element of an array of fixed-length `String`s, and an element of an array of records as a whole (its fields are compiled code's, see Records, above).
- A `ReDim` or an `Erase` of an array field of a record (`ReDim Preserve this.Items(1 To N)`).

### Calls inside an expression

Compiled code calls a function inside an expression, such as `X = F(A) + 1`, `If F(A) > 0 Then` or `G(F(A))`, when the statement is one of these:

- a `Let` of a scalar variable of the procedure or of the function's result;
- a `Let` of a `String` variable of the procedure or of the function's `String` result, made of `String`s (see Strings, above), with a call of
  a whole-number type inside it (`S = "(" & P.X & "," & P.Y & ")"`, `S = Chr$(64 + G.Size)`), or a call that returns a `String` (`S = "a" & G.Name`,
  **MS-VBAL §5.6.9.4**). What the call returns is joined as it is. When the interpreter runs the `Let` after the call, it is given that `String`, and
  the call is not made again;
- a `Debug.Print` of such `String`s, or of the number such a call returns (`Debug.Print G.Size`, see `Debug.Print`, above);
- a `Let` of a `Variant` variable of the procedure (`V = 1 + F(2)`, `V = 1 + G.Size`), which is given what the value evaluates to, of its own type
  (**MS-VBAL §5.5.1.2.12**): a `Long` when `F` and `Size` return one. The value is evaluated once. When the interpreter runs the `Let` after the
  call, because an operation raises an error or because the `Variant` holds an object, it is given what was evaluated, and the call is not made again;
- a `Let` of a field of a record (`this.N = F(2) + 1`), of a public variable or a `Property Let` of an object variable of the procedure
  (`P.X = F(2) + 1`) or of the procedure's own class named alone (`Size = F(2) + 1`), or of an element of an array (`A(I) = F(2) + 1`)
  (**MS-VBAL §5.4.3.8**). The value is evaluated first, then the target is
  found, as the interpreter finds it: a subscript is read as the call left it. When the target cannot be assigned after the call, because a subscript
  is out of range or the object variable holds `Nothing`, the interpreter raises the error, given what was evaluated, and the call is not made again;
- a `Let` of such a target given what a function returns (`A(I) = F(2)`, `this.N = F(2)`, `P.X = F(2)`), in the same order, when compiled code converts the
  result to the type of the target itself;
- a `Let` of an element of an array of `String`s, or of a `String` field of a record, made of `String`s as a `String` variable's is (`A(I) = F(2)`,
  `this.Name = "a" & F(2)`), when no subscript of it calls;
- a `Let` of an element whose subscripts call, whatever the value (`this.State(Position.X, Position.Y) = Hit`). A value that calls is evaluated
  first, as above. A value that calls nothing is evaluated first too, as the interpreter evaluates it, but for a variable alone, which is read after the calls of
  the subscripts. An element of the array a
  `Variant` holds is assigned as MS-VBA assigns a `Property Let`: the calls of its subscripts are made before the value is evaluated. When the value
  calls too (`V(F(1)) = G(5)`), the interpreter runs the `Let` for compiled code;
- a call statement;
- the condition of an `If`, an `ElseIf` or a loop;
- the start, the end or the step of a `For` (`For X = P.Left To P.Left + P.Width - 1`), which are evaluated once, in that order, before the counter is
  given the start (MS-VBAL §5.4.2.3). Each is the value it had when it was evaluated: `For I = A To Bump(A)` starts at what `A` held before the call;
- the selector of a `Select Case` (`Select Case F(2) + 1`, `Select Case G.Size`), which is evaluated once (MS-VBAL §5.4.2.10);
- a value of a `Case` of a scalar selector (`Case F(0)`, `Case 1 To G.Size`). The values are evaluated as their clauses are compared, in order, until one
  matches, so a call in a later clause is not made. Both ends of a `To` range are evaluated (MS-VBAL §5.4.2.10). An error after a call in a value hands
  the `Case` to the interpreter, which is given what compiled code called and does not call it again. A `Case` of a `String` selector whose values call
  is the interpreter's (see below).

A function given no argument and called by its name alone is called this way too, and so is a `Property Get` of one of the procedure's object
variables (`X = C.Count + 1`), of `Me` (`X = Count + 1`), of the default instance of a class, or of the object of a `With` block (`X = .Count + 1`). The function itself may be
compiled or not: one the interpreter runs is called as the interpreter calls it.

Compiled code also calls a member of what such a function or `Property Get` returns, when it is declared as a class (`Y = S.Pos.Y`,
`N = S.Pos.Twice + 1`, `Make().Pos.Bump`), a `Property Get` of `Me` named alone included (`Loop Until Random.Maybe(N)`). It also reads a scalar
public variable of it, gives it to an object parameter by value (see Objects, above), and compares it with `Nothing` or with what another such call
returns, using `Is` (`OK = Fits(P) And Overlaps(P) Is Nothing`, **MS-VBAL §5.6.9.7**). The call that returns the object is made once. The statement
holds the object until it is over, and then lets go of it, as the interpreter does: if nothing else holds it, its `Class_Terminate` runs there
(MS-VBAL §5.3.1.10). An object something else holds lives on. The statement is over:

- after its assignment, its call, or its `Debug.Print` (`Debug.Print Make("m").Hello`);
- for an `If`, an `ElseIf` or a loop, once its condition is evaluated, before the jump the condition decides;
- for a `For`, once the counter is given the start, before the first test of the counter.

A member of a call that returns `Nothing` is the interpreter's, which raises error 91, and so is a member of what a call returns as `Object` or
`Variant`, which is late-bound. A call that returns an object may itself be given objects that calls return or `New` makes
(`Set P = Pick(Make("a"), New Part)`): the statement lets go of them in the order MS-VBA does (**RD-VBAL §5.3.1.11**). Where compiled code cannot make
a call that returns an object, the statement is translated as if the call returned no object, and the interpreter makes the call, as it makes any call
compiled code does not.

Every operand of such a statement must be one compiled code keeps as it evaluated it: a literal, a constant, a scalar variable of the procedure, the
function's result variable, a scalar field of a record (see Records, above), an element of an array of a scalar type, at subscripts that are such
operands too (`State = this.State(Position.X, Position.Y)`, see Arrays, above), a scalar public variable of an object (see Objects, above),
`Err.Number`, `LBound` or `UBound` of an array, a call, `IIf` of these (see Functions of the standard library, below), or an operation of these, the
operations of the `Variant` `IIf` returns included. So are the comparison of two `String`s, and the typed form of a function of the standard library
(see Strings, above) when no argument calls a procedure of the workspace, or when it has one argument: `If S = "a" Or IsVowel(S) Then`,
`I <= Len(S) And IsDigit(Mid$(S, I, 1))`, `Len(Trimmed(S)) > 0`. The interpreter runs a statement with any other operand on its own, as described below:
a `Variant` variable, a `String` let-coerced to a number, or an object. Such an operand would be read a second time after a call that may have changed it.
In a `Let` of a `String`, in a `Debug.Print`, in the text given to a parameter and in a comparison, a `String` (a variable of the procedure, an
element of an array, a public variable of an object, `Err.Description`, the `String` a typed form returns) is an operand too, when no call comes after it
in the same text or comparison (`S = "a" & G.Size & S`, `T = Tag("td", Escaped(S))`). A `String` is read when the operation of it is computed
([**RD-VBAL §5.6.9.2**](rd-vbal.5.6.9.2.simple-data-operators.md#when-an-operand-is-read)), after a call right of it that may change it, so the
interpreter runs a statement that reads one left of a call on its own (`S = T & G.Size`). A whole number joined to a `String` is an operand of an
operation of the `String` type: one that a call in the statement may change is the interpreter's to read, as below.
An object given to a call as its argument (`If B.Hit(Target) Then`) is no operand: compiled code reads it when it makes the call, after the calls left of
it, as the interpreter does.
`TypeName` (see Strings, above) is called in such a statement too (`Debug.Print "a" & G.Size & "(" & TypeName(G) & ")"`). Of an object variable or of
`Me`, the object is read as `TypeName` is called, after the calls left of it; the interpreter reads one left of a call (`S = TypeName(G) & G.Size`), as it
reads a `String`. Of `Nothing`, or of an operand as above (`TypeName(I)`), it is called wherever it is in the statement: when the interpreter is handed
the statement after a call, it is given the operand as it was read, and `TypeName` gives the same text (MS-VBAL §6.1.2.7.1.12).

A statement can read a variable that a call in it may change: one it also passes `ByRef` to the call, such as `X = A + Bump(A)`; a `ByRef` parameter,
while it passes another `ByRef` parameter to a call, since the two may be the same variable of the caller; or a variable of a module, a `Static` (which
has module extent, MS-VBAL §5.4.3.1, §2.3, so a call of its own procedure changes it), a field of a record, an element of an array or a public
variable of an object, which any call may change. Compiled code runs such a statement when every operation in it is of type `Byte`, `Boolean`,
`Integer`, `Long`, `LongLong` or `Currency`, and the variable is an operand outside the arguments of a call. It reads the variable where it is
written, or after the right operand in a comparison that is made the other way round, as MS-VBA does
([**RD-VBAL §5.6.9.2**](rd-vbal.5.6.9.2.simple-data-operators.md#when-an-operand-is-read)). A comparison of `String`s or the typed form of a
library function that calls nothing is made there too: `N = Len(S) + Grown(S)`, of `Long`s, takes the length before the call, and
`N = Len(S) * 1.5 + Grown(S)`, of `Double`s, takes it after.

A read of the variable in an argument that calls no procedure of the workspace does not leave the statement to the interpreter either, whatever the
types are (`E = Add(Add(E, A), K(I))`, `X = Sum2(A, Bump(A))`), except in the last two cases below. Compiled code evaluates the argument after the
calls among the arguments beside it, so it reads what they left in the variable
([**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md#order-of-evaluation)).

The interpreter runs any other such statement on its own: one that reads the variable as an operand and computes a `Single`, a `Double` or a `Date`, and
one that reads the variable in an argument:

- that also calls a procedure of the workspace beside the read (`X = Sum2(F() + A, Bump(A))`). An operation of calls that return numbers is compiled,
  and so are the reads inside those calls' own arguments: `X = Sum2(Sum2(A, 1) + Sum2(A, 2), Bump(A))`;
- of a call on what a call returns (`X = Made(A).Sum(A)`);
- written after an argument that makes an object with `New`, whose `Class_Initialize` may change the variable.

Compiled code makes the calls inside any argument but the last with the calls among the arguments, left to right, and evaluates the rest of that
argument in its turn, right to left, as MS-VBA does: in `X = Sum2(A + F(), G())`, it calls `F`, then `G`, then reads `A` and adds. So the sum has the
value a debugger gives `A` while the program waits in `F` or `G`, and an error the operation raises comes after both calls. A late-bound call
evaluates its arguments left to right as written, except that a variable, an element or a field given as an argument is passed as itself: a call among
the arguments after it changes what the member reads.

The interpreter runs the statement on its own when an argument of an early-bound call holds a call, without being one itself, and is left of another
argument that calls, and either of these is true:

- that argument reads or makes a `String`, reads a member of an object of the standard library, or calls a procedure of the workspace that returns a
  `String` or a `Variant`;
- the call holds an object that a call returned or `New` made, in an argument or as its target.

The interpreter has one fault here. In `B.Sum2(Big() + Big(), 1 \ z)` under `On Error`, where `B` is declared as its class, `Big` returns the
`Integer` 20000 and `z` is `0`, compiled code raises error 11 (Division by zero), as RD-VBAL §5.3.1.11 gives, and the interpreter raises error 6
(Overflow).

In a `Let` of a `String` and in a `Debug.Print`, compiled code also runs a statement that reads such a variable after every call in it, in the order
the text is evaluated: the left of a `&` before its right, an item before the next. In `Debug.Print "a" & G.Size & "(" & Shots & ")"`, `Shots` is read
after the call of `G.Size`. MS-VBA reads the variable when its operation is computed, after the calls, and compiled code reads it there too: both read
what the calls left in it. A read left of a call follows the rule above.

When compiled code hands the activation to the interpreter after such a call, it also gives the interpreter what it already evaluated of the statement:
the result of each call it made, and each variable as it read it. This happens when an operation of the result fails, when the program is to stop, when
the program waited in the callee, and when the code was edited meanwhile. The interpreter evaluates the rest of the statement with those values, so:

- no call is made twice;
- an operand keeps the value it was read as, even when a debugger assigned the variable while the program waited in the callee;
- after an edit made while the program waited in the callee, the statement finishes as it was, and the activation goes on after it in the edited code.
  When the call is made by the condition of an `If`, an `ElseIf` or a loop, the edit is not applied yet, as in the interpreter.

An error the statement raises after the call goes to the handler as any error does. A `Resume` runs the statement again, calls included. An object a
call of the statement returned is let go of before the handler's first statement, as the interpreter lets go of it. When no handler of the procedure
takes the error, it is let go of as the procedure is left, before the caller goes on with the error.

### Functions of the standard library

Compiled code calls, inside an expression, the functions of the modules `Conversion`, `DateTime`, `Financial`, `Information`, `Math` and `Strings`
that return a scalar type or a `String`, or a `Variant` that holds one, and `IIf` and `Partition` of `Interaction`. `Rnd` is named alone (`Rnd`,
`Rnd(-1)`) or qualified (`VBA.Math.Rnd`).

The `Let` of a `Variant`, or of an array variable of a scalar type or of `String`s, can also have as its whole value a call of `Split`, `CDec`, `CVErr`,
`IIf`, `CVar`, or any function that returns a `String` in a `Variant` (`Parts = Split(S, ",")`, `V = Left(S, 2)`). What the function returns, `Null` included,
is assigned as the interpreter assigns the value of a statement's expression (**MS-VBAL §5.4.3.8**).

The interpreter runs a statement that calls a function with an array as an argument (`Join`, `Filter`), with a `ParamArray` (`Choose`, `Switch`), or of any
other module, such as `Dir`, `MsgBox` or `Environ`, which change something or reach outside the program.

Each argument is a number, a `Boolean`, a `Date` or a `String` that compiled code evaluates, or a `Variant`. A `String` parameter is given the text of a
`String`, of a number, or of what a `Variant` holds. In a statement that calls a procedure of the workspace inside an expression, a `String` argument makes
the statement the interpreter's. Compiled code calls the function as the interpreter does, through the same binding and with the session's locale.
A conversion function given a `String` that compiled code evaluates reads it as the let-coercion of a `String` to the type does (**MS-VBAL §5.5.1.2**), by the session's regional settings and by the same code as the interpreter's conversion:
a text that is not a number raises error 13, one out of the type's range error 6 (`CDate` raises 13 for either). When a `Variant` argument that compiled code evaluates holds anything else,
such as a `String`, the interpreter runs the statement on its own. A `Variant` parameter of the function is given what the argument holds, as the
interpreter gives it (**MS-VBAL §5.3.1.11**), a `String`, `Empty`, `Null` or an error among them, when the argument is a `Variant`
parameter or variable of the procedure, an element of one of its arrays of `Variant`s, or an element of the array one of its `Variant`s holds. An
element that holds an array or a record is the interpreter's. An error the function raises, such as the overflow of `CByte(300)`, is raised where the
interpreter raises it.

A function given an object reads its default member (**MS-VBAL §5.5.1.2.13**), which is code of the workspace. When a `Variant` argument holds an object,
the interpreter runs the statement on its own from its start, so the member is called once, whatever the rest of the statement does. `IsObject` and
`TypeName` look at the object itself, and compiled code calls them.

`Abs` of the least value of a type, on which the function overflows, is the interpreter's: compiled code hands it the statement, and the interpreter
decides the result by how the argument is written. Of the least `Long` written as a constant expression (`Abs(CLng(-2147483647) - 1)`) it is that
`Long`, of a `Variant` it is the next wider type, and of a `Long` variable it is error 6.

An argument that is a `Single`, `Double` or `Date` operation is computed in the 80-bit format (see `Extended`, under The semantics are the
interpreter's, below), and the function is given that value as the interpreter gives it, outside its binding, which would take the value as stored.
`Abs`, `Int`, `Fix`, `CDbl` and `CSng` are computed on the 80-bit value. `CByte`, `CInt`, `CLng`, `CLngLng`, `CCur` and `CBool` convert it:
`CLng(D + E)` of `D = 2.5` and `E = 2^-60` is 3, where the `Double` it would be stored as gives 2.

`IIf` is given both its parts, evaluated, whichever it returns (**MS-VBAL §6.1.2.8.1.11**): `IIf(C, F(1), F(2))` calls both, the true part first. The
arguments of any function of the library are evaluated in the order of a call's
([**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md#order-of-evaluation)): in `IIf(n < Bump(n), n, 0)`, both `n` are read
after `Bump`. `IIf` returns a `Variant`, and an operation of it is the `Variant`'s: `IIf(C, 32767, 1) + 1` is the `Long` 32768, not an overflow.
Where a `String` is expected (`S = IIf(C, "a", "b")`, `"n" & IIf(C, 1, 2)`), compiled code takes the `String` or the whole number it returns. Inside any
other expression, it takes a number, a `Boolean` or a `Date`. When `IIf` returns anything else, the interpreter runs the statement on its own. `IIf` keeps
nothing from call to call. When compiled code hands its statement to the interpreter after a call, the interpreter is given what `IIf` returned, and a call
in a part is not made twice.

`IsEmpty`, `IsNull` and `VarType` of a `Variant` parameter or variable of the procedure, or of an element of one of its arrays of `Variant`s, are read in
the `Variant` (**MS-VBAL §6.1.2.7.1.4**, **§6.1.2.7.1.7**, **§6.1.2.7.1.13**) when it holds a number, a `Boolean`, a `Date`, `Empty`, `Null`, a
`String` or an error, and `IsEmpty` also when it holds an array, which is not `Empty`. For `IsNull` and
`VarType` of one that holds an array, compiled code calls the standard library's function, as it calls the functions above. An object is judged by its
default member's value, which the interpreter reads: it runs the statement where compiled code cannot, as for `IsNull` or `VarType` of an element that holds an
array. Compiled code runs a single-line `If` such as `If Not IsEmpty(V(R, C)) Then V(R, C) = V(R, C) * 2` whole.

`Rnd` moves the random number generator at each call, so compiled code calls it only in a statement listed under Calls inside an expression, above. When
compiled code hands that statement to the interpreter after the call, it gives the interpreter the number `Rnd` returned, so no number is drawn twice. A
`Resume` runs the statement again, and draws again, as in the interpreter.

Compiled code calls `Count` and `Item` of a `Collection` (**MS-VBAL §6.1.3.1.1.1**, §6.1.3.1.1.2) on the object of one of the procedure's object
variables, of an object field of one of its records, of an element of one of its arrays, or of a `With` block: named (`C.Count`, `C.Item("a")`, `.Count`), or `Item` as the default member
given the arguments of an index expression (`C(1)`, MS-VBAL §5.6.13). It reads the object before it evaluates the arguments, as the interpreter does
(MS-VBAL §5.6.13.1), and calls the member of the object's class as the interpreter calls it. An `Item` that no member answers to is error 9 for a
position and error 5 for a key, and `Nothing` is error 91, each raised where the interpreter raises it. The `Let` of a `Variant` whose whole value is
an `Item` (`V = C(N)`) assigns an array, a `String`, `Empty` or `Null` as the interpreter assigns the value of a statement's expression (MS-VBAL
§5.4.3.8). Any other `Item` that returns anything but a value of a scalar type, and an object in that `Let`, is the interpreter's, which assigns it
as the statement says (MS-VBAL §5.4.3.8, §5.4.3.9), and so is an index expression with a named or an omitted argument.

Compiled code makes the call statements `Add` and `Remove` of a `Collection` (**MS-VBAL §6.1.3.1.2.1**, §6.1.3.1.2.2) on an object it reaches as it does
for `Count` and `Item`, when compiled code evaluates every argument and none calls a procedure or makes an object. The item can be an object held in a
variable, a field of a record or an element of an array. The interpreter runs the statement instead, alone and from its start, when:

- the call raises an error;
- the item is an array;
- a position or a key is an object, whose default member is code, or a missing argument that was passed on;
- the member that `Remove` takes out holds more than one object, or the last reference to an object whose end may run code (MS-VBAL §5.3.1.10).

What a function or a member of the standard library returned before a call, such as `C.Count`, `C(1)` or `Now` left of one, is what the statement goes
on with: when compiled code hands the statement to the interpreter after that call, it gives the interpreter the value, which is not read again from a
collection the call may have changed, nor from the clock.

### Procedures of an extension's library

Compiled code calls a `Sub` or a `Function` of a module of a library that one of the platform's extensions provides:

- in a call statement, a `Sub`, or a `Function` that returns a scalar type, whose result is let go of (**MS-VBAL §5.4.2.1**);
- inside an expression, a `Function` that returns a scalar type, written with its parentheses (`N = N + Probe.Tally()`), in a statement listed under
  Calls inside an expression, above.

Each argument is passed by value, as the interpreter passes it: a number, a `Boolean`, a `Date`, a `String` or a `Variant`, at most three. A call with
a parameter passed by reference or a `ParamArray`, with more arguments or with a result of another type, and a call of a member of one of the library's
objects, are the interpreter's.

The library can keep something from call to call, such as a report or its own state, so compiled code makes each call once: when it hands a statement
to the interpreter after the call, it gives the interpreter what the call returned. The call goes through the execution policy to the library's
provider, as the interpreter's does, and the library is told where the call is written: the call in an expression, the procedure's name in a call
statement. An error of the call is located there in both engines, and a report the library makes names the module of the procedure that makes the call.

### Procedures declared with `Declare`

Compiled code calls a `Sub` or a `Function` declared with `Declare` (MS-VBAL §5.2.3.5) itself when the execution policy trusts its library and the function, its rule for library imports lets the call through, and the session's trusted libraries run in the process that runs the program. The policy is the only interceptor on such a call, and its rule neither refuses, halts nor audits it. The function is bound at the call's first execution in a session, through the same libraries the interpreter's first call of it searches.

A call statement, or a `Function` whose whole result is assigned to a scalar variable or to the function's own result, is compiled. The arguments are evaluated right to left, as the interpreter evaluates arguments that call nothing. An argument is one of:

- a number passed by value, let-coerced to the parameter's type, or of its own type for an `As Any` parameter, which takes a `Single`, a `Double` or a `Date` as an integer of the same bits;
- a variable of the procedure passed by reference, which the function can write, or a value passed by reference in a copy of its own;
- an element of an array of numbers passed by reference, where the function is given the element's address in the array;
- a `String` variable of variable length passed by value, as an ANSI copy of its text that the variable is given back.

`Err.LastDllError` holds the system error code the function leaves, as it does after the interpreter's call. The interpreter makes any other call of a `Declare`d procedure, errors included: a call inside an expression, an argument of another kind (a `Variant`, a record, an object, an argument left out), a library the policy does not trust, and a session whose trusted libraries run in the external host.

### What compiled code does itself

Compiled code does these itself:

|Kind|What compiled code does|
|---|---|
|Expressions|Literals, `String` literals among them, constants, the procedure's parameters and variables, its `Variant`s and `String`s, the scalar, `String` and object fields of `Me` and of standard modules, the scalar, `String`, `Variant` and object fields of its records (see Records, above), the procedure's scalar and object `Static`s, the elements of its arrays of scalars, of `String`s and of `Variant`s, of such array fields of `Me`, of standard modules and of its records, and of such `Static` arrays, `LBound` and `UBound` of its arrays, array fields and `Static` arrays (see Arrays, above), the function's own result variable, a `Variant` one included, the scalar and `String` public variables of an object variable, of an object field of its records, of an element of its arrays, of the default instance of a class or of the object of a `With` block (see Objects, above), `Err.Number`, `Err.Description` and `Err.Source`, `IsEmpty` of a `Variant` and `Count` and `Item` of a `Collection` (see Functions of the standard library, above), `Chr$` of a whole number and `TypeName` (see Strings, above), and parentheses.|
|Operators|`+`, `-`, `*`, `/`, `\`, `Mod`, the comparisons, `And`, `Or`, `Xor`, `Eqv`, `Imp`, `Not`, and negation, on operands of scalar types and on `Variant`s that hold one; `&`, `+` and the comparisons of two `String`s, `Like`, and `&` of a `String` and a whole number; `Is` of the procedure's object variables, object fields, the elements of its arrays of objects, what a call returns (see Calls inside an expression, above), and `Nothing`, and `TypeOf` of one of its object variables or fields, of an element of one of its arrays of objects, or of one of its `Variant` variables.|
|Statements|`Let` of a variable, of a `Variant`, of a `String`, of an element of an array of scalars, of `String`s or of `Variant`s, of a scalar or `String` field of `Me` or of a standard module, of a scalar, `String` or `Variant` field of one of its records, of a scalar `Static`, of the function's result, a `Variant` or a `String` one included, or of a member of an object declared as a class, the object of a `With` block included (see Members of objects and `With` blocks, above); `Set` of an object variable, field or `Static` (not `WithEvents`), or of a function's object result, to an object variable or field, `Me`, `Nothing`, what a call returns or a `New`, and `Set` of an object field of one of its records, or of an element of one of its arrays of objects, to any of these or to another such field or element, and of an object variable or a function's object result to one; `ReDim`, with `Preserve` or without, and `Erase` of its array variables, of the array fields of `Me` and of standard modules and of its `Static` arrays, and the `Let` of an array variable to a `Variant`, which the interpreter runs for compiled code (see Arrays, above); `Debug.Print` of `String`s and numbers (see `Debug.Print`, above); `Err.Clear`.|
|Calls|A call statement with arguments, or without them for a procedure of a standard module or a member of `Me`, a function's result assigned whole, or a function's result assigned to a `Variant` or a `String` (see Variant function results, above), to a member of an object or to a field of a record, of a procedure of a standard module, of a member of `Me`, named with it or alone (see Objects, above), of a member of one of the procedure's own object variables or object fields declared as a class or interface, of an object field of one of its records, of an element of one of its arrays, of the default instance of a class, or of the object of a `With` block declared as a class, when every parameter is of a scalar type (`Sub` or `Function`, and a member's `Property Get`, whose value is read); a parameter may also be an object (see Objects, above), and a `String` of variable length. A `Variant` parameter passed by reference may be given one of the procedure's `Variant` variables, its parameters among them, which the callee's parameter is a second name for (MS-VBAL §5.3.1.11); a `Variant` parameter of the procedure that is bound to a variable of another type passes that variable on, with its type. A `ByRef` argument is a variable of the parameter's type (of the procedure, or a `Static`, a field of `Me` or a variable of a module), or a value that is not a variable, a constant among them, which the callee is given a copy of; an element of an array of the parameter's scalar type is given a copy too, when the callee can only be seen through its own variables (see Parameters passed by reference, below). An `Optional` parameter the call leaves out is given what the interpreter gives it (MS-VBAL §5.3.1.11): its declared default, let-coerced to its type, or the default value of its type, `Nothing` for an object, `vbNullString` for a `String` and `Missing` for a `Variant`; the interpreter makes a call that leaves out a parameter whose default is the calling module's `Option Compare`, or one whose default raises an error. A function or `Property Get` so called can also be called inside an expression (see Calls inside an expression, above), and so can the functions listed under Functions of the standard library, above. A `Let` or `Set` of a property of such an object, or of the object of a `With` block, calls its `Property Let` or `Property Set` (see Members of objects and `With` blocks, above). A procedure of an extension's library is called in a call statement or inside an expression (see Procedures of an extension's library, above).|
|Control flow|`If`, `ElseIf` and `Else`; `Do` and `Loop` with `While` or `Until`; `While` … `Wend`; `For` … `Next` with a counter that is a variable of the procedure, not a `Boolean`, and not passed `ByRef`; the `Next` of a `For` with a `Variant` counter, whose `For` statement the interpreter runs, since it decides the type the loop counts in; `For Each` … `Next`, which the interpreter runs for compiled code (see below); `Select Case` of a scalar selector or of a `String` of variable length; `Exit Do`, `Exit For`, `Exit Sub`, `Exit Function` and `Exit Property`; `GoSub` and `Return`; `Debug.Assert`, whose condition compiled code evaluates as it evaluates an `If`'s; when the condition is false, the interpreter runs the statement, which enters `Break` mode ([**RD-VBAL §5.4.2.23** Assert Statement](rd-vbal.5.4.2.23.assert-statement.md)).|
|Errors|`On Error GoTo` a label, `On Error Resume Next`, `On Error GoTo 0` and `On Error GoTo -1`.|

The interpreter runs any other statement on its own, inside the compiled procedure. Examples are a `GoTo`; `On … GoTo` and `On … GoSub`; `Resume`,
`Resume Next`, `Resume` a label and the `Error` statement (see Error handling, below); a statement that uses something that stays in the frame (a
fixed-length `String` or a fixed-length `String` field, an object other than as above, a field or a `Static` that is neither a scalar, a `String`, an object nor an array); a call of a member of
anything other than one of the procedure's object variables, fields and elements of arrays, a default instance or the object of a `With` block (`Err.HelpContext` is one),
and a member of what a call returns in any statement but one that calls inside an expression (see Calls inside an expression, above); a statement that
calls a `Declare`d function inside an expression (`T = T + GetTickCount()`); an element of an array that compiled code does not handle (see Arrays,
above); and a `For` whose counter or bounds compiled code does not do. When only the start, the end or the step is the reason, the interpreter runs the
`For` statement once each time the program enters the loop, and the `Next` is compiled. Compiled code first writes its variables into the frame. The
interpreter runs the statement, and compiled code reads the variables back and goes on wherever the statement left the procedure. A statement the
interpreter runs this way behaves exactly as it does in the interpreter, errors included.

The interpreter runs a call statement that compiled code does not make (`C.Add New Item` with `C` a `Collection`, a call given a late-bound
argument, a call of a `Declare`d procedure that compiled code does not make, see Procedures declared with `Declare`, above), a `RaiseEvent` that compiled code does not make (see below; MS-VBAL §5.4.2.20), and a `Set` it does not do (see
Objects, above), as a call that compiled code makes: compiled code writes its variables into the frame, the interpreter runs the statement, and
compiled code reads the variables back after it, as after any call it makes. An error the statement raises reaches the activation's handler as an
error a callee raises does (see Error handling, below). Such a statement never keeps a procedure in the interpreter, and `rdc compilation` does not list
it as something the interpreter runs. Inside a `With` block, the statement is evaluated against the object the block holds, as the interpreter
evaluates it: a jump out of the block and back in finds the same object, and a block with no object raises error 91 at a member of it.

Compiled code makes a `RaiseEvent` (MS-VBAL §5.4.2.20) of an event of the class the procedure is a member of when every parameter of the event is a scalar or a
`String`, passed by value, and each argument is given by position and calls nothing. It evaluates the arguments once, then calls the handler of each subscriber
the raise started with, in the order the subscribers were attached, as it calls a member of an object. A handler whose parameters are those of the event is
called through its typed entry, and any other through its binding. An error a handler leaves unhandled ends the raise and the program: no later handler
runs, and the activation's own error handler does not catch it. A `RaiseEvent` of an event with a `ByRef`, object or `Variant` parameter, or with an argument
that calls something, is the interpreter's, as is every `RaiseEvent` while a debugger or an analysis observes the program.

A variable that such a statement gives an address, with `VarPtr` or as an argument passed `ByRef` to a `Declare`d procedure, is read and written at that
address from then on. Bytes a debugger writes at that address while the program waits are the variable's, and compiled code reads them when it goes on. If
compiled code cannot read a variable back from the frame, or write it there, the interpreter runs the rest of the activation, with the variables as the frame
has them.

> [!NOTE]
> **Not implemented.** No program runs in address mode: a program that takes an address keeps its libraries in the external host
> ([**RD-VBAL §2.3.4** External Host](rd-vbal.2.3.4.external-host.md)).

In address mode, where the addresses native code is given are those of the process's own memory, compiled code holds a scalar variable of the procedure in its
cell for the whole activation when it is given, by its name alone, to a call that the interpreter makes: the call may take its address (`VarPtr`). A `String`
variable given to any call is assigned the joined text at each append and each `Mid` statement. Native memory is brought up to date before each call of a
`Declare`d procedure, and what native code wrote is read back after it, whichever engine makes the call. The interpreter runs these:

- A function that gives its own result variable to such a call, as `VarPtr(F)` in the body of `F`.
- An activation with a scalar `ByRef` parameter bound to a field or an element, as an interpreted caller passes one.

A `Select Case` of a scalar selector evaluates the selector once, and compares it with the values of each `Case` in order, as the interpreter does
([**RD-VBAL §5.4.2.10**](rd-vbal.5.4.2.10.select-case-statement.md)): each value converted to the selector's type, except an integer compared with a `Single`
selector, which is compared at its exact value. When a value cannot be converted exactly, compiled code hands the activation to the interpreter at that
`Case`, as it does when an operation declines (below). A `Long` too large for an `Integer` selector is one; so is every `Double` compared with a `Single`
selector, `4#` included, since only a `Single` converts exactly to a `Double` and not the other way. With a scalar selector, the interpreter runs a `Case`
whose value is no scalar, such as a `String`, on its own, with the selector compiled code evaluated. When compiled code declines the selector itself as it
evaluates it (an operation that declines, such as `C * C` with `C` a `Currency` of 1.0001), the interpreter runs the rest of the activation, from the
`Select Case`.

A `Select Case` of a `String` of variable length evaluates the selector once, to its text. Each value of a `Case` is let-coerced to `String` and compared
with it under the module's `Option Compare` ([**RD-VBAL §5.4.2.10**](rd-vbal.5.4.2.10.select-case-statement.md)). Compiled code compares a `String`
value, and a whole number as its digits. Any other value, such as a `Double`, which the let-coercion writes in the session's regional settings, is the
interpreter's: it runs that `Case` on its own, with the selector compiled code evaluated. So is a `Case` whose values call a function. Two `String`s
compared (`Select Case L = R`) are a `Boolean` selector, which is a scalar.

The interpreter also runs the statements of a block whose state it keeps in the frame, each on its own: a `With` compiled code does not run, an
`End With` when letting go of the block's object destroys it, and each statement in the block that uses its object other than as compiled code does (see
Members of objects and `With` blocks, above); a `For Each` statement inside a `With` block, which is evaluated against the block's object; and a
`Select Case` and its `Case`s when the selector is a `Variant`, a fixed-length `String`, or a scalar compiled code cannot evaluate. Compiled code does the rest of the block. What a block holds is let go of at the same place in either engine, so a
`Class_Terminate` runs at the same place too: the object of a `With` at its `End With` (MS-VBAL §5.4.2.21), and what a `For Each` reads where the
program leaves the loop, by its `Next`, an `Exit For`, a jump or a `Return`.

The interpreter runs a `For Each` statement and its `Next` for compiled code (MS-VBAL §5.4.2.4), as it runs a call statement compiled code does not make.
The frame holds the loop: the enumerator of an object, or the array and the position in it. The control variable is a `Variant` or an object, which the
frame holds too.

- Before the `For Each` statement compiled code writes its variables into the frame, since the collection expression may read them, and reads them back
  after it.
- The `Next` reads no variable but the control variable, so compiled code writes its variables into the frame before it only under a debugger, and reads
  them back after it only when the program waited.
- An error either raises goes to the procedure's error handler, as an error of a call does, and the statement is not run again.

The interpreter runs a whole loop when it runs a statement of the loop on its own and compiled code would do nothing at each pass: no assignment,
call, `Debug.Print`, `RaiseEvent`, `GoSub`, condition or `Case`, no `Loop While` or `Loop Until`, no `Next` of a `For`, no `With` or `End With`.
These are none of them, since the interpreter runs them: a call statement, `RaiseEvent` or `Set` that compiled code does not do itself, a `ReDim`, an
`Erase`, the `Let` of an array variable to a `Variant`, the assignment of a property whose value compiled code only works out, and the `Next` of a
`For Each`, or of a `For` whose counter compiled code does not do. What is in a loop inside counts for the loop around it too, so of loops inside one
another the outermost in which compiled code would do nothing is run whole. A loop beside it counts for itself only. Compiled code writes its variables
into the frame before the loop and reads them back after it, once each time the program enters the loop, and does the rest of the procedure.

These keep the whole procedure in the interpreter:

- a procedure in which compiled code would do nothing itself, because the interpreter runs every statement that does something;
- a procedure with a loop the interpreter runs whole, when compiled code would do nothing in the rest of the procedure, or when that loop is made
  with a `GoTo` that goes from inside a `For` loop, one that compiled code counts with a typed counter, to before its `For` statement.

A procedure whose frame holds something compiled code does not hold, such as the object of a `With` block, is always called with its frame, through
the interpreter's call, never through the compiled code of its caller. `rdc compilation` lists, for each procedure of a workspace, whether it is
compiled and what keeps it in the interpreter, and, for a compiled procedure, what the interpreter runs of it.

A compiled procedure whose frame would hold nothing compiled code does not hold runs without a frame however it is called: by the interpreter, by an
event, or by the compiled code of a caller that calls it through the interpreter's call. Each argument must be what compiled code holds the parameter
as: a value of the parameter's scalar type, a `String`, or, for a `ByRef` parameter, the cell of the caller's variable. Any other argument is given as
the interpreter gives it, with the frame. The objects its parameters and variables hold are let go of when it returns, in the order the frame would
let go of them (MS-VBAL §5.3.1.10), and the object a function returns is held until the caller's statement is over. The activation gets the frame
the interpreter would have made as soon as anything needs it: an error, a break or a `Stop`, a statement the interpreter runs, an edit made while a
call waits, or the call stack an error's trace or a debugger reads.

No procedure runs compiled during an analysis. Under a debugger, every procedure gets its frame when it is called, and compiled code writes its
variables into its frame before each call, so the debugger sees every activation while the program waits.

## Parameters passed by reference

A `ByRef` parameter is a second name for its caller's variable (MS-VBAL §5.3.1.11) in either engine. Compiled code holds a `ByRef` parameter, and every
variable it passes `ByRef`, in a cell for the whole activation, and the activation's frame holds the same cell. So what the callee writes, the caller reads.
The same is true when either is handed to the interpreter, when a debugger reads or assigns the variable, and when the same variable is passed to two
parameters. A parameter bound to something other than a variable's cell, such as a field of a record or an element of an array, is the interpreter's from the start.

A variable that outlives the activation (a `Static`, a field of `Me`, a variable of a module) is given by the cell the object or the session keeps it in,
when it is of a scalar type, a `String` of variable length, a record or an array. An array of fixed bounds is given to an array parameter the same way as
a resizable one, and no array is copied. Only VBA code reads a cell: when the member the call invokes is one of a referenced library, the interpreter makes a call that gives such a `String`, record or array, or an array of fixed bounds, by reference.

`VarPtr` of a `ByRef` parameter of a scalar type, a `String` or a record that is given a variable is the address of that variable, in either engine.

An element of an array passed `ByRef` is the exception when its type is the parameter's own scalar type (`Byte`, `Integer`, `Long`, `LongLong`, `Single`, `Double` or
`Boolean`) and the callee is a procedure of a module that can only be seen through its own variables: its instructions are assignments, branches, loops and
exits over its parameters and variables, and it calls nothing and reads no array, field, object or `Variant`. Compiled code finds the element once, before the
call, and gives the callee a cell holding it. When the callee returns or fails, compiled code writes what the cell holds to that element, as found, even when the
callee changed a variable of the subscript. The interpreter makes the call instead when the callee does more, under a debugger, when a subscript calls, and
when the same element is given to two parameters.

A `Variant` parameter bound to a variable of another type is a second name for that variable, and reads as a `Variant` that holds its value. Compiled
code reads it so when the variable is a `String` of variable length or has a scalar type: as an argument of the standard library's functions
(`IsObject`, `VarType`) and in what it assigns (`K = Key`). Bound to a variable of any other type, it is the interpreter's.

## The semantics are the interpreter's

Compiled code evaluates an expression exactly as the interpreter evaluates it on payloads. It calls the same operations, in
`RDCore.Runtime.Compiled`:

- `PayloadOperations`: the integer operations, the comparisons, the logical operators and the exact conversions. Each returns a status: `Ok`, `Overflow`,
  `DivisionByZero` or `Decline`.
- `Extended`: an arithmetic operation of a `Single`, a `Double` or a `Date`, which MS-VBA computes in the x87's 80-bit format and rounds where the value is
  stored (MS-VBAL §5.6.9.3). Compiled code holds a value of the 80-bit format as the sum of two `Double`s, and rounds each result to 64 bits as the x87
  does. Where the rounding is not certain, or the value is out of range for two `Double`s, it computes the operation in the 80-bit format. The result is the same.
- `VariantOperations`: a `Variant` read and written where its frame keeps it, and an operation with a `Variant` operand, worked out for the types of the
  values its operands hold. Each calls the interpreter's own code for it. A `Variant` read as the type it is guessed to hold fails when it holds another,
  and a `Variant` written as one fails when it holds an object.
- `ObjectOperations`: the reference an object variable holds, read where it is kept, and `Is` of two of them or of one and `Nothing`. A
  variable whose reference compiled code cannot read fails.
- `StringOperations`: the text a `String` variable holds, read where it is kept, two texts joined, a whole number written as text, and a text
  written as a `Let` assigns it. A `String` that ends with a lone byte fails its read. Compiled code compares two texts with the interpreter's own
  comparison of the module's mode.

When an operation fails or declines, compiled code hands the activation to the interpreter at that instruction. It writes every variable back into its
cell, the function result into its variable, the state of each `For` loop whose `For` statement ran, and the selector of each `Select Case` whose `Select`
ran, into the frame. A loop that ended keeps the end and the step it last had, as it does in the interpreter: a `Resume` can go back into it, and its `For`
statement can fail when it runs again. The interpreter then evaluates the instruction as it always does, so the error raised, its message and its location
are the interpreter's. The rest of the activation runs in the interpreter, except after a `For` or a `Select Case` statement the interpreter ran
for compiled code: compiled code goes on from there with the end and the step of the loop, or the selector, as the interpreter holds them, so its `Next`
and its `Case`s stay compiled.

A `Variant` that holds what compiled code does not evaluate is the exception: the interpreter runs that one statement, whether it assigns, tests a
condition or ends a loop, and compiled code goes on after it, as described above.

Compiled code also hands the activation to the interpreter when the program is to stop or a debugger attaches: the interpreter then breaks, or runs the activation under the debugger.
Compiled code checks for either at the back edge of each loop, after each call it makes, and after each instruction the interpreter runs for it. A break asked for
while a call or such an instruction ran is answered before the next instruction, where the interpreter answers it. A procedure called while the program
is to stop runs in the interpreter, which breaks before its first statement.

## Error handling

A procedure with an `On Error` statement is handed to the interpreter for one instruction, or one loop it runs whole, at a time:

- **An instruction that fails.** Compiled code writes its variables into the frame as above. The interpreter runs that instruction alone and gives its error to
  the activation's handler, as it gives any error, so `Err`, `Erl` and the error break of a debugger are the interpreter's. If the handler goes on with the
  activation, compiled code reads its variables back and goes on at the instruction the handler sent it to:
  - the one after the error for `On Error Resume Next`;
  - the handler's label for `On Error GoTo`.
- **An error a callee raises** goes to the handler the same way.
- **The `On Error` statements** set the policy of the activation's frame, as the interpreter does.
- **`Resume`, the `Error` statement, `On … GoTo` and `On … GoSub`** are always run by the interpreter alone, in any procedure. Compiled code goes on where
  the interpreter leaves the activation.
- **`GoSub` and `Return`** use the frame's list of the places to return to. The interpreter runs a `GoSub` that jumps from outside into a `For` loop
  that compiled code counts with a typed counter. A `Return` with no `GoSub` is error 3, which the interpreter raises.

The rest of the activation runs in the interpreter instead when any of these holds:

- the program waited while the instruction ran;
- a debugger wants the interpreter;
- the code was edited (while the program waited in a callee, the activation goes on after the call in the edited code, with its handler, its `GoSub` returns
  and its loops where they now are);
- the activation goes on inside a `For` loop whose state the frame does not have: a `GoTo`, a `GoSub` or a `Resume` to a label inside a
  loop whose `For` statement never ran.

`Exit` and the end of the body clear `Err` after an error a handler caught, as in the interpreter (MS-VBAL §6.1.3.2.1).

## Implementation

|Type|Role|
|---|---|
|`ProcedureAnalysis`|Decides whether a procedure is compiled, and translates its instructions into the payload operations they are made of.|
|`ProcedureEmitter`|Writes one static method per procedure, `Run(CompiledActivation)`, with an IL label for each instruction.|
|`ProcedureCompiler`|Compiles each procedure on its first call, or after its first 30 calls when it has no loop, into a collectible assembly, and keeps the result for as long as the session's scopes are the same. The next run lets go of what was compiled for earlier scopes, and compiles into a new assembly when older code was left in the last one.|
|`RepeatedDefinitions`|Keeps the session's symbols and scopes, and so the compiled code, when a module is defined by the request that last defined it and no other symbol changed since, a module discarded in between included.|
|`CompiledActivation`|What compiled code is given: its parameters, the cells of its `ByRef` variables, its calls, the poll, the hand-over to the interpreter with what compiled code evaluated of the instruction, and `Recover`, which has the interpreter run one instruction, or a loop it runs whole.|
|`PayloadOperations`|The operations compiled code and the interpreter share.|
|`VariantOperations`|What compiled code does with a `Variant`: reads and writes it in the frame, and runs its operations through the interpreter's own code.|
|`ObjectOperations`|What compiled code does with an object variable: reads the reference it holds, and compares references with `Is`.|
|`StringOperations`|What compiled code does with a `String`: reads and writes its text where it is kept, joins two texts, and writes a whole number as text.|
|`Extended`|The floating-point arithmetic of compiled code: each 80-bit value as the sum of two `Double`s where it can be, and in the 80-bit format otherwise. The interpreter computes the same operations with `ExtendedIntermediates`.|

The IL calls only members of `RDCore.Runtime.Compiled`, and a test checks it.
