Option Strict Off
Option Infer On

Imports System.IO
Imports System.Linq
Imports System.Text
Imports System.Text.RegularExpressions
Imports System.Xml.Linq

' Offline view of a controller L5X export: outline, routine text, search, and tag cross-reference.
' Works with a real PLC or the emulator as target; it only reads the export file.
Public Class LogicLine
    Public Owner As String       ' program name, or "AOI <name>"
    Public Routine As String
    Public Kind As String        ' RLL | ST
    Public Number As Integer     ' rung number or ST line number
    Public Text As String
    Public Comment As String
End Class

Public Class TagDef
    Public Scope As String       ' "controller" or program name
    Public Name As String
    Public DataType As String
    Public Dims As String
    Public TagType As String
    Public AliasFor As String
    Public Description As String
    Public Constant As Boolean
End Class

Public Class L5xIndex
    Public ReadOnly File As String
    Public ReadOnly Loaded As DateTime = DateTime.Now
    Public ReadOnly FileTime As DateTime
    Private ReadOnly _lines As New List(Of LogicLine)
    Private ReadOnly _tags As New List(Of TagDef)
    Private ReadOnly _outline As New Dictionary(Of String, Object)
    Private ReadOnly _tagKeys As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly _moduleNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

    ' instruction -> operand positions it writes to (0-based). Anything not listed only reads its operands.
    Private Shared ReadOnly Writers As New Dictionary(Of String, Integer())(StringComparer.OrdinalIgnoreCase) From {
        {"OTE", {0}}, {"OTL", {0}}, {"OTU", {0}}, {"ONS", {0}}, {"OSR", {0, 1}}, {"OSF", {0, 1}},
        {"TON", {0}}, {"TOF", {0}}, {"RTO", {0}}, {"CTU", {0}}, {"CTD", {0}}, {"RES", {0}},
        {"MOVE", {1}}, {"MOV", {1}}, {"CLR", {0}}, {"CPT", {0}}, {"MVM", {2}},
        {"ADD", {2}}, {"SUB", {2}}, {"MUL", {2}}, {"DIV", {2}}, {"MOD", {2}},
        {"NEG", {1}}, {"ABS", {1}}, {"TRUNC", {1}}, {"TRN", {1}}, {"SQR", {1}}, {"SQRT", {1}},
        {"COP", {1}}, {"CPS", {1}}, {"FLL", {1}}, {"GSV", {3}}, {"MSG", {0}},
        {"MSO", {1}}, {"MSF", {1}}, {"MAFR", {1}}, {"MAJ", {1}}, {"MAS", {1}}, {"MAM", {1}}, {"MAH", {1}},
        {"TONR", {0}}, {"TOFR", {0}}, {"SCL", {0}}, {"PIDE", {0}}
    }

    Public Sub New(file As String)
        If Not IO.File.Exists(file) Then Throw New FileNotFoundException("L5X not found: " & file)
        Me.File = Path.GetFullPath(file)
        FileTime = IO.File.GetLastWriteTime(file)
        Dim c = XDocument.Load(file).Root.Element("Controller")
        If c Is Nothing Then Throw New InvalidOperationException("not a controller L5X export: " & file)

        Dim progs As New List(Of Object)
        For Each px In c.Elements("Programs").Elements("Program")
            Dim pn = CStr(px.Attribute("Name"))
            Dim rts As New List(Of Object)
            For Each rx In px.Elements("Routines").Elements("Routine")
                rts.Add(AddRoutine(pn, rx))
            Next
            progs.Add(New Dictionary(Of String, Object) From {
                {"name", pn}, {"main", CStr(px.Attribute("MainRoutineName"))}, {"tags", px.Elements("Tags").Elements("Tag").Count()}, {"routines", rts}})
            AddTags(px.Element("Tags"), pn)
        Next
        Dim aois As New List(Of Object)
        For Each a In c.Elements("AddOnInstructionDefinitions").Elements("AddOnInstructionDefinition")
            Dim an = CStr(a.Attribute("Name"))
            Dim rts As New List(Of Object)
            For Each rx In a.Elements("Routines").Elements("Routine")
                rts.Add(AddRoutine("AOI " & an, rx))
            Next
            aois.Add(New Dictionary(Of String, Object) From {
                {"name", an}, {"description", Desc(a)},
                {"parameters", a.Elements("Parameters").Elements("Parameter").Where(Function(p) CStr(p.Attribute("Required")) = "true").
                    Select(Function(p) CStr(p.Attribute("Name")) & " (" & CStr(p.Attribute("Usage")) & " " & CStr(p.Attribute("DataType")) & ")").ToList()},
                {"routines", rts}})
        Next
        AddTags(c.Element("Tags"), "controller")

        For Each t In _tags
            _tagKeys.Add(t.Scope & "|" & t.Name)
        Next
        For Each m In c.Elements("Modules").Elements("Module")
            _moduleNames.Add(CStr(m.Attribute("Name")))
        Next
        _outline("file") = Me.File
        _outline("file_modified") = FileTime.ToString("yyyy-MM-dd HH:mm:ss")
        _outline("controller") = CStr(c.Attribute("Name"))
        _outline("processor") = CStr(c.Attribute("ProcessorType")) & " v" & CStr(c.Attribute("MajorRev")) & "." & CStr(c.Attribute("MinorRev"))
        _outline("tasks") = c.Elements("Tasks").Elements("Task").Select(Function(t) CObj(New Dictionary(Of String, Object) From {
            {"name", CStr(t.Attribute("Name"))}, {"type", CStr(t.Attribute("Type"))}, {"rate_ms", CStr(t.Attribute("Rate"))},
            {"programs", t.Elements("ScheduledPrograms").Elements("ScheduledProgram").Select(Function(s) CStr(s.Attribute("Name"))).ToList()}})).ToList()
        _outline("programs") = progs
        _outline("add_on_instructions") = aois
        _outline("data_types") = c.Elements("DataTypes").Elements("DataType").Select(Function(d) CStr(d.Attribute("Name"))).ToList()
        _outline("modules") = c.Elements("Modules").Elements("Module").Select(Function(m) CStr(m.Attribute("Name")) & " (" & CStr(m.Attribute("CatalogNumber")) & ")").ToList()
        _outline("controller_tags") = _tags.Where(Function(t) t.Scope = "controller").Count()
    End Sub

    Private Shared Function Desc(x As XElement) As String
        Dim d = x.Element("Description")
        Return If(d Is Nothing, "", d.Value.Trim())
    End Function

    Private Function AddRoutine(owner As String, rx As XElement) As Object
        Dim rn = CStr(rx.Attribute("Name"))
        Dim type = CStr(rx.Attribute("Type"))
        Dim n = 0
        If type = "RLL" Then
            For Each rg In rx.Descendants("Rung")
                Dim t = rg.Element("Text")
                Dim cm = rg.Element("Comment")
                Dim num As Integer
                Integer.TryParse(CStr(rg.Attribute("Number")), num)
                _lines.Add(New LogicLine With {.Owner = owner, .Routine = rn, .Kind = "RLL", .Number = num,
                    .Text = If(t Is Nothing, "", t.Value.Trim()), .Comment = If(cm Is Nothing, "", cm.Value.Trim())})
                n += 1
            Next
        ElseIf type = "ST" Then
            For Each ln In rx.Descendants("Line")
                Dim num As Integer
                Integer.TryParse(CStr(ln.Attribute("Number")), num)
                _lines.Add(New LogicLine With {.Owner = owner, .Routine = rn, .Kind = "ST", .Number = num, .Text = ln.Value.TrimEnd(), .Comment = ""})
                n += 1
            Next
        End If
        Return New Dictionary(Of String, Object) From {{"name", rn}, {"type", type}, {"lines", n}, {"description", Desc(rx)}}
    End Function

    Private Sub AddTags(tagsEl As XElement, scope As String)
        If tagsEl Is Nothing Then Return
        For Each t In tagsEl.Elements("Tag")
            _tags.Add(New TagDef With {
                .Scope = scope, .Name = CStr(t.Attribute("Name")), .DataType = CStr(t.Attribute("DataType")),
                .Dims = CStr(t.Attribute("Dimensions")), .TagType = CStr(t.Attribute("TagType")), .AliasFor = CStr(t.Attribute("AliasFor")),
                .Description = Desc(t), .Constant = (CStr(t.Attribute("Constant")) = "true")})
        Next
    End Sub

    ' scope Nothing = controller scope (a module name also counts: Module:I.Data is module data, not a tag in the export)
    Public Function TagExists(scope As String, name As String) As Boolean
        If scope Is Nothing Then Return _tagKeys.Contains("controller|" & name) OrElse _moduleNames.Contains(name)
        Return _tagKeys.Contains(scope & "|" & name)
    End Function

    Public Function ControllerTagNames() As List(Of String)
        Return _tags.Where(Function(t) t.Scope = "controller").Select(Function(t) t.Name).ToList()
    End Function

    Public Function Outline() As Dictionary(Of String, Object)
        Return New Dictionary(Of String, Object)(_outline)
    End Function

    Private Shared Function LineObj(l As LogicLine, Optional access As String = Nothing) As Object
        Dim d As New Dictionary(Of String, Object) From {{"in", l.Owner & "/" & l.Routine}, {"n", l.Number}, {"text", l.Text}}
        If l.Comment <> "" Then d("comment") = l.Comment
        If access IsNot Nothing Then d("access") = access
        Return d
    End Function

    Public Function Routine(owner As String, name As String, from As Integer, count As Integer) As Dictionary(Of String, Object)
        Dim sel = _lines.Where(Function(l) l.Routine.Equals(name, StringComparison.OrdinalIgnoreCase) AndAlso
                                   (String.IsNullOrEmpty(owner) OrElse l.Owner.Equals(owner, StringComparison.OrdinalIgnoreCase) OrElse l.Owner.Equals("AOI " & owner, StringComparison.OrdinalIgnoreCase))).ToList()
        If sel.Count = 0 Then Throw New ArgumentException("no routine '" & name & "'" & If(String.IsNullOrEmpty(owner), "", " in " & owner) & " (see project_outline)")
        Dim owners = sel.Select(Function(l) l.Owner).Distinct().ToList()
        If owners.Count > 1 Then Throw New ArgumentException("routine '" & name & "' exists in: " & String.Join(", ", owners) & " - pass ""program""")
        Dim part = sel.Skip(Math.Max(0, from)).Take(If(count <= 0, 60, Math.Min(count, 400))).ToList()
        Return New Dictionary(Of String, Object) From {
            {"in", owners(0) & "/" & name}, {"type", sel(0).Kind}, {"total", sel.Count}, {"from", Math.Max(0, from)}, {"returned", part.Count},
            {"lines", part.Select(Function(l)
                                      Dim d As New Dictionary(Of String, Object) From {{"n", l.Number}, {"text", l.Text}}
                                      If l.Comment <> "" Then d("comment") = l.Comment
                                      Return CObj(d)
                                  End Function).ToList()}}
    End Function

    Public Function Find(pattern As String, owner As String, limit As Integer, inComments As Boolean) As Dictionary(Of String, Object)
        Dim rx As New Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2))
        Dim hits = _lines.Where(Function(l) (String.IsNullOrEmpty(owner) OrElse l.Owner.Equals(owner, StringComparison.OrdinalIgnoreCase) OrElse l.Owner.Equals("AOI " & owner, StringComparison.OrdinalIgnoreCase)) AndAlso
                                    (rx.IsMatch(l.Text) OrElse (inComments AndAlso rx.IsMatch(l.Comment)))).ToList()
        If limit <= 0 Then limit = 40
        Dim resp As New Dictionary(Of String, Object) From {{"count", hits.Count}}
        If hits.Count > limit Then resp("truncated") = True
        resp("matches") = hits.Take(limit).Select(Function(l) LineObj(l)).ToList()
        Return resp
    End Function

    ' Flatten a parsed rung into its instructions.
    Private Shared Sub Flatten(seq As List(Of RElem), into As List(Of RElem))
        For Each e In seq
            If e.Legs IsNot Nothing Then
                For Each leg In e.Legs
                    Flatten(leg, into)
                Next
            Else
                into.Add(e)
            End If
        Next
    End Sub

    Public Function Describe(name As String, limit As Integer) As Dictionary(Of String, Object)
        Dim baseName = Regex.Replace(name.Trim(), "[\.\[].*$", "")
        Dim progScope As String = Nothing
        Dim m = Regex.Match(name.Trim(), "^Program:([^.]+)\.([^.\[]+)", RegexOptions.IgnoreCase)
        If m.Success Then
            progScope = m.Groups(1).Value
            baseName = m.Groups(2).Value
        End If
        Dim defs = _tags.Where(Function(t) t.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase) AndAlso
                                   (progScope Is Nothing OrElse t.Scope.Equals(progScope, StringComparison.OrdinalIgnoreCase))).ToList()
        Dim resp As New Dictionary(Of String, Object) From {{"tag", baseName}}
        resp("definitions") = defs.Select(Function(t)
                                              Dim d As New Dictionary(Of String, Object) From {{"scope", t.Scope}, {"type", If(t.TagType = "Alias", "alias", t.DataType)}}
                                              If Not String.IsNullOrEmpty(t.Dims) Then d("dims") = t.Dims
                                              If Not String.IsNullOrEmpty(t.AliasFor) Then d("alias_for") = t.AliasFor
                                              If t.Description <> "" Then d("description") = t.Description
                                              If t.Constant Then d("constant") = True
                                              Return CObj(d)
                                          End Function).ToList()
        If defs.Count = 0 Then resp("note") = "not defined in the export (module tag, AOI parameter/local, or a typo)"
        resp("aliases_of_it") = _tags.Where(Function(t) Not String.IsNullOrEmpty(t.AliasFor) AndAlso Regex.IsMatch(t.AliasFor, "^" & Regex.Escape(baseName) & "($|[\.\[])", RegexOptions.IgnoreCase)).
                                      Select(Function(t) t.Name & " -> " & t.AliasFor).Take(50).ToList()

        ' cross-reference: whole-name matches, classified as read or write
        Dim tok As New Regex("(?<![\w.:])" & Regex.Escape(baseName) & "(?![\w:])", RegexOptions.IgnoreCase)
        Dim writes As New List(Of Object), reads As New List(Of Object)
        Dim total = 0
        If limit <= 0 Then limit = 40
        For Each l In _lines
            If Not tok.IsMatch(l.Text) Then Continue For
            If progScope IsNot Nothing AndAlso Not l.Owner.Equals(progScope, StringComparison.OrdinalIgnoreCase) Then Continue For
            total += 1
            Dim isWrite = False, isRead = False
            If l.Kind = "RLL" Then
                Try
                    Dim ins As New List(Of RElem)
                    Flatten(RungParser.Parse(l.Text), ins)
                    For Each e In ins
                        Dim w As Integer() = Nothing
                        Dim known = Writers.TryGetValue(e.Name, w)
                        For i = 0 To e.Args.Length - 1
                            If Not tok.IsMatch(e.Args(i)) Then Continue For
                            ' the tag used as an index inside the destination operand is a read
                            Dim asDest = known AndAlso w.Contains(i) AndAlso Regex.IsMatch(e.Args(i).Trim(), "^" & Regex.Escape(baseName) & "($|[\.\[])", RegexOptions.IgnoreCase)
                            If asDest Then
                                isWrite = True
                            ElseIf Not known AndAlso Not IsReadOnlyInstr(e.Name) Then
                                isWrite = True   ' add-on instruction or unknown instruction operand: may be written
                                isRead = True
                            Else
                                isRead = True
                            End If
                        Next
                    Next
                Catch
                    isRead = True
                End Try
            Else
                If Regex.IsMatch(l.Text, "(^|;|\bTHEN\b|\bELSE\b|\bDO\b|:)\s*" & Regex.Escape(baseName) & "[\w.\[\]\s+\-*,]*?(\[:=\]|:=)", RegexOptions.IgnoreCase) Then isWrite = True
                Dim rest = Regex.Replace(l.Text, "(^|;|\bTHEN\b|\bELSE\b|\bDO\b|:)\s*" & Regex.Escape(baseName) & "[\w.\[\]\s+\-*,]*?(\[:=\]|:=)", "$1 :=", RegexOptions.IgnoreCase)
                If tok.IsMatch(rest) Then isRead = True
                If Not isWrite AndAlso Not isRead Then isRead = True
            End If
            Dim acc = If(isWrite AndAlso isRead, "read+write", If(isWrite, "write", "read"))
            If isWrite Then
                If writes.Count < limit Then writes.Add(LineObj(l, acc))
            ElseIf reads.Count < limit Then
                reads.Add(LineObj(l, acc))
            End If
        Next
        resp("lines_using_it") = total
        resp("written_in") = writes
        resp("read_in") = reads
        If total > writes.Count + reads.Count Then resp("truncated") = True
        Return resp
    End Function

    Private Shared ReadOnly ReadOnlyInstr As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        "XIC", "XIO", "EQ", "EQU", "NE", "NEQ", "GT", "GRT", "GE", "GEQ", "LT", "LES", "LE", "LEQ", "LIMIT", "LIM", "CMP", "JSR", "NOP", "AFI"}
    Private Shared Function IsReadOnlyInstr(n As String) As Boolean
        Return ReadOnlyInstr.Contains(n)
    End Function
End Class
