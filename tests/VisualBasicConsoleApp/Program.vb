Imports System.Diagnostics
Imports System.Threading.Tasks

Module Program

    Sub Main()
        Dim order As New Order With {.Id = 42, .Customer = "Ada"}
        For count = 1 To 3
            order.Total(count, {10, 20, 30})
        Next
        Capture(5)
        WaitAsync(7).Wait()
        Dim kept As Exception = Nothing
        Try
            Throw New InvalidOperationException("caught")
        Catch
            Console.WriteLine(kept)
        End Try
    End Sub

    Private Sub Capture(factor As Integer)
        Dim offset = 2
        Dim multiply = Function(value As Integer)
                           Dim product = value * factor + offset
                           Return product
                       End Function
        Console.WriteLine(multiply(3))
    End Sub

    Private Async Function WaitAsync(seconds As Integer) As Task
        Dim before = seconds + 1
        Await Task.Yield()
        Console.WriteLine(before)
    End Function

End Module

<DebuggerDisplay("Order {Id} {If(Customer Is Nothing, ""nobody"", Customer)}")>
Public Class Order
    Public Property Id As Integer
    Public Property Customer As String
    Private ReadOnly secret As String = "hidden"

    Default Public ReadOnly Property Item(index As Integer) As String
        Get
            Return "item " & index
        End Get
    End Property

    Public Function Total(count As Integer, numbers As Integer()) As Integer
        Static calls As Integer
        calls += 1
        Dim sum = numbers(0) + count
        Dim size As New Size With {.Width = 4}
        Return sum
    End Function
End Class

Public Structure Size
    Private stored As Integer
    Public Property Width As Integer
        Get
            Return stored
        End Get
        Set(value As Integer)
            stored = Math.Abs(value)
        End Set
    End Property
End Structure
