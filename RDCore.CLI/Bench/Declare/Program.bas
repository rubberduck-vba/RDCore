Attribute VB_Name = "Program"
Option Explicit

' <Main>
'  the Declare cases, as the harness of rdc bench-msvba runs them in MS-VBA: a case whose check fails is said as a case that raised.
Public Sub Main()
    On Error GoTo Failed
    Debug.Print RunDeclareCases(CLng(Command$))
    Exit Sub
Failed:
    Debug.Print Err.Source & "|error " & Err.Number & " " & Err.Description
End Sub
' </Main>
