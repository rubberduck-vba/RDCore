VERSION 1.0 CLASS
BEGIN
  MultiUse = -1  'True
END
Attribute VB_Name = "TickSource"
' <TickSource>
Option Explicit

Public Event Tick(ByVal Number As Long)

Public Sub Run(ByVal Times As Long)
    Dim I As Long
    For I = 1 To Times
        RaiseEvent Tick(I)
    Next
End Sub
' </TickSource>
