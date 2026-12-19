Attribute VB_Name = "Calls"
Option Explicit
' Calls: to a procedure of the workspace, to the members of an object, and to the standard library.

' <Add>
Private Function Add(ByVal A As Long, ByVal B As Long) As Long
    Add = A + B
End Function
' </Add>

' <BenchRecursion>
Private Function Fib(ByVal N As Long) As Long
    If N < 2 Then
        Fib = N
    Else
        Fib = Fib(N - 1) + Fib(N - 2)
    End If
End Function

' recursion: Fib(25) is 242,785 calls, each of which is short, so the case measures what an activation costs.
Public Sub BenchRecursion()
    Dim S As Long
    S = Fib(25)
End Sub
' </BenchRecursion>

' <BenchProcedureCalls>
Public Sub BenchProcedureCalls()
    Dim I As Long
    Dim S As Long
    For I = 1 To 100000
        S = Add(I, 1)
    Next
End Sub
' </BenchProcedureCalls>

' <BenchByRefCalls>
Private Sub Increment(ByRef N As Long)
    N = N + 1
End Sub

' a variable of the caller passed by reference, and assigned through the parameter.
Public Sub BenchByRefCalls()
    Dim I As Long
    Dim S As Long
    For I = 1 To 100000
        Increment S
    Next
End Sub
' </BenchByRefCalls>

' <BenchClassMemberCalls>
Public Sub BenchClassMemberCalls()
    Dim C As Counter
    Set C = New Counter
    Dim I As Long
    For I = 1 To 100000
        C.Increment
    Next
    Dim Total As Long
    Total = C.Value
End Sub
' </BenchClassMemberCalls>

' <BenchInterfaceMemberCalls>
Public Sub BenchInterfaceMemberCalls()
    Dim C As ICounter
    Set C = New InterfaceCounter
    Dim I As Long
    For I = 1 To 100000
        C.Increment
    Next
    Dim Total As Long
    Total = C.Value
End Sub
' </BenchInterfaceMemberCalls>

' <BenchStandardLibraryCalls>
Public Sub BenchStandardLibraryCalls()
    Dim I As Long
    Dim N As Long
    For I = 1 To 100000
        N = Len(CStr(I)) + CLng(I)
    Next
End Sub
' </BenchStandardLibraryCalls>

' <BenchFactoryCalls>
' a factory method off a class's default instance: a new object on every call, given its state by the factory.
Public Sub BenchFactoryCalls()
    Dim G As Gadget
    Dim I As Long
    For I = 1 To 100000
        Set G = Gadget.Create(I)
    Next
End Sub
' </BenchFactoryCalls>

' <BenchDefaultInstanceCalls>
' a member called on the default instance itself.
Public Sub BenchDefaultInstanceCalls()
    Dim I As Long
    Dim S As Long
    For I = 1 To 100000
        S = Gadget.Twice(I)
    Next
End Sub
' </BenchDefaultInstanceCalls>

' <BenchSiblingCalls>
' a member that calls a private member of its own class by its bare name, which is a call on the current instance.
Public Sub BenchSiblingCalls()
    Dim G As Gadget
    Set G = Gadget.Create(3)
    Dim I As Long
    Dim S As Long
    For I = 1 To 100000
        S = G.Scaled(2)
    Next
End Sub
' </BenchSiblingCalls>

' <BenchRaiseEvent>
' an event with an argument, raised by one object and handled by another.
Public Sub BenchRaiseEvent()
    Dim Listener As TickListener
    Set Listener = New TickListener
    Listener.Listen 100000
End Sub
' </BenchRaiseEvent>

' <BenchBangAccess>
' an item of a collection by its key, with the ! operator.
Public Sub BenchBangAccess()
    Dim Prices As Collection
    Set Prices = New Collection
    Prices.Add 0.75, "Apple"
    Prices.Add 0.5, "Pear"
    Dim Total As Double
    Dim I As Long
    For I = 1 To 50000
        Total = Total + Prices!Apple + Prices!Pear
    Next
End Sub
' </BenchBangAccess>

' <BenchFactoryWithFields>
' a factory method that gives the new object a String and an object, which it keeps.
Public Sub BenchFactoryWithFields()
    Dim Owner As Counter
    Set Owner = New Counter
    Dim T As Ticket
    Dim I As Long
    For I = 1 To 50000
        Set T = Ticket.Create("Open", Owner)
    Next
End Sub
' </BenchFactoryWithFields>
