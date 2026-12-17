VERSION 1.0 CLASS
BEGIN
  MultiUse = -1  'True
END
Attribute VB_Name = "Ticket"
Attribute VB_PredeclaredId = True
' <Ticket>
Option Explicit

Private mTitle As String
Private mOwner As Counter

Public Function Create(ByVal Title As String, ByVal Owner As Counter) As Ticket
    Dim Result As Ticket
    Set Result = New Ticket
    Result.Title = Title
    Set Result.Owner = Owner
    Set Create = Result
End Function

Public Property Get Title() As String
    Title = mTitle
End Property

Friend Property Let Title(ByVal Value As String)
    mTitle = Value
End Property

Public Property Get Owner() As Counter
    Set Owner = mOwner
End Property

Friend Property Set Owner(ByVal Value As Counter)
    Set mOwner = Value
End Property
' </Ticket>
