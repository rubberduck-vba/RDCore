VERSION 1.0 CLASS
BEGIN
  MultiUse = -1  'True
END
Attribute VB_Name = "TickListener"
' <TickListener>
Option Explicit

Private WithEvents Source As TickSource
Private mTotal As Double

Public Sub Listen(ByVal Times As Long)
    Set Source = New TickSource
    Source.Run Times
End Sub

Private Sub Source_Tick(ByVal Number As Long)
    mTotal = mTotal + Number
End Sub

Public Property Get Total() As Double
    Total = mTotal
End Property
' </TickListener>
