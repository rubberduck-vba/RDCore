Attribute VB_Name = "DeclareCases"
Option Explicit
'  Native functions called through Declare statements, one case for each way an argument crosses to native code: a loop of calls timed as a whole,
'  every run in microseconds: "Declare.Case|us;us;...". Each case makes one call untimed first, and checks its result, so a wrong result raises instead
'  of becoming a figure. 64-bit only: on 32-bit there are no cases.
' <Declarations>
#If Win64 Then
Private Declare PtrSafe Function QueryPerformanceCounter Lib "kernel32" (ByRef C As Currency) As Long
Private Declare PtrSafe Function QueryPerformanceFrequency Lib "kernel32" (ByRef F As Currency) As Long
Private Declare PtrSafe Function GetTickCount64 Lib "kernel32" () As LongLong
Private Declare PtrSafe Function lstrlenA Lib "kernel32" (ByVal S As String) As Long
Private Declare PtrSafe Sub RtlMoveMemory Lib "kernel32" (ByRef Destination As Any, ByRef Source As Any, ByVal Length As LongPtr)

Private Freq As Currency
#End If
' </Declarations>

#If Win64 Then
' <Since>
Private Function Since(ByVal T0 As Currency) As Long
    Dim T1 As Currency
    QueryPerformanceCounter T1
    Since = CLng((T1 - T0) / Freq * 1000000#)
End Function
' </Since>

' <NoArguments>
'  no argument and a scalar result: what any call costs.
Private Function NoArguments(ByVal Calls As Long, ByVal Runs As Long) As String
    Dim I As Long, Run As Long, T0 As Currency, Ticks As LongLong, Us As String
    If GetTickCount64() <= 0 Then Err.Raise 5, "Declare.NoArguments", "GetTickCount64 returned no time"
    For Run = 1 To Runs
        QueryPerformanceCounter T0
        For I = 1 To Calls
            Ticks = GetTickCount64()
        Next
        Us = Us & CStr(Since(T0)) & ";"
    Next
    NoArguments = "Declare.NoArguments|" & Us & vbLf
End Function
' </NoArguments>

' <ByRefScalar>
'  a scalar passed by reference, which the function writes.
Private Function ByRefScalar(ByVal Calls As Long, ByVal Runs As Long) As String
    Dim I As Long, Run As Long, T0 As Currency, C As Currency, Us As String
    QueryPerformanceCounter C
    If C <= 0 Then Err.Raise 5, "Declare.ByRefScalar", "QueryPerformanceCounter wrote no count"
    For Run = 1 To Runs
        QueryPerformanceCounter T0
        For I = 1 To Calls
            QueryPerformanceCounter C
        Next
        Us = Us & CStr(Since(T0)) & ";"
    Next
    ByRefScalar = "Declare.ByRefScalar|" & Us & vbLf
End Function
' </ByRefScalar>

' <StringArgument>
'  a String passed by value, as a VBA program passes one: made ANSI for the call, and written back after it.
Private Function StringArgument(ByVal Calls As Long, ByVal Runs As Long) As String
    Dim I As Long, Run As Long, T0 As Currency, S As String, Length As Long, Us As String
    S = String$(64, "a")
    If lstrlenA(S) <> Len(S) Then Err.Raise 5, "Declare.StringArgument", "lstrlenA did not read the String"
    For Run = 1 To Runs
        QueryPerformanceCounter T0
        For I = 1 To Calls
            Length = lstrlenA(S)
        Next
        Us = Us & CStr(Since(T0)) & ";"
    Next
    StringArgument = "Declare.StringArgument|" & Us & vbLf
End Function
' </StringArgument>

' <ByteArray>
'  two Byte arrays of Size bytes passed As Any by their first element: the function reads one whole (Source) and writes the other (Destination).
Private Function ByteArray(ByVal Size As Long, ByVal Calls As Long, ByVal Runs As Long) As String
    Dim I As Long, Run As Long, T0 As Currency, A() As Byte, B() As Byte, Us As String
    ReDim A(0 To Size - 1)
    ReDim B(0 To Size - 1)
    For I = 0 To Size - 1
        B(I) = (I Mod 255) + 1
    Next
    RtlMoveMemory A(0), B(0), Size
    If A(Size - 1) <> B(Size - 1) Then Err.Raise 5, "Declare.ByteArray" & Size, "RtlMoveMemory did not copy the array"
    For Run = 1 To Runs
        QueryPerformanceCounter T0
        For I = 1 To Calls
            RtlMoveMemory A(0), B(0), Size
        Next
        Us = Us & CStr(Since(T0)) & ";"
    Next
    ByteArray = "Declare.ByteArray" & Size & "|" & Us & vbLf
End Function
' </ByteArray>
#End If

' <RunDeclareCases>
Public Function RunDeclareCases(ByVal Runs As Long) As String
#If Win64 Then
    QueryPerformanceFrequency Freq
    RunDeclareCases = NoArguments(1000, Runs) & ByRefScalar(1000, Runs) & StringArgument(1000, Runs) _
        & ByteArray(16, 1000, Runs) & ByteArray(4096, 100, Runs)
#End If
End Function
' </RunDeclareCases>
