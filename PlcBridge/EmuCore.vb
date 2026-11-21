Option Strict Off
Option Infer On

Imports System.Globalization
Imports System.Linq
Imports System.Text
Imports System.Xml.Linq

' ---------------------------------------------------------------------------------------------
' PLC emulator, part 1: tag memory, L5X loader, tag paths, expressions.
' This is an approximation of a Logix controller, not a copy of one. See README "Emulator".
' ---------------------------------------------------------------------------------------------

' One tag, member or array element.
Public Class Node
    Public T As String = "DINT"      ' data type name, upper case. "DYN" = untyped (module data we have no definition for)
    Public K As Integer              ' 0 atomic, 1 structure, 2 array
    Public V As Double               ' atomic value (BOOL = 0/1)
    Public M As Dictionary(Of String, Node)
    Public E As List(Of Node)
    Public ET As String              ' array element type
    Public Dims As Integer()
    Public Dyn As Boolean            ' members / elements are created on first use
    Public Aux As Long               ' timers: last tick (ms)
    Public Flag As Boolean           ' timers: was timing last scan; MSG: pending; AOI instance: prescan done
End Class

Public Structure Ref
    Public N As Node
    Public Bit As Integer            ' -1 = whole value
    Public Arr As Node               ' parent array when N is an element
    Public Idx As Integer
End Structure

' Value in an expression. K: 0 bool, 1 integer, 2 real.
Public Structure Val
    Public D As Double
    Public K As Byte
    Public Sub New(d As Double, k As Byte)
        Me.D = d
        Me.K = k
    End Sub
End Structure

Public Class MemberDef
    Public Name As String
    Public Type As String
    Public Dims As Integer()
    Public Def As XElement
End Class

Public Class ParamDef
    Public Name As String
    Public Usage As String           ' Input | Output | InOut
    Public Type As String
End Class

Public Class TypeDef
    Public Name As String
    Public Members As New List(Of MemberDef)
    Public IsAoi As Boolean
    Public Open As Boolean           ' built-in type we only partly describe: unknown members appear on first use
    Public Required As New List(Of ParamDef)                 ' call arguments after the instance tag, in order
    Public Routines As New Dictionary(Of String, EmuRoutine)(StringComparer.OrdinalIgnoreCase)
End Class

Public Class EmuRoutine
    Public Name As String
    Public IsSt As Boolean
    Public Rungs As New List(Of List(Of RElem))
    Public Stmts As List(Of Stmt)
End Class

Public Class EmuProgram
    Public Name As String
    Public Main As String
    Public Tags As New Dictionary(Of String, Node)(StringComparer.OrdinalIgnoreCase)
    Public Aliases As New Dictionary(Of String, CPath)(StringComparer.OrdinalIgnoreCase)
    Public Routines As New Dictionary(Of String, EmuRoutine)(StringComparer.OrdinalIgnoreCase)
End Class

Public Class EmuTask
    Public Name As String
    Public Periodic As Boolean
    Public RateMs As Double
    Public NextDue As Long
    Public Programs As New List(Of String)
End Class

Public Class Frame
    Public Def As TypeDef
    Public Inst As Node
    Public InOut As New Dictionary(Of String, Ref)(StringComparer.OrdinalIgnoreCase)
End Class

Public Class Ctx
    Public Prog As EmuProgram
    Public Frame As Frame
    Public Brk As Boolean
    Public Ret As Boolean
    Public Depth As Integer
End Class

Public Module EmuTypes
    Public ReadOnly Inv As CultureInfo = CultureInfo.InvariantCulture
    Private ReadOnly Atomics As New HashSet(Of String) From {"BOOL", "BIT", "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT", "REAL", "LREAL", "DYN"}

    Public Function IsAtomic(t As String) As Boolean
        Return Atomics.Contains(t)
    End Function

    Private Function WrapI(d As Double, bits As Integer, signed As Boolean) As Double
        If Double.IsNaN(d) OrElse Double.IsInfinity(d) Then Return 0
        Dim r = Math.Round(d, MidpointRounding.ToEven)
        If bits >= 64 Then
            If r > 9.2233720368547758E+18 Then Return 9.2233720368547758E+18
            If r < -9.2233720368547758E+18 Then Return -9.2233720368547758E+18
            Return r
        End If
        Dim m = Math.Pow(2, bits)
        r = r - m * Math.Floor(r / m)
        If signed AndAlso r >= m / 2 Then r -= m
        Return r
    End Function

    ' Value as it would be held by a tag of type t.
    Public Function Coerce(t As String, d As Double) As Double
        Select Case t
            Case "BOOL", "BIT" : Return If(d <> 0, 1, 0)
            Case "REAL" : Return CDbl(CSng(d))
            Case "LREAL", "DYN" : Return d
            Case "SINT" : Return WrapI(d, 8, True)
            Case "INT" : Return WrapI(d, 16, True)
            Case "DINT" : Return WrapI(d, 32, True)
            Case "LINT" : Return WrapI(d, 64, True)
            Case "USINT" : Return WrapI(d, 8, False)
            Case "UINT" : Return WrapI(d, 16, False)
            Case "UDINT" : Return WrapI(d, 32, False)
            Case "ULINT" : Return WrapI(d, 64, False)
        End Select
        Return d
    End Function

    Public Function ToL(d As Double) As Long
        If Double.IsNaN(d) Then Return 0
        If d >= 9.2233720368547758E+18 Then Return Long.MaxValue
        If d <= -9.2233720368547758E+18 Then Return Long.MinValue
        Return CLng(Math.Truncate(d))
    End Function

    Public Function GetD(r As Ref) As Double
        If r.Bit >= 0 Then Return (ToL(r.N.V) >> r.Bit) And 1L
        Return r.N.V
    End Function

    Public Sub SetD(r As Ref, d As Double)
        If r.N.K <> 0 Then Throw New InvalidOperationException("cannot store a number into a structure or whole array")
        If r.Bit >= 0 Then
            Dim l = ToL(r.N.V)
            If d <> 0 Then l = l Or (1L << r.Bit) Else l = l And Not (1L << r.Bit)
            r.N.V = Coerce(r.N.T, l)
        Else
            r.N.V = Coerce(r.N.T, d)
        End If
    End Sub

    ' Kind of the value a reference yields in an expression.
    Public Function KindOf(r As Ref) As Byte
        If r.Bit >= 0 Then Return 0
        Select Case r.N.T
            Case "BOOL", "BIT" : Return 0
            Case "REAL", "LREAL" : Return 2
            Case "DYN"
                Dim v = r.N.V
                If v = 0 OrElse v = 1 Then Return 0
                Return If(v = Math.Truncate(v), CByte(1), CByte(2))
        End Select
        Return 1
    End Function

    ' L5X numbers: 12, -1.5e+001, 16#ffff_0000, 2#0101, 8#17, 1.#QNAN, 1.#INF, -1.#IND
    Public Function ParseNum(s As String) As Double
        If s Is Nothing Then Return 0
        s = s.Trim()
        If s.Length = 0 Then Return 0
        If s.Contains("#") Then
            If s.Contains(".#") Then
                If s.Contains("INF") Then Return If(s.StartsWith("-"), Double.NegativeInfinity, Double.PositiveInfinity)
                Return Double.NaN
            End If
            Dim neg = s.StartsWith("-")
            If neg Then s = s.Substring(1)
            Dim i = s.IndexOf("#"c)
            Dim b = Integer.Parse(s.Substring(0, i), Inv)
            Dim digits = s.Substring(i + 1).Replace("_", "")
            Dim v As Double = 0
            For Each ch In digits
                v = v * b + Convert.ToInt32(ch.ToString(), 16)
            Next
            Return If(neg, -v, v)
        End If
        Dim d As Double
        If Double.TryParse(s, NumberStyles.Float, Inv, d) Then Return d
        If s.Equals("true", StringComparison.OrdinalIgnoreCase) Then Return 1
        If s.Equals("false", StringComparison.OrdinalIgnoreCase) Then Return 0
        Throw New FormatException("not a number: " & s)
    End Function

    Public Function ParseDims(s As String) As Integer()
        If String.IsNullOrWhiteSpace(s) Then Return Nothing
        Dim parts = s.Split(New Char() {" "c, ","c}, StringSplitOptions.RemoveEmptyEntries).Select(Function(p) Integer.Parse(p, Inv)).Where(Function(n) n > 0).ToArray()
        Return If(parts.Length = 0, Nothing, parts)
    End Function
End Module

' ------------------------------------- lexer -------------------------------------------------
Public Class Tok
    Public Kind As Integer   ' 0 end, 1 number, 2 path/identifier, 3 keyword, 4 symbol
    Public Text As String
    Public Pos As Integer
    Public EndPos As Integer
End Class

Public Class Lexer
    Private Shared ReadOnly Keywords As New HashSet(Of String) From {
        "IF", "THEN", "ELSIF", "ELSE", "END_IF", "CASE", "OF", "END_CASE", "FOR", "TO", "BY", "DO", "END_FOR",
        "WHILE", "END_WHILE", "REPEAT", "UNTIL", "END_REPEAT", "EXIT", "RETURN", "AND", "OR", "XOR", "NOT", "MOD"}

    Public Shared Function IsIdStart(c As Char) As Boolean
        Return Char.IsLetter(c) OrElse c = "_"c
    End Function
    Public Shared Function IsIdChar(c As Char) As Boolean
        Return Char.IsLetterOrDigit(c) OrElse c = "_"c
    End Function

    ' Length of a tag path starting at i:  Name[:x[:y]] { .member | .bit | [index] }
    Public Shared Function PathEnd(s As String, i As Integer) As Integer
        Dim n = s.Length
        Dim j = i
        While j < n AndAlso IsIdChar(s(j))
            j += 1
        End While
        While j < n
            Dim c = s(j)
            If c = ":"c AndAlso j + 1 < n AndAlso IsIdChar(s(j + 1)) Then
                j += 1
                While j < n AndAlso IsIdChar(s(j))
                    j += 1
                End While
            ElseIf c = "."c AndAlso j + 1 < n AndAlso IsIdChar(s(j + 1)) Then
                j += 1
                While j < n AndAlso IsIdChar(s(j))
                    j += 1
                End While
            ElseIf c = "["c AndAlso Not (j + 2 < n AndAlso s(j + 1) = ":"c AndAlso s(j + 2) = "="c) Then
                Dim depth = 0
                While j < n
                    If s(j) = "["c Then depth += 1
                    If s(j) = "]"c Then
                        depth -= 1
                        If depth = 0 Then
                            j += 1
                            Exit While
                        End If
                    End If
                    j += 1
                End While
            Else
                Exit While
            End If
        End While
        Return j
    End Function

    Public Shared Function Lex(s As String) As List(Of Tok)
        Dim res As New List(Of Tok)
        Dim n = s.Length
        Dim i = 0
        While i < n
            Dim c = s(i)
            If Char.IsWhiteSpace(c) Then
                i += 1
                Continue While
            End If
            ' comments
            If c = "/"c AndAlso i + 1 < n AndAlso s(i + 1) = "/"c Then
                While i < n AndAlso s(i) <> vbLf AndAlso s(i) <> vbCr
                    i += 1
                End While
                Continue While
            End If
            If (c = "("c OrElse c = "/"c) AndAlso i + 1 < n AndAlso s(i + 1) = "*"c Then
                Dim close = If(c = "("c, "*)", "*/")
                Dim e = s.IndexOf(close, i + 2, StringComparison.Ordinal)
                i = If(e < 0, n, e + 2)
                Continue While
            End If
            Dim t As New Tok With {.Pos = i}
            If Char.IsDigit(c) OrElse (c = "."c AndAlso i + 1 < n AndAlso Char.IsDigit(s(i + 1))) Then
                Dim j = i
                While j < n AndAlso Char.IsDigit(s(j))
                    j += 1
                End While
                If j < n AndAlso s(j) = "#"c Then
                    j += 1
                    While j < n AndAlso (Char.IsLetterOrDigit(s(j)) OrElse s(j) = "_"c)
                        j += 1
                    End While
                Else
                    If j < n AndAlso s(j) = "."c AndAlso j + 1 < n AndAlso Char.IsDigit(s(j + 1)) Then
                        j += 1
                        While j < n AndAlso Char.IsDigit(s(j))
                            j += 1
                        End While
                    ElseIf j < n AndAlso s(j) = "."c AndAlso Not (j + 1 < n AndAlso s(j + 1) = "."c) AndAlso Not (j + 1 < n AndAlso IsIdStart(s(j + 1))) Then
                        j += 1   ' "5."
                    End If
                    If j < n AndAlso (s(j) = "e"c OrElse s(j) = "E"c) AndAlso j + 1 < n AndAlso (Char.IsDigit(s(j + 1)) OrElse ((s(j + 1) = "+"c OrElse s(j + 1) = "-"c) AndAlso j + 2 < n AndAlso Char.IsDigit(s(j + 2)))) Then
                        j += 2
                        While j < n AndAlso Char.IsDigit(s(j))
                            j += 1
                        End While
                    End If
                End If
                t.Kind = 1
                t.Text = s.Substring(i, j - i)
                i = j
            ElseIf IsIdStart(c) Then
                Dim j = i
                While j < n AndAlso IsIdChar(s(j))
                    j += 1
                End While
                Dim word = s.Substring(i, j - i).ToUpperInvariant()
                If Keywords.Contains(word) AndAlso Not (j < n AndAlso (s(j) = "."c OrElse s(j) = ":"c AndAlso j + 1 < n AndAlso IsIdChar(s(j + 1)))) Then
                    t.Kind = 3
                    t.Text = word
                Else
                    j = PathEnd(s, i)
                    t.Kind = 2
                    t.Text = s.Substring(i, j - i)
                End If
                i = j
            Else
                Dim two = If(i + 1 < n, s.Substring(i, 2), "")
                Dim four = If(i + 3 < n, s.Substring(i, 4), "")
                If four = "[:=]" Then
                    t.Text = ":="
                    i += 4
                ElseIf two = ":=" OrElse two = "<>" OrElse two = "<=" OrElse two = ">=" OrElse two = "**" OrElse two = ".." Then
                    t.Text = two
                    i += 2
                Else
                    t.Text = c.ToString()
                    i += 1
                End If
                t.Kind = 4
            End If
            t.EndPos = i
            res.Add(t)
        End While
        res.Add(New Tok With {.Kind = 0, .Text = "", .Pos = n, .EndPos = n})
        Return res
    End Function
End Class

' ------------------------------------- tag paths ---------------------------------------------
Public Class PStep
    Public Name As String            ' Nothing for an index step
    Public Idx As List(Of Expr)
    Public Bit As Integer = -1       ' numeric member = bit number
End Class

Public Class CPath
    Public Raw As String
    Public Steps As New List(Of PStep)
    Public Simple As Boolean = True  ' no computed index: the resolved reference can be cached
    Public Cached As Boolean
    Public CacheRef As Ref

    Public Shared Function Parse(s As String) As CPath
        Dim p As New CPath With {.Raw = s}
        s = s.Trim()
        Dim n = s.Length
        Dim i = 0
        While i < n
            Dim c = s(i)
            If c = "."c Then
                i += 1
            ElseIf c = "["c Then
                Dim depth = 0
                Dim j = i
                Dim parts As New List(Of String)
                Dim start = i + 1
                While j < n
                    If s(j) = "["c OrElse s(j) = "("c Then depth += 1
                    If s(j) = "]"c OrElse s(j) = ")"c Then
                        depth -= 1
                        If depth = 0 Then Exit While
                    End If
                    If s(j) = ","c AndAlso depth = 1 Then
                        parts.Add(s.Substring(start, j - start))
                        start = j + 1
                    End If
                    j += 1
                End While
                If j >= n Then Throw New FormatException("unbalanced [ in " & s)
                parts.Add(s.Substring(start, j - start))
                Dim st As New PStep With {.Idx = New List(Of Expr)}
                For Each part In parts
                    Dim ex = ExprParser.Parse(part)
                    If Not TypeOf ex Is ELit Then p.Simple = False
                    st.Idx.Add(ex)
                Next
                p.Steps.Add(st)
                i = j + 1
            ElseIf Lexer.IsIdChar(c) Then
                Dim j = i
                While j < n AndAlso (Lexer.IsIdChar(s(j)) OrElse (s(j) = ":"c AndAlso j + 1 < n AndAlso Lexer.IsIdChar(s(j + 1))))
                    j += 1
                End While
                Dim name = s.Substring(i, j - i)
                Dim st As New PStep With {.Name = name}
                Dim b As Integer
                If p.Steps.Count > 0 AndAlso Integer.TryParse(name, b) Then st.Bit = b
                p.Steps.Add(st)
                i = j
            Else
                Throw New FormatException("bad tag path '" & s & "'")
            End If
        End While
        If p.Steps.Count = 0 OrElse p.Steps(0).Name Is Nothing Then Throw New FormatException("bad tag path '" & s & "'")
        Return p
    End Function
End Class

' ------------------------------------- expressions -------------------------------------------
Public MustInherit Class Expr
    Public MustOverride Function Ev(em As Emu, c As Ctx) As Val
End Class

Public Class ELit
    Inherits Expr
    Public V As Val
    Public Overrides Function Ev(em As Emu, c As Ctx) As Val
        Return V
    End Function
End Class

Public Class EPath
    Inherits Expr
    Public P As CPath
    Public Overrides Function Ev(em As Emu, c As Ctx) As Val
        Dim r = em.Resolve(P, c)
        If r.N.K <> 0 Then Throw New InvalidOperationException("'" & P.Raw & "' is a structure or array, not a value")
        Return New Val(GetD(r), KindOf(r))
    End Function
End Class

Public Class EUn
    Inherits Expr
    Public Op As String
    Public A As Expr
    Public Overrides Function Ev(em As Emu, c As Ctx) As Val
        Dim a = Me.A.Ev(em, c)
        If Op = "-" Then Return New Val(-a.D, If(a.K = 2, CByte(2), CByte(1)))
        If a.K = 0 Then Return New Val(If(a.D <> 0, 0, 1), 0)
        Return New Val(Coerce("DINT", Not ToL(a.D)), 1)
    End Function
End Class

Public Class EBin
    Inherits Expr
    Public Op As String
    Public A As Expr
    Public B As Expr
    Public Overrides Function Ev(em As Emu, c As Ctx) As Val
        Dim a = Me.A.Ev(em, c)
        Dim b = Me.B.Ev(em, c)
        Dim real = (a.K = 2 OrElse b.K = 2)
        Dim k As Byte = If(real, CByte(2), CByte(1))
        Select Case Op
            Case "+" : Return New Val(a.D + b.D, k)
            Case "-" : Return New Val(a.D - b.D, k)
            Case "*" : Return New Val(a.D * b.D, k)
            Case "/"
                If Not real Then
                    If b.D = 0 Then Return New Val(0, 1)
                    Return New Val(Math.Truncate(a.D / b.D), 1)   ' integer operands: integer result
                End If
                Return New Val(a.D / b.D, 2)
            Case "MOD"
                If b.D = 0 Then Return New Val(0, k)
                Return New Val(a.D - b.D * Math.Truncate(a.D / b.D), k)
            Case "**" : Return New Val(Math.Pow(a.D, b.D), 2)
            Case "AND", "&", "OR", "XOR"
                If a.K = 0 AndAlso b.K = 0 Then
                    Dim x = a.D <> 0, y = b.D <> 0
                    Dim r = If(Op = "OR", x OrElse y, If(Op = "XOR", x Xor y, x AndAlso y))
                    Return New Val(If(r, 1, 0), 0)
                End If
                Dim la = ToL(a.D), lb = ToL(b.D)
                Dim lr = If(Op = "OR", la Or lb, If(Op = "XOR", la Xor lb, la And lb))
                Return New Val(Coerce("DINT", lr), 1)
        End Select
        ' comparisons: REAL operands compare at single precision, as the controller does
        Dim x1 = a.D, y1 = b.D
        If real Then
            x1 = CDbl(CSng(x1))
            y1 = CDbl(CSng(y1))
        End If
        Dim res As Boolean
        Select Case Op
            Case "=" : res = (x1 = y1)
            Case "<>" : res = (x1 <> y1)
            Case "<" : res = (x1 < y1)
            Case ">" : res = (x1 > y1)
            Case "<=" : res = (x1 <= y1)
            Case ">=" : res = (x1 >= y1)
            Case Else : Throw New InvalidOperationException("operator " & Op)
        End Select
        Return New Val(If(res, 1, 0), 0)
    End Function
End Class

Public Class EFn
    Inherits Expr
    Public Name As String
    Public Args As New List(Of Expr)
    Public Overrides Function Ev(em As Emu, c As Ctx) As Val
        Dim a = Args(0).Ev(em, c)
        Dim d = a.D
        Select Case Name
            Case "ABS" : Return New Val(Math.Abs(d), If(a.K = 2, CByte(2), CByte(1)))
            Case "TRUNC", "TRN" : Return New Val(Math.Truncate(d), 1)
            Case "SQRT", "SQR" : Return New Val(Math.Sqrt(d), 2)
            Case "SIN" : Return New Val(Math.Sin(d), 2)
            Case "COS" : Return New Val(Math.Cos(d), 2)
            Case "TAN" : Return New Val(Math.Tan(d), 2)
            Case "ASIN", "ASN" : Return New Val(Math.Asin(d), 2)
            Case "ACOS", "ACS" : Return New Val(Math.Acos(d), 2)
            Case "ATAN", "ATN" : Return New Val(Math.Atan(d), 2)
            Case "LN" : Return New Val(Math.Log(d), 2)
            Case "LOG" : Return New Val(Math.Log10(d), 2)
            Case "DEG" : Return New Val(d * 180.0 / Math.PI, 2)
            Case "RAD" : Return New Val(d * Math.PI / 180.0, 2)
        End Select
        Throw New InvalidOperationException("function " & Name)
    End Function
End Class

Public Class ExprParser
    Public Shared ReadOnly Fns As New HashSet(Of String) From {"ABS", "TRUNC", "TRN", "SQRT", "SQR", "SIN", "COS", "TAN", "ASIN", "ASN", "ACOS", "ACS", "ATAN", "ATN", "LN", "LOG", "DEG", "RAD"}
    Private ReadOnly _t As List(Of Tok)
    Public Pos As Integer

    Public Sub New(toks As List(Of Tok), pos As Integer)
        _t = toks
        Me.Pos = pos
    End Sub

    Public Shared Function Parse(s As String) As Expr
        Dim p As New ExprParser(Lexer.Lex(s), 0)
        Dim e = p.ParseExpr()
        If p.Cur.Kind <> 0 Then Throw New FormatException("unexpected '" & p.Cur.Text & "' in expression: " & s)
        Return e
    End Function

    Public ReadOnly Property Cur As Tok
        Get
            Return _t(Pos)
        End Get
    End Property

    Private Function IsOp(ParamArray ops As String()) As Boolean
        Dim c = Cur
        Return (c.Kind = 3 OrElse c.Kind = 4) AndAlso ops.Contains(c.Text)
    End Function

    Private Function Bin(sub1 As Func(Of Expr), ParamArray ops As String()) As Expr
        Dim a = sub1()
        While IsOp(ops)
            Dim op = Cur.Text
            Pos += 1
            a = New EBin With {.Op = op, .A = a, .B = sub1()}
        End While
        Return a
    End Function

    Public Function ParseExpr() As Expr
        Return Bin(AddressOf PXor, "OR")
    End Function
    Private Function PXor() As Expr
        Return Bin(AddressOf PAnd, "XOR")
    End Function
    Private Function PAnd() As Expr
        Return Bin(AddressOf PEq, "AND", "&")
    End Function
    Private Function PEq() As Expr
        Return Bin(AddressOf PRel, "=", "<>")
    End Function
    Private Function PRel() As Expr
        Return Bin(AddressOf PAdd, "<", ">", "<=", ">=")
    End Function
    Public Function PAdd() As Expr
        Return Bin(AddressOf PMul, "+", "-")
    End Function
    Private Function PMul() As Expr
        Return Bin(AddressOf PUnary, "*", "/", "MOD")
    End Function

    Public Function PUnary() As Expr
        If IsOp("-") Then
            Pos += 1
            Dim a = PUnary()
            If TypeOf a Is ELit Then
                Dim v = DirectCast(a, ELit).V
                Return New ELit With {.V = New Val(-v.D, v.K)}
            End If
            Return New EUn With {.Op = "-", .A = a}
        End If
        If IsOp("+") Then
            Pos += 1
            Return PUnary()
        End If
        If IsOp("NOT") Then
            Pos += 1
            Return New EUn With {.Op = "NOT", .A = PUnary()}
        End If
        Dim b = PPrim()
        If IsOp("**") Then
            Pos += 1
            b = New EBin With {.Op = "**", .A = b, .B = PUnary()}
        End If
        Return b
    End Function

    Private Function PPrim() As Expr
        Dim c = Cur
        If c.Kind = 1 Then
            Pos += 1
            Dim isReal = Not c.Text.Contains("#") AndAlso (c.Text.Contains(".") OrElse c.Text.Contains("e") OrElse c.Text.Contains("E"))
            Return New ELit With {.V = New Val(ParseNum(c.Text), If(isReal, CByte(2), CByte(1)))}
        End If
        If c.Kind = 4 AndAlso c.Text = "(" Then
            Pos += 1
            Dim e = ParseExpr()
            If Not (Cur.Kind = 4 AndAlso Cur.Text = ")") Then Throw New FormatException("missing )")
            Pos += 1
            Return e
        End If
        If c.Kind = 2 Then
            Pos += 1
            If Cur.Kind = 4 AndAlso Cur.Text = "(" AndAlso Fns.Contains(c.Text.ToUpperInvariant()) Then
                Pos += 1
                Dim f As New EFn With {.Name = c.Text.ToUpperInvariant()}
                f.Args.Add(ParseExpr())
                While Cur.Kind = 4 AndAlso Cur.Text = ","
                    Pos += 1
                    f.Args.Add(ParseExpr())
                End While
                If Not (Cur.Kind = 4 AndAlso Cur.Text = ")") Then Throw New FormatException("missing ) after " & f.Name)
                Pos += 1
                Return f
            End If
            Return New EPath With {.P = CPath.Parse(c.Text)}
        End If
        Throw New FormatException("unexpected '" & c.Text & "'")
    End Function
End Class
