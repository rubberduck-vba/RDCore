Attribute VB_Name = "Arrays"
Option Explicit
' Writing every element of an array, then reading every element back.
' 30000 elements: the size the recorded baselines were measured with.

' <Declarations>
Private Const Size As Long = 30000

Private Type OrderLine
    Quantity As Long
    Price As Double
    Total As Double
End Type
' </Declarations>

' <BenchArrayFillAndSum>
Public Sub BenchArrayFillAndSum()
    Dim Values(1 To Size) As Long
    Dim I As Long
    Dim S As Double
    For I = 1 To Size
        Values(I) = I
    Next
    For I = 1 To Size
        S = S + Values(I)
    Next
End Sub
' </BenchArrayFillAndSum>

' <BenchVariantArray2D>
' What a macro does with the values of a range: a 2-D Variant array, every element read and written back doubled. Here the array is a variable of its own.
Public Sub BenchVariantArray2D()
    Dim Values() As Variant
    ReDim Values(1 To Size \ 100, 1 To 100)
    Dim R As Long
    Dim C As Long
    For R = 1 To Size \ 100
        For C = 1 To 100
            Values(R, C) = R + C
        Next
    Next
    For R = 1 To Size \ 100
        For C = 1 To 100
            Values(R, C) = Values(R, C) * 2
        Next
    Next
End Sub
' </BenchVariantArray2D>

' <BenchVariantHeldArray2D>
' The same, with the array held in a Variant: what V = Range(...).Value gives.
Public Sub BenchVariantHeldArray2D()
    Dim Values() As Variant
    ReDim Values(1 To Size \ 100, 1 To 100)
    Dim R As Long
    Dim C As Long
    For R = 1 To Size \ 100
        For C = 1 To 100
            Values(R, C) = R + C
        Next
    Next
    Dim V As Variant
    V = Values
    For R = 1 To Size \ 100
        For C = 1 To 100
            V(R, C) = V(R, C) * 2
        Next
    Next
End Sub
' </BenchVariantHeldArray2D>

' <BenchRecordArray>
' the lines of an order in an array of records: every line filled, then totalled from its own fields.
Public Sub BenchRecordArray()
    Dim Lines() As OrderLine
    ReDim Lines(1 To Size)
    Dim I As Long
    For I = 1 To Size
        Lines(I).Quantity = I Mod 10 + 1
        Lines(I).Price = I * 0.25
    Next
    Dim Total As Double
    For I = 1 To Size
        Lines(I).Total = Lines(I).Quantity * Lines(I).Price
        Total = Total + Lines(I).Total
    Next
End Sub
' </BenchRecordArray>

' <BenchRecordCopy>
' the lines of an order copied whole: from one array to another, out to a record, and back into the first array.
Public Sub BenchRecordCopy()
    Dim Lines() As OrderLine
    Dim Copies() As OrderLine
    ReDim Lines(1 To Size)
    ReDim Copies(1 To Size)
    Dim Line As OrderLine
    Dim I As Long
    For I = 1 To Size
        Lines(I).Quantity = I Mod 10 + 1
        Copies(I) = Lines(I)
        Line = Copies(I)
        Line.Total = Line.Quantity * 2
        Lines(I) = Line
    Next
End Sub
' </BenchRecordCopy>

' <BenchRecordElementArgument>
Private Sub Price(ByRef Line As OrderLine)
    Line.Total = Line.Quantity * Line.Price
End Sub

' each line of an order passed by reference to a procedure that writes one of its fields.
Public Sub BenchRecordElementArgument()
    Dim Lines() As OrderLine
    ReDim Lines(1 To Size)
    Dim I As Long
    For I = 1 To Size
        Lines(I).Quantity = I Mod 10 + 1
        Lines(I).Price = 0.25
        Price Lines(I)
    Next
End Sub
' </BenchRecordElementArgument>

' <BenchObjectArray>
' 1000 objects in an array of their class, and 100 passes that read two fields of each.
Public Sub BenchObjectArray()
    Dim Points() As Point
    ReDim Points(1 To 1000)
    Dim I As Long
    For I = 1 To 1000
        Set Points(I) = New Point
        Points(I).X = I
        Points(I).Y = 2 * I
    Next
    Dim Pass As Long
    Dim S As Long
    For Pass = 1 To 100
        S = 0
        For I = 1 To 1000
            S = S + Points(I).X + Points(I).Y
        Next
    Next
End Sub
' </BenchObjectArray>

' <BenchArrayElementByRef>
Private Sub Bump(ByRef X As Long)
    X = X + 1
End Sub

' each element of an array passed by reference to a procedure that adds one to its parameter, in 10 passes, and the elements summed.
Public Sub BenchArrayElementByRef()
    Dim Values(1 To Size) As Long
    Dim Pass As Long
    Dim I As Long
    For Pass = 1 To 10
        For I = 1 To Size
            Bump Values(I)
        Next
    Next
    Dim S As Long
    For I = 1 To Size
        S = S + Values(I)
    Next
End Sub
' </BenchArrayElementByRef>
