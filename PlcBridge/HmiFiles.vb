Option Strict Off
Option Infer On

Imports System.IO
Imports System.Linq
Imports System.Text
Imports System.Text.RegularExpressions
Imports System.Xml
Imports System.Xml.Linq
Imports System.Xml.Schema

' FactoryTalk View ME file tools. Everything here reads or writes files; nothing needs View Studio
' and nothing is sent to a terminal.
'   - .MER runtime, or an application folder (GFX\*.gfx): displays and the tags they reference
'   - display XML: check against the Gfx-ME schema, lint, check tags against the PLC export, save with a batch-import wrapper

' Minimal read-only OLE2 compound file reader (.MER, .gfx, .mal are all compound files).
Public Class Cfb
    Private Const FreeSect As UInteger = &HFFFFFFFAUI
    Private ReadOnly _d As Byte()
    Private ReadOnly _ss As Integer
    Private ReadOnly _mss As Integer
    Private ReadOnly _cutoff As UInteger
    Private _fat As UInteger()
    Private _miniFat As UInteger()
    Private _miniStream As Byte()
    Private ReadOnly _start As New Dictionary(Of String, UInteger)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly _size As New Dictionary(Of String, UInteger)(StringComparer.OrdinalIgnoreCase)
    Public ReadOnly Paths As New List(Of String)

    Public Shared Function IsCfb(d As Byte()) As Boolean
        Return d IsNot Nothing AndAlso d.Length >= 512 AndAlso d(0) = &HD0 AndAlso d(1) = &HCF AndAlso d(2) = &H11 AndAlso d(3) = &HE0 AndAlso
               d(4) = &HA1 AndAlso d(5) = &HB1 AndAlso d(6) = &H1A AndAlso d(7) = &HE1
    End Function

    Private Function U16(o As Integer) As Integer
        Return BitConverter.ToUInt16(_d, o)
    End Function
    Private Function U32(o As Integer) As UInteger
        Return BitConverter.ToUInt32(_d, o)
    End Function
    Private Function SecOff(s As UInteger) As Long
        Return (CLng(s) + 1) * _ss
    End Function

    Public Sub New(data As Byte())
        If Not IsCfb(data) Then Throw New InvalidDataException("not an OLE compound file")
        _d = data
        _ss = 1 << U16(30)
        _mss = 1 << U16(32)
        If _ss < 512 OrElse _ss > 65536 OrElse _mss < 8 OrElse _mss > _ss Then Throw New InvalidDataException("bad compound file header")
        Dim dirStart = U32(48)
        _cutoff = U32(56)
        Dim miniFatStart = U32(60)
        Dim difat = U32(68)

        Dim fatSectors As New List(Of UInteger)
        For i = 0 To 108
            Dim s = U32(76 + 4 * i)
            If s < FreeSect Then fatSectors.Add(s)
        Next
        Dim guard = 0
        While difat < FreeSect AndAlso guard < 10000
            Dim off = SecOff(difat)
            If off + _ss > _d.Length Then Exit While
            For i = 0 To _ss \ 4 - 2
                Dim s = BitConverter.ToUInt32(_d, CInt(off) + 4 * i)
                If s < FreeSect Then fatSectors.Add(s)
            Next
            difat = BitConverter.ToUInt32(_d, CInt(off) + _ss - 4)
            guard += 1
        End While
        Dim per = _ss \ 4
        _fat = New UInteger(fatSectors.Count * per - 1) {}
        For k = 0 To fatSectors.Count - 1
            Dim off = SecOff(fatSectors(k))
            If off + _ss > _d.Length Then Continue For
            Buffer.BlockCopy(_d, CInt(off), _fat, k * per * 4, _ss)
        Next

        Dim dir = Chain(dirStart, -1)
        Dim n = dir.Length \ 128
        If n = 0 Then Throw New InvalidDataException("compound file has no directory")
        _miniStream = Chain(BitConverter.ToUInt32(dir, 116), CLng(BitConverter.ToUInt32(dir, 120)))
        Dim mf = Chain(miniFatStart, -1)
        _miniFat = New UInteger(mf.Length \ 4 - 1) {}
        Buffer.BlockCopy(mf, 0, _miniFat, 0, _miniFat.Length * 4)

        ' walk the directory tree (siblings are a binary tree, children hang off storages)
        Dim seen As New HashSet(Of UInteger)
        Dim stack As New Stack(Of Tuple(Of UInteger, String))
        stack.Push(Tuple.Create(BitConverter.ToUInt32(dir, 76), ""))
        While stack.Count > 0
            Dim it = stack.Pop()
            Dim id = it.Item1
            If id >= n OrElse Not seen.Add(id) Then Continue While
            Dim o = CInt(id) * 128
            Dim nameLen = BitConverter.ToUInt16(dir, o + 64)
            Dim name = If(nameLen >= 2 AndAlso nameLen <= 64, Encoding.Unicode.GetString(dir, o, nameLen - 2), "")
            Dim type = dir(o + 66)
            Dim path = it.Item2 & name
            stack.Push(Tuple.Create(BitConverter.ToUInt32(dir, o + 68), it.Item2))
            stack.Push(Tuple.Create(BitConverter.ToUInt32(dir, o + 72), it.Item2))
            If type = 1 Then
                stack.Push(Tuple.Create(BitConverter.ToUInt32(dir, o + 76), path & "/"))
            ElseIf type = 2 Then
                _start(path) = BitConverter.ToUInt32(dir, o + 116)
                _size(path) = BitConverter.ToUInt32(dir, o + 120)
                Paths.Add(path)
            End If
        End While
        Paths.Sort(StringComparer.OrdinalIgnoreCase)
    End Sub

    Private Function Chain(start As UInteger, size As Long) As Byte()
        Using ms As New MemoryStream()
            Dim s = start
            Dim guard = 0
            While s < FreeSect AndAlso guard <= _fat.Length
                Dim off = SecOff(s)
                If off >= _d.Length Then Exit While
                ms.Write(_d, CInt(off), CInt(Math.Min(_ss, _d.Length - off)))
                If s >= _fat.Length Then Exit While
                s = _fat(s)
                guard += 1
            End While
            Dim b = ms.ToArray()
            If size >= 0 AndAlso b.Length > size Then Array.Resize(b, CInt(size))
            Return b
        End Using
    End Function

    Public Function Read(path As String) As Byte()
        Dim st As UInteger
        If Not _start.TryGetValue(path, st) Then Throw New FileNotFoundException("no stream '" & path & "'")
        Dim size = _size(path)
        If size >= _cutoff Then Return Chain(st, size)
        Using ms As New MemoryStream()
            Dim s = st
            Dim guard = 0
            While s < FreeSect AndAlso guard <= _miniFat.Length
                Dim off = CLng(s) * _mss
                If off >= _miniStream.Length Then Exit While
                ms.Write(_miniStream, CInt(off), CInt(Math.Min(_mss, _miniStream.Length - off)))
                If s >= _miniFat.Length Then Exit While
                s = _miniFat(s)
                guard += 1
            End While
            Dim b = ms.ToArray()
            If b.Length > size Then Array.Resize(b, CInt(size))
            Return b
        End Using
    End Function
End Class

Public Class HmiSource
    Public Name As String            ' e.g. Gfx/01_MAIN
    Public Kind As String            ' display | global | alarms | other
    Public Tags As New SortedSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Public [Error] As String
End Class

Public Class HmiFile
    Public ReadOnly File As String
    Public ReadOnly FileTime As DateTime
    Public ReadOnly Kind As String   ' runtime (.mer) | application folder
    Public ReadOnly Sources As New List(Of HmiSource)
    Public ReadOnly Shortcuts As New List(Of String)

    ' [Shortcut]Tag, [Shortcut]Tag.Member[3], [Shortcut]Program:Name.Tag
    Public Shared ReadOnly TagRx As New Regex("\[([A-Za-z0-9_]+)\]((?:Program:[A-Za-z0-9_]+\.)?[A-Za-z_][A-Za-z0-9_]*(?:\[\d+(?:,\d+)*\]|\.[A-Za-z0-9_]+)*)", RegexOptions.Compiled)

    ' Rockwell's LZSS framing: blocks of u32 length, 4 header bytes, then flag-word coded data.
    Public Shared Function Decompress(data As Byte()) As Byte()
        Dim out(Math.Max(1024, data.Length * 4)) As Byte
        Dim n = 0
        Dim p = 0
        Dim total = data.Length
        While p + 8 <= total
            Dim clen = CLng(BitConverter.ToUInt32(data, p))
            If clen < 4 OrElse p + 4 + clen > total Then Exit While
            Dim q = p + 8
            Dim endQ = CInt(p + 4 + clen)
            While q + 2 <= endQ
                Dim flags As Integer = BitConverter.ToUInt16(data, q)
                q += 2
                For i = 0 To 15
                    If q >= endQ Then Exit For
                    If (flags And (1 << i)) <> 0 Then
                        If q + 2 > endQ Then Exit For
                        Dim b0 As Integer = data(q), b1 As Integer = data(q + 1)
                        q += 2
                        Dim len = (b0 And 15) + 1
                        Dim off = b1 Or ((b0 >> 4) << 8)
                        If off = 0 OrElse off > n Then Throw New InvalidDataException("bad LZSS match")
                        If n + len >= out.Length Then Array.Resize(out, out.Length * 2 + len)
                        Dim s = n - off
                        For k = 0 To len - 1
                            out(n) = out(s + k)
                            n += 1
                        Next
                    Else
                        If n + 1 >= out.Length Then Array.Resize(out, out.Length * 2)
                        out(n) = data(q)
                        n += 1
                        q += 1
                    End If
                Next
            End While
            p = endQ
        End While
        Array.Resize(out, n)
        Return out
    End Function

    ' A stream as its real bytes: already a compound file, or LZSS-compressed, or plain.
    Private Shared Function Unpack(raw As Byte()) As Byte()
        If Cfb.IsCfb(raw) Then Return raw
        Try
            Dim u = Decompress(raw)
            If u.Length > 0 Then Return u
        Catch
        End Try
        Return raw
    End Function

    Private Shared Sub ScanText(b As Byte(), into As SortedSet(Of String))
        If b.Length < 4 Then Return
        ' UTF-16 strings may start on either byte alignment; ASCII covers the XML streams
        For Each txt In New String() {Encoding.Unicode.GetString(b), Encoding.Unicode.GetString(b, 1, b.Length - 1), Encoding.Latin1.GetString(b)}
            For Each m As Match In TagRx.Matches(txt)
                into.Add(Trimmed(txt, m))
            Next
        Next
    End Sub

    ' Binary strings are length-prefixed and the next field can start with a digit or letter
    ' ("[SC]Tag" + "8"). When the character before a match is a count shorter than the match, cut to it.
    Private Shared Function Trimmed(txt As String, m As Match) As String
        If m.Index = 0 Then Return m.Value
        Dim n = AscW(txt(m.Index - 1))
        If n < 4 OrElse n >= m.Length Then Return m.Value
        Dim cut = m.Value.Substring(0, n)
        Dim m2 = TagRx.Match(cut)
        Return If(m2.Success AndAlso m2.Length = n, cut, m.Value)
    End Function

    Private Shared Sub ScanBytes(raw As Byte(), into As SortedSet(Of String))
        Dim u = Unpack(raw)
        If Cfb.IsCfb(u) Then
            Dim inner As New Cfb(u)
            For Each p In inner.Paths
                If p.StartsWith("ls0000", StringComparison.OrdinalIgnoreCase) OrElse p.EndsWith("Cache", StringComparison.OrdinalIgnoreCase) OrElse p = "CacheTables" Then Continue For
                ScanText(inner.Read(p), into)
            Next
        Else
            ScanText(u, into)
        End If
    End Sub

    Private Shared Function KindOf(path As String) As String
        Dim p = path.Replace("\"c, "/"c).ToLowerInvariant()
        If p.EndsWith(".gfx") Then Return "display"
        If p.EndsWith(".ggfx") Then Return "global"
        If p.Contains("m_alarms/") OrElse p.EndsWith(".mal") Then Return "alarms"
        Return "other"
    End Function

    Private Sub Add(path As String, raw As Byte())
        Dim s As New HmiSource With {.Name = Regex.Replace(path, "\.(gfx|ggfx)$", "", RegexOptions.IgnoreCase), .Kind = KindOf(path)}
        Try
            ScanBytes(raw, s.Tags)
        Catch ex As Exception
            s.Error = ex.Message
        End Try
        If s.Kind = "other" AndAlso s.Tags.Count = 0 AndAlso s.Error Is Nothing Then Return
        Sources.Add(s)
    End Sub

    Public Sub New(path As String)
        Dim skipDirs = New String() {"images/", "cache/", "ftdlocal/", "tag/", "rslinx enterprise/"}
        If Directory.Exists(path) OrElse path.EndsWith(".med", StringComparison.OrdinalIgnoreCase) Then
            Dim root = If(Directory.Exists(path), path, IO.Path.GetDirectoryName(path))
            File = IO.Path.GetFullPath(root)
            FileTime = Directory.GetLastWriteTime(root)
            Kind = "application folder"
            Dim found = 0
            For Each f In Directory.GetFiles(root, "*.*", SearchOption.AllDirectories)
                Dim rel = f.Substring(root.Length).TrimStart("\"c, "/"c).Replace("\"c, "/"c)
                Dim low = rel.ToLowerInvariant()
                If low.StartsWith("runtimegfx/") OrElse low.StartsWith("images/") OrElse low.StartsWith("tag/") Then Continue For
                If Not (low.EndsWith(".gfx") OrElse low.EndsWith(".ggfx") OrElse low.EndsWith(".mal") OrElse low.StartsWith("macros/") OrElse low.StartsWith("par/")) Then Continue For
                Add(rel, IO.File.ReadAllBytes(f))
                If IO.File.GetLastWriteTime(f) > FileTime Then FileTime = IO.File.GetLastWriteTime(f)
                found += 1
            Next
            If found = 0 Then Throw New InvalidDataException("no displays (GFX\*.gfx) under " & root)
        Else
            If Not IO.File.Exists(path) Then Throw New FileNotFoundException("HMI file not found: " & path)
            File = IO.Path.GetFullPath(path)
            FileTime = IO.File.GetLastWriteTime(path)
            Dim data = IO.File.ReadAllBytes(path)
            If data.Length > 6 AndAlso data(0) = &H37 AndAlso data(1) = &H7A AndAlso data(2) = &HBC AndAlso data(3) = &HAF Then
                Throw New InvalidDataException(".APA archives are 7-Zip containers and are not read here. Use the .MER, or the application folder, instead.")
            End If
            If Not Cfb.IsCfb(data) Then Throw New InvalidDataException("not a FactoryTalk View ME runtime (.MER): " & path)
            Kind = "runtime (.mer)"
            Dim c As New Cfb(data)
            For Each p In c.Paths
                Dim low = p.ToLowerInvariant()
                If low.EndsWith("/shortcuts.xml") Then
                    Try
                        Dim x = Unpack(c.Read(p))
                        Dim txt = If(x.Length > 2 AndAlso x(0) = &HFF AndAlso x(1) = &HFE, Encoding.Unicode.GetString(x, 2, x.Length - 2), Encoding.UTF8.GetString(x))
                        For Each m As Match In Regex.Matches(txt, "<shortcut\b[^>]*\bname=""([^""]+)""", RegexOptions.IgnoreCase)
                            If Not Shortcuts.Contains(m.Groups(1).Value) Then Shortcuts.Add(m.Groups(1).Value)
                        Next
                    Catch
                    End Try
                End If
                If skipDirs.Any(Function(s) low.StartsWith(s)) OrElse low.EndsWith(".med") OrElse low.EndsWith(".bmp") OrElse Not p.Contains("/") Then Continue For
                Add(p, c.Read(p))
            Next
        End If
    End Sub

    Public Function AllTags() As Dictionary(Of String, List(Of String))
        Dim d As New Dictionary(Of String, List(Of String))(StringComparer.OrdinalIgnoreCase)
        For Each s In Sources
            For Each t In s.Tags
                Dim l As List(Of String) = Nothing
                If Not d.TryGetValue(t, l) Then
                    l = New List(Of String)
                    d(t) = l
                End If
                l.Add(s.Name)
            Next
        Next
        Return d
    End Function
End Class

Public Class HmiTools
    ' "[SC]Program:P01.Tag.Member[3]" -> scope "P01", base "Tag".   "[SC]Tag.5" -> scope Nothing, base "Tag"
    Public Shared Sub SplitTag(tag As String, ByRef scope As String, ByRef baseName As String)
        Dim t = tag.Substring(tag.IndexOf("]"c) + 1)
        scope = Nothing
        Dim m = Regex.Match(t, "^Program:([A-Za-z0-9_]+)\.(.*)$", RegexOptions.IgnoreCase)
        If m.Success Then
            scope = m.Groups(1).Value
            t = m.Groups(2).Value
        End If
        baseName = Regex.Replace(t, "[\.\[].*$", "")
    End Sub

    Public Shared Function Outline(h As HmiFile) As Dictionary(Of String, Object)
        Dim all = h.AllTags()
        Dim list = Function(kind As String) h.Sources.Where(Function(s) s.Kind = kind).Select(
            Function(s)
                Dim d As New Dictionary(Of String, Object) From {{"name", s.Name}, {"tags", s.Tags.Count}}
                If s.Error IsNot Nothing Then d("error") = s.Error
                Return CObj(d)
            End Function).ToList()
        Return New Dictionary(Of String, Object) From {
            {"file", h.File}, {"file_modified", h.FileTime.ToString("yyyy-MM-dd HH:mm:ss")}, {"kind", h.Kind},
            {"shortcuts", h.Shortcuts},
            {"shortcuts_used", all.Keys.Select(Function(t) t.Substring(1, t.IndexOf("]"c) - 1)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()},
            {"unique_tag_references", all.Count},
            {"displays", list("display")}, {"global_objects", list("global")}, {"alarms", list("alarms")}, {"other_streams_with_tags", list("other")},
            {"note", "Tag references are found by pattern in the binary; display names, captions, colours and navigation are not decoded here."}
        }
    End Function

    Public Shared Function Tags(h As HmiFile, display As String, filter As String, limit As Integer) As Dictionary(Of String, Object)
        Dim rx = If(String.IsNullOrEmpty(filter), Nothing, New Regex(filter, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)))
        Dim all = h.AllTags()
        Dim sel = all.Where(Function(kv) (rx Is Nothing OrElse rx.IsMatch(kv.Key)) AndAlso
                                (String.IsNullOrEmpty(display) OrElse kv.Value.Any(Function(n) n.Equals(display, StringComparison.OrdinalIgnoreCase) OrElse n.EndsWith("/" & display, StringComparison.OrdinalIgnoreCase)))).
                      OrderBy(Function(kv) kv.Key, StringComparer.OrdinalIgnoreCase).ToList()
        If Not String.IsNullOrEmpty(display) AndAlso Not h.Sources.Any(Function(s) s.Name.Equals(display, StringComparison.OrdinalIgnoreCase) OrElse s.Name.EndsWith("/" & display, StringComparison.OrdinalIgnoreCase)) Then
            Throw New ArgumentException("no display '" & display & "' (see hmi_outline)")
        End If
        If limit <= 0 Then limit = 200
        Dim resp As New Dictionary(Of String, Object) From {{"count", sel.Count}}
        If sel.Count > limit Then resp("truncated") = True
        resp("tags") = sel.Take(limit).Select(Function(kv) CObj(New Dictionary(Of String, Object) From {{"tag", kv.Key}, {"used_in", kv.Value}})).ToList()
        Return resp
    End Function

    ' Every HMI tag reference whose base tag is not in the PLC export, and HMI_* PLC tags no screen uses.
    Public Shared Function Check(h As HmiFile, ix As L5xIndex) As Dictionary(Of String, Object)
        Dim all = h.AllTags()
        Dim missing As New List(Of Object)
        Dim usedBases As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        Dim checkedN = 0
        For Each kv In all.OrderBy(Function(k) k.Key, StringComparer.OrdinalIgnoreCase)
            Dim scope As String = Nothing, baseName As String = Nothing
            SplitTag(kv.Key, scope, baseName)
            checkedN += 1
            If scope Is Nothing Then usedBases.Add(baseName)
            If Not ix.TagExists(scope, baseName) Then
                missing.Add(New Dictionary(Of String, Object) From {{"tag", kv.Key}, {"used_in", kv.Value}})
            End If
        Next
        Dim unused = ix.ControllerTagNames().Where(Function(n) n.StartsWith("HMI_", StringComparison.OrdinalIgnoreCase) AndAlso Not usedBases.Contains(n)).
                        OrderBy(Function(n) n, StringComparer.OrdinalIgnoreCase).ToList()
        Return New Dictionary(Of String, Object) From {
            {"hmi_file", h.File}, {"hmi_modified", h.FileTime.ToString("yyyy-MM-dd HH:mm:ss")},
            {"plc_export", ix.File}, {"plc_export_modified", ix.FileTime.ToString("yyyy-MM-dd HH:mm:ss")},
            {"tag_references_checked", checkedN},
            {"missing_in_plc_export_count", missing.Count}, {"missing_in_plc_export", missing.Take(200).ToList()},
            {"plc_hmi_tags_no_screen_uses_count", unused.Count}, {"plc_hmi_tags_no_screen_uses", unused.Take(200).ToList()},
            {"note", "Only the base tag name is checked, not members or array bounds. 'No screen uses' means no direct reference; a tag reached only through an alias or built in an expression at run time will be listed. Both files are snapshots: compare their dates."}
        }
    End Function

    ' ---------------- display XML ----------------
    Private Shared Function LoadSchema(xsdPath As String, ByRef note As String) As XmlSchemaSet
        Dim errs As New List(Of String)
        Dim build = Function(text As String) As XmlSchemaSet
                        Dim ss As New XmlSchemaSet()
                        AddHandler ss.ValidationEventHandler, Sub(s, e) errs.Add(e.Message)
                        Using sr As New StringReader(text)
                            ss.Add(Nothing, XmlReader.Create(sr))
                        End Using
                        ss.Compile()
                        Return ss
                    End Function
        Dim raw = File.ReadAllText(xsdPath)
        Try
            Dim s1 = build(raw)
            If errs.Count = 0 Then Return s1
        Catch
        End Try
        ' Rockwell's schema writes Latin-1 letter ranges as \xNN, which is not legal XSD regex. Substitute the letters.
        errs.Clear()
        Dim fixedText = Regex.Replace(raw, "\\x([0-9A-Fa-f]{2})", Function(m) ChrW(Convert.ToInt32(m.Groups(1).Value, 16)).ToString())
        Dim s2 = build(fixedText)
        note = "schema pattern escapes (\xNN) were replaced by their characters so the schema would compile"
        Return s2
    End Function

    Public Shared Function XmlCheck(xmlText As String, sourceName As String, schemaDirs As IEnumerable(Of String), ix As L5xIndex) As Dictionary(Of String, Object)
        Dim resp As New Dictionary(Of String, Object) From {{"file", sourceName}}
        Dim problems As New List(Of String)
        Dim warnings As New List(Of String)
        Dim doc As XDocument
        Try
            doc = XDocument.Parse(xmlText, LoadOptions.SetLineInfo)
        Catch ex As XmlException
            resp("ok") = False
            resp("well_formed") = False
            resp("problems") = New List(Of String) From {"not well-formed XML: " & ex.Message}
            Return resp
        End Try
        resp("well_formed") = True
        If doc.Root.Name.LocalName <> "gfx" Then problems.Add("root element is <" & doc.Root.Name.LocalName & ">, expected <gfx>")

        ' schema
        Dim xsi As XNamespace = "http://www.w3.org/2001/XMLSchema-instance"
        Dim schemaName = CStr(doc.Root.Attribute(xsi + "noNamespaceSchemaLocation"))
        If String.IsNullOrEmpty(schemaName) Then
            warnings.Add("no xsi:noNamespaceSchemaLocation on <gfx>: schema validation skipped")
            resp("schema") = "none named"
        Else
            Dim xsd = schemaDirs.Where(Function(d) Not String.IsNullOrEmpty(d)).Select(Function(d) Path.Combine(d, Path.GetFileName(schemaName))).FirstOrDefault(Function(f) File.Exists(f))
            If xsd Is Nothing Then
                warnings.Add("schema " & schemaName & " not found (looked in: " & String.Join("; ", schemaDirs.Where(Function(d) Not String.IsNullOrEmpty(d))) & "): validation skipped")
                resp("schema") = schemaName & " (not found)"
            Else
                Try
                    Dim note As String = Nothing
                    Dim ss = LoadSchema(xsd, note)
                    Dim n = 0
                    doc.Validate(ss, Sub(s, e)
                                         n += 1
                                         If n <= 30 Then problems.Add("schema: line " & e.Exception.LineNumber.ToString() & ": " & e.Message)
                                     End Sub)
                    resp("schema") = xsd
                    resp("schema_errors") = n
                    If note IsNot Nothing Then resp("schema_note") = note
                Catch ex As Exception
                    warnings.Add("schema " & xsd & " could not be used (" & ex.Message & "): validation skipped")
                    resp("schema") = schemaName & " (unusable)"
                End Try
            End If
        End If

        ' lint: rules learned from real imports
        Dim objects = doc.Root.Descendants().Where(Function(e) e.Attribute("name") IsNot Nothing AndAlso e.Attribute("left") IsNot Nothing AndAlso e.Attribute("top") IsNot Nothing).ToList()
        For Each g In objects.GroupBy(Function(e) CStr(e.Attribute("name")), StringComparer.OrdinalIgnoreCase).Where(Function(x) x.Count() > 1)
            problems.Add("duplicate object name '" & g.Key & "' (" & g.Count().ToString() & " times)")
        Next
        Dim tags As New SortedSet(Of String)(StringComparer.OrdinalIgnoreCase)
        For Each a In doc.Root.Descendants().Attributes()
            Dim v = a.Value
            If Not HmiFile.TagRx.IsMatch(v) Then Continue For
            For Each m As Match In HmiFile.TagRx.Matches(v)
                tags.Add(m.Value)
            Next
            Dim line = DirectCast(a.Parent, IXmlLineInfo).LineNumber
            Dim an = a.Name.LocalName
            If an = "expression" OrElse an = "caption" Then
                ' every tag reference must sit inside { }
                Dim stripped = Regex.Replace(v, "\{[^{}]*\}", "")
                If HmiFile.TagRx.IsMatch(stripped) Then problems.Add("line " & line.ToString() & ": tag reference not wrapped in { } in " & an & "=""" & If(v.Length > 80, v.Substring(0, 80) & "...", v) & """")
            End If
        Next
        For Each c In doc.Root.Descendants("multistateIndicator").Descendants("connection")
            If CStr(c.Attribute("name")) = "Value" Then problems.Add("line " & DirectCast(c, IXmlLineInfo).LineNumber.ToString() & ": multistateIndicator connection must be named ""Indicator"", not ""Value"" (it imports with no tag attached)")
        Next
        For Each e In doc.Root.Descendants().Where(Function(x) x.Attribute("setLastStateId") IsNot Nothing)
            Dim v As Integer
            If Integer.TryParse(CStr(e.Attribute("setLastStateId")), v) AndAlso v < 2 Then problems.Add("line " & DirectCast(e, IXmlLineInfo).LineNumber.ToString() & ": setLastStateId must be 2 or more (a two-state indicator needs a third, unreachable state)")
        Next

        resp("objects") = objects.GroupBy(Function(e) e.Name.LocalName).OrderBy(Function(g) g.Key).ToDictionary(Function(g) g.Key, Function(g) CObj(g.Count()))
        resp("tag_references") = tags.Count
        If ix IsNot Nothing Then
            Dim missing As New List(Of String)
            For Each t In tags
                Dim scope As String = Nothing, baseName As String = Nothing
                SplitTag(t, scope, baseName)
                If Not ix.TagExists(scope, baseName) Then missing.Add(t)
            Next
            resp("plc_export") = ix.File
            resp("tags_missing_in_plc_export") = missing
            If missing.Count > 0 Then warnings.Add(missing.Count.ToString() & " tag reference(s) are not in the PLC export")
        Else
            warnings.Add("no PLC export configured (project.l5x): tag references not checked")
        End If
        resp("problems") = problems
        resp("warnings") = warnings
        resp("ok") = (problems.Count = 0)
        Return resp
    End Function
End Class
