Option Strict Off
Option Infer On

Imports System.Globalization
Imports System.Linq
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports libplctag

Public Class TagInfoRec
    Public Property Name As String
    Public Property Kind As String
    Public Property Dims As String
    Public Property TypeCode As Integer
End Class

' What the bridge core needs from a PLC. Implemented by PlcClient (real controller) and EmuPlc (emulator).
Public Interface IPlcClient
    Inherits IDisposable
    Function Read(name As String, type As String, count As Integer) As Object
    Function ReadBool(name As String) As Boolean
    Sub WriteDint(name As String, value As Integer)
    Function Write(name As String, type As String, value As JsonElement, ByRef oldValue As Object) As Object
    Function Browse(Optional refresh As Boolean = False) As List(Of TagInfoRec)
    Function ResolveType(name As String, explicitType As String) As String
End Interface

' Thin, thread-safe wrapper over libplctag for Logix (ab_eip).
' Types: bool sint usint int uint dint udint lint real lreal string raw
Public Class PlcClient
    Implements IPlcClient

    Private ReadOnly _gateway As String
    Private ReadOnly _path As String
    Private ReadOnly _timeout As TimeSpan
    Private ReadOnly _lock As New Object()
    Private ReadOnly _tags As New Dictionary(Of String, Tag)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly _types As New Dictionary(Of String, TagInfoRec)(StringComparer.OrdinalIgnoreCase)
    Private _lastBrowse As DateTime = DateTime.MinValue

    Public Sub New(gateway As String, path As String, timeoutMs As Integer)
        _gateway = gateway
        _path = path
        _timeout = TimeSpan.FromMilliseconds(timeoutMs)
    End Sub

    Private Function NewTag(name As String, count As Integer) As Tag
        Dim t As New Tag() With {
            .Name = name,
            .Gateway = _gateway,
            .Path = _path,
            .PlcType = PlcType.ControlLogix,
            .Protocol = Protocol.ab_eip,
            .Timeout = _timeout
        }
        If count > 1 Then t.ElementCount = count
        Try
            t.Initialize()
        Catch
            t.Dispose()
            Throw
        End Try
        Return t
    End Function

    ' Cached tag handle; first use does a read so the type is known before any write.
    Private Function GetTag(name As String, count As Integer) As Tag
        Dim key = name & "|" & count.ToString()
        Dim t As Tag = Nothing
        If _tags.TryGetValue(key, t) Then Return t
        t = NewTag(name, count)
        Try
            t.Read()
        Catch
            t.Dispose()
            Throw
        End Try
        _tags(key) = t
        Return t
    End Function

    Private Sub DropTag(name As String, count As Integer)
        Dim key = name & "|" & count.ToString()
        Dim t As Tag = Nothing
        If _tags.TryGetValue(key, t) Then
            _tags.Remove(key)
            Try
                t.Dispose()
            Catch
            End Try
        End If
    End Sub

    Public Shared Function ElemSize(type As String) As Integer
        Select Case type
            Case "bool", "sint", "usint" : Return 1
            Case "int", "uint" : Return 2
            Case "dint", "udint", "real" : Return 4
            Case "lint", "lreal" : Return 8
            Case "string" : Return 88
            Case Else : Throw New ArgumentException("unsupported type '" & type & "'")
        End Select
    End Function

    ' ---------------- read ----------------
    Public Function Read(name As String, type As String, count As Integer) As Object Implements IPlcClient.Read
        If count < 1 Then count = 1
        If type = "bool" AndAlso count > 1 Then Throw New ArgumentException("bool arrays not supported - read the words as udint")
        SyncLock _lock
            Dim t = GetTag(name, count)
            Try
                t.Read()
            Catch
                DropTag(name, count)
                Throw
            End Try
            If type = "raw" Then Return Convert.ToHexString(t.GetBuffer())
            Return Snapshot(t, type, count)
        End SyncLock
    End Function

    Public Function ReadBool(name As String) As Boolean Implements IPlcClient.ReadBool
        SyncLock _lock
            Dim t = GetTag(name, 1)
            Try
                t.Read()
                Return t.GetBit(0)
            Catch
                DropTag(name, 1)
                Throw
            End Try
        End SyncLock
    End Function

    Public Sub WriteDint(name As String, value As Integer) Implements IPlcClient.WriteDint
        SyncLock _lock
            Dim t = GetTag(name, 1)
            Try
                t.SetInt32(0, value)
                t.Write()
            Catch
                DropTag(name, 1)
                Throw
            End Try
        End SyncLock
    End Sub

    Private Shared Function Snapshot(t As Tag, type As String, count As Integer) As Object
        If count <= 1 Then Return GetVal(t, type, 0)
        Dim sz = ElemSize(type)
        Dim lst As New List(Of Object)
        For i = 0 To count - 1
            lst.Add(GetVal(t, type, i * sz))
        Next
        Return lst
    End Function

    Private Shared Function GetVal(t As Tag, type As String, off As Integer) As Object
        Select Case type
            Case "bool" : Return t.GetBit(0)
            Case "sint" : Return CInt(t.GetInt8(off))
            Case "usint" : Return CInt(t.GetUInt8(off))
            Case "int" : Return CInt(t.GetInt16(off))
            Case "uint" : Return CInt(t.GetUInt16(off))
            Case "dint" : Return t.GetInt32(off)
            Case "udint" : Return CLng(t.GetUInt32(off))
            Case "lint" : Return t.GetInt64(off)
            Case "real"
                Dim f As Single = t.GetFloat32(off)
                Return Double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
            Case "lreal" : Return t.GetFloat64(off)
            Case "string" : Return t.GetString(off)
            Case Else : Throw New ArgumentException("unsupported type '" & type & "'")
        End Select
    End Function

    ' ---------------- write (read old -> write -> read back) ----------------
    Public Function Write(name As String, type As String, value As JsonElement, ByRef oldValue As Object) As Object Implements IPlcClient.Write
        Dim isArr = (value.ValueKind = JsonValueKind.Array)
        Dim count = If(isArr, value.GetArrayLength(), 1)
        If count < 1 Then Throw New ArgumentException("empty array")
        If type = "bool" AndAlso count > 1 Then Throw New ArgumentException("bool arrays not supported")
        Dim sz = ElemSize(type)
        SyncLock _lock
            Dim t = GetTag(name, count)
            Try
                t.Read()
                oldValue = Snapshot(t, type, count)
                If isArr Then
                    Dim i = 0
                    For Each e In value.EnumerateArray()
                        SetVal(t, type, i * sz, e)
                        i += 1
                    Next
                Else
                    SetVal(t, type, 0, value)
                End If
                t.Write()
                t.Read()
                Return Snapshot(t, type, count)
            Catch
                DropTag(name, count)
                Throw
            End Try
        End SyncLock
    End Function

    Private Shared Sub SetVal(t As Tag, type As String, off As Integer, v As JsonElement)
        Select Case type
            Case "bool" : t.SetBit(0, ToBool(v))
            Case "sint" : t.SetInt8(off, CSByte(ToLong(v)))
            Case "usint" : t.SetUInt8(off, CByte(ToLong(v)))
            Case "int" : t.SetInt16(off, CShort(ToLong(v)))
            Case "uint" : t.SetUInt16(off, CUShort(ToLong(v)))
            Case "dint" : t.SetInt32(off, CInt(ToLong(v)))
            Case "udint" : t.SetUInt32(off, CUInt(ToLong(v)))
            Case "lint" : t.SetInt64(off, ToLong(v))
            Case "real" : t.SetFloat32(off, CSng(ToDbl(v)))
            Case "lreal" : t.SetFloat64(off, ToDbl(v))
            Case "string" : t.SetString(off, v.GetString())
            Case Else : Throw New ArgumentException("unsupported type '" & type & "'")
        End Select
    End Sub

    Private Shared Function ToBool(v As JsonElement) As Boolean
        Select Case v.ValueKind
            Case JsonValueKind.True : Return True
            Case JsonValueKind.False : Return False
            Case JsonValueKind.Number : Return v.GetDouble() <> 0
            Case JsonValueKind.String
                Dim s = v.GetString().Trim().ToLowerInvariant()
                If s = "1" OrElse s = "true" OrElse s = "on" Then Return True
                If s = "0" OrElse s = "false" OrElse s = "off" Then Return False
        End Select
        Throw New ArgumentException("not a bool: " & v.GetRawText())
    End Function

    Private Shared Function ToLong(v As JsonElement) As Long
        If v.ValueKind = JsonValueKind.Number Then
            Dim l As Long
            If v.TryGetInt64(l) Then Return l
            Dim d = v.GetDouble()
            If d = Math.Truncate(d) Then Return CLng(d)
            Throw New ArgumentException("not an integer: " & v.GetRawText())
        End If
        If v.ValueKind = JsonValueKind.String Then Return Long.Parse(v.GetString(), CultureInfo.InvariantCulture)
        Throw New ArgumentException("not a number: " & v.GetRawText())
    End Function

    Private Shared Function ToDbl(v As JsonElement) As Double
        If v.ValueKind = JsonValueKind.Number Then Return v.GetDouble()
        If v.ValueKind = JsonValueKind.String Then Return Double.Parse(v.GetString(), CultureInfo.InvariantCulture)
        Throw New ArgumentException("not a number: " & v.GetRawText())
    End Function

    ' ---------------- browse (@tags) ----------------
    Public Function Browse(Optional refresh As Boolean = False) As List(Of TagInfoRec) Implements IPlcClient.Browse
        SyncLock _lock
            If refresh OrElse _types.Count = 0 Then
                _types.Clear()
                _lastBrowse = DateTime.Now
                For Each ti In BrowseScope("")
                    If ti.Name.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) Then
                        Try
                            For Each pt In BrowseScope(ti.Name)
                                pt.Name = ti.Name & "." & pt.Name
                                _types(pt.Name) = pt
                            Next
                        Catch
                            ' program with no readable tags - skip
                        End Try
                    Else
                        _types(ti.Name) = ti
                    End If
                Next
            End If
            Return _types.Values.ToList()
        End SyncLock
    End Function

    ' @tags entry: u32 id, u16 type, u16 elemLen, u32 dims[3], u16 nameLen, name
    Private Function BrowseScope(scope As String) As List(Of TagInfoRec)
        Dim res As New List(Of TagInfoRec)
        Dim buf As Byte()
        Using t = NewTag(If(scope = "", "@tags", scope & ".@tags"), 1)
            t.Read()
            buf = t.GetBuffer()
        End Using
        Dim pos = 0
        While pos + 22 <= buf.Length
            Dim typ As Integer = BitConverter.ToUInt16(buf, pos + 4)
            Dim d0 = BitConverter.ToUInt32(buf, pos + 8)
            Dim d1 = BitConverter.ToUInt32(buf, pos + 12)
            Dim d2 = BitConverter.ToUInt32(buf, pos + 16)
            Dim nlen As Integer = BitConverter.ToUInt16(buf, pos + 20)
            If pos + 22 + nlen > buf.Length Then Exit While
            Dim nm = System.Text.Encoding.ASCII.GetString(buf, pos + 22, nlen)
            pos += 22 + nlen
            If (typ And &H1000) <> 0 Then Continue While
            If nm.StartsWith("__") Then Continue While
            If nm.StartsWith("Map:") OrElse nm.StartsWith("Task:") OrElse nm.StartsWith("Cxn:") OrElse nm.StartsWith("Routine:") Then Continue While
            Dim nd = (typ >> 13) And 3
            Dim dims = ""
            If nd >= 1 Then dims = d0.ToString()
            If nd >= 2 Then dims &= "," & d1.ToString()
            If nd >= 3 Then dims &= "," & d2.ToString()
            res.Add(New TagInfoRec With {.Name = nm, .Kind = KindOf(typ), .Dims = dims, .TypeCode = typ})
        End While
        Return res
    End Function

    Private Shared Function KindOf(typ As Integer) As String
        If (typ And &H8000) <> 0 Then Return "struct"
        Select Case typ And &HFF
            Case &HC1 : Return "bool"
            Case &HC2 : Return "sint"
            Case &HC3 : Return "int"
            Case &HC4 : Return "dint"
            Case &HC5 : Return "lint"
            Case &HC6 : Return "usint"
            Case &HC7 : Return "uint"
            Case &HC8 : Return "udint"
            Case &HCA : Return "real"
            Case &HCB : Return "lreal"
            Case &HD3 : Return "boolarray"
            Case Else : Return "unknown_" & (typ And &HFF).ToString("X2")
        End Select
    End Function

    ' explicit type wins; "X.5" = bit; else look up the base tag from @tags
    Public Function ResolveType(name As String, explicitType As String) As String Implements IPlcClient.ResolveType
        If Not String.IsNullOrWhiteSpace(explicitType) Then Return explicitType.Trim().ToLowerInvariant()
        If Regex.IsMatch(name, "\.\d+$") Then Return "bool"
        Dim key = Regex.Replace(name, "\[[^\]]*\]$", "")
        Browse()
        Dim ti As TagInfoRec = Nothing
        SyncLock _lock
            If Not _types.TryGetValue(key, ti) AndAlso (DateTime.Now - _lastBrowse).TotalSeconds > 5 Then
                Browse(True)   ' tag list may be stale after a download/import
                _types.TryGetValue(key, ti)
            End If
            If ti Is Nothing Then
                Throw New ArgumentException("type unknown for '" & name & "' (UDT member?) - pass ""type""")
            End If
        End SyncLock
        If ti.Kind = "struct" Then Return "raw"
        If ti.Kind = "boolarray" Then Throw New ArgumentException("BOOL[] element not supported - read the array as udint with count")
        If ti.Kind.StartsWith("unknown") Then Throw New ArgumentException("unsupported type " & ti.Kind)
        Return ti.Kind
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        SyncLock _lock
            For Each t In _tags.Values
                Try
                    t.Dispose()
                Catch
                End Try
            Next
            _tags.Clear()
        End SyncLock
    End Sub
End Class
