Option Strict Off
Option Infer On

Imports System.IO
Imports System.Linq
Imports System.Text
Imports System.Text.RegularExpressions
Imports System.Xml.Linq

' Gate generator: from any Logix L5X export, write the pieces a project needs before PlcBridge may write to it.
'   <routine>_DRAFT.L5X        routine to import (Studio 5000: right-click Routines > Import Routine): arm, heartbeat watchdog,
'                              time limit, machine permit, with its tags
'   ADD_JSR_RUNG.txt           the one rung to add by hand so the routine is called
'   LLM_Bridge.xml + BatchImport_LLM_Bridge.xml   FactoryTalk View ME display: arm / disarm / permit
'   bridge.json                starting configuration for this project
'   README_GATE.txt            what to review and in what order
' Everything is a DRAFT for a controls engineer to review. Nothing here touches a controller or opens Studio 5000.
Public Class GateOptions
    Public L5x As String
    Public OutFolder As String
    Public Program As String = ""        ' blank = the program PlcBridge picks (see GateGen.Inspect)
    Public Routine As String = "B11_LLM_Bridge"
    Public RunTag As String = ""         ' BOOL that is 1 while the machine runs; blank = permit is not blocked by running
    Public PermitS As Integer = 120
    Public ArmLimitMin As Integer = 30
    Public Shortcut As String = ""       ' FactoryTalk Linx shortcut for the display; blank = controller name
    Public Gateway As String = ""        ' PLC address for bridge.json
    Public Overwrite As Boolean = False
End Class

Public Class GateGen
    Public Shared ReadOnly GateTags As String() = {"LLM_Enable", "LLM_Active", "LLM_Heartbeat", "LLM_Heartbeat_Last", "LLM_HB_Stale_TON", "LLM_Arm_TON",
                                                   "LLM_Online_Permit", "LLM_Permit_TON", "HMI_PB_LLM_Arm", "HMI_PB_LLM_Disarm", "HMI_PB_LLM_Permit"}

    Private Class Proj
        Public Doc As XDocument
        Public Ctl As XElement
        Public Name As String
        Public Revision As String
        Public Processor As String
        Public Programs As New List(Of XElement)
        Public Tags As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        Public TagTypes As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
        Public UsesNE As Boolean
    End Class

    Private Shared Function Load(file As String) As Proj
        If Not IO.File.Exists(file) Then Throw New FileNotFoundException("L5X not found: " & file)
        Dim p As New Proj
        Try
            p.Doc = XDocument.Load(file)
        Catch ex As Exception
            Throw New InvalidDataException("not a readable L5X: " & ex.Message)
        End Try
        Dim root = p.Doc.Root
        If root Is Nothing OrElse root.Name.LocalName <> "RSLogix5000Content" Then Throw New InvalidDataException("not an L5X export (root is not RSLogix5000Content)")
        If CStr(root.Attribute("TargetType")) <> "Controller" Then Throw New InvalidDataException("this L5X is a partial export (" & CStr(root.Attribute("TargetType")) & "). Export the whole controller: File > Save As > L5X.")
        p.Ctl = root.Element("Controller")
        If p.Ctl Is Nothing Then Throw New InvalidDataException("no Controller element in the L5X")
        p.Name = CStr(p.Ctl.Attribute("Name"))
        p.Revision = CStr(root.Attribute("SoftwareRevision"))
        p.Processor = CStr(p.Ctl.Attribute("ProcessorType"))
        p.Programs = p.Ctl.Elements("Programs").Elements("Program").ToList()
        For Each t In p.Ctl.Elements("Tags").Elements("Tag")
            p.Tags.Add(CStr(t.Attribute("Name")))
            p.TagTypes(CStr(t.Attribute("Name"))) = If(CStr(t.Attribute("DataType")), "")
        Next
        ' Newer Logix Designer writes NE(), older writes NEQ(). Use what this project already uses; else go by version.
        Dim ne = 0, neq = 0
        For Each tx In p.Ctl.Descendants("Text")
            Dim v = tx.Value
            If v.Contains("NEQ(") Then neq += 1
            If Regex.IsMatch(v, "(^|[^A-Z_])NE\(") Then ne += 1
        Next
        Dim major = 0
        Integer.TryParse(If(p.Revision, "0").Split("."c)(0), major)
        p.UsesNE = If(ne + neq > 0, ne >= neq, major >= 36)
        Return p
    End Function

    ' The program a gate routine belongs in: the first program scheduled in the continuous task, else the first program.
    Private Shared Function DefaultProgram(p As Proj) As String
        Dim cont = p.Ctl.Elements("Tasks").Elements("Task").FirstOrDefault(Function(t) CStr(t.Attribute("Type")) = "CONTINUOUS")
        If cont IsNot Nothing Then
            Dim sp = cont.Elements("ScheduledPrograms").Elements("ScheduledProgram").FirstOrDefault()
            If sp IsNot Nothing Then Return CStr(sp.Attribute("Name"))
        End If
        Dim first = p.Programs.FirstOrDefault()
        Return If(first Is Nothing, Nothing, CStr(first.Attribute("Name")))
    End Function

    Public Shared Function Inspect(l5x As String) As Dictionary(Of String, Object)
        Dim p = Load(l5x)
        Dim progs = p.Programs.Select(Function(g) CObj(New Dictionary(Of String, Object) From {
            {"name", CStr(g.Attribute("Name"))}, {"main_routine", CStr(g.Attribute("MainRoutineName"))},
            {"routines", g.Elements("Routines").Elements("Routine").Select(Function(r) CStr(r.Attribute("Name"))).ToList()}})).ToList()
        Dim present = GateTags.Where(Function(t) p.Tags.Contains(t)).ToList()
        ' BOOL tags that look like "the machine is running", as suggestions only
        Dim runLike = p.TagTypes.Where(Function(kv) kv.Value = "BOOL" AndAlso Regex.IsMatch(kv.Key, "(?i)(machine|system|line|auto).*(run|running|cycle)|^(run|running)_?(bit|status)?$")).
                                 Select(Function(kv) kv.Key).OrderBy(Function(n) n).Take(12).ToList()
        Return New Dictionary(Of String, Object) From {
            {"file", Path.GetFullPath(l5x)}, {"controller", p.Name}, {"processor", p.Processor}, {"software_revision", p.Revision},
            {"programs", progs}, {"suggested_program", DefaultProgram(p)},
            {"gate_tags_already_present", present}, {"has_gate", present.Contains("LLM_Enable") AndAlso present.Contains("LLM_Active")},
            {"has_machine_permit", present.Contains("LLM_Online_Permit")},
            {"run_tag_candidates", runLike},
            {"safety_tags", p.Ctl.Elements("Tags").Elements("Tag").Count(Function(t) CStr(t.Attribute("Class")) = "Safety")}
        }
    End Function

    ' ---------------- L5X pieces ----------------
    Private Shared Function X(s As String) As String
        Return System.Security.SecurityElement.Escape(s)
    End Function

    Private Shared Function BoolTag(name As String, desc As String, access As String) As String
        Return "<Tag Name=""" & name & """ TagType=""Base"" DataType=""BOOL"" Radix=""Decimal"" Constant=""false"" ExternalAccess=""" & access & """>" & vbLf &
               "<Description>" & vbLf & "<![CDATA[" & desc & "]]>" & vbLf & "</Description>" & vbLf &
               "<Data Format=""L5K"">" & vbLf & "<![CDATA[0]]>" & vbLf & "</Data>" & vbLf &
               "<Data Format=""Decorated"">" & vbLf & "<DataValue DataType=""BOOL"" Radix=""Decimal"" Value=""0""/>" & vbLf & "</Data>" & vbLf & "</Tag>" & vbLf
    End Function

    Private Shared Function DintTag(name As String, desc As String) As String
        Return "<Tag Name=""" & name & """ TagType=""Base"" DataType=""DINT"" Radix=""Decimal"" Constant=""false"" ExternalAccess=""Read/Write"">" & vbLf &
               "<Description>" & vbLf & "<![CDATA[" & desc & "]]>" & vbLf & "</Description>" & vbLf &
               "<Data Format=""L5K"">" & vbLf & "<![CDATA[0]]>" & vbLf & "</Data>" & vbLf &
               "<Data Format=""Decorated"">" & vbLf & "<DataValue DataType=""DINT"" Radix=""Decimal"" Value=""0""/>" & vbLf & "</Data>" & vbLf & "</Tag>" & vbLf
    End Function

    Private Shared Function TimerTag(name As String, desc As String, preMs As Integer) As String
        Dim pre = preMs.ToString()
        Return "<Tag Name=""" & name & """ TagType=""Base"" DataType=""TIMER"" Constant=""false"" ExternalAccess=""Read/Write"">" & vbLf &
               "<Description>" & vbLf & "<![CDATA[" & desc & "]]>" & vbLf & "</Description>" & vbLf &
               "<Data Format=""L5K"">" & vbLf & "<![CDATA[[0," & pre & ",0]]]>" & vbLf & "</Data>" & vbLf &
               "<Data Format=""Decorated"">" & vbLf & "<Structure DataType=""TIMER"">" & vbLf &
               "<DataValueMember Name=""PRE"" DataType=""DINT"" Radix=""Decimal"" Value=""" & pre & """/>" & vbLf &
               "<DataValueMember Name=""ACC"" DataType=""DINT"" Radix=""Decimal"" Value=""0""/>" & vbLf &
               "<DataValueMember Name=""EN"" DataType=""BOOL"" Value=""0""/>" & vbLf &
               "<DataValueMember Name=""TT"" DataType=""BOOL"" Value=""0""/>" & vbLf &
               "<DataValueMember Name=""DN"" DataType=""BOOL"" Value=""0""/>" & vbLf &
               "</Structure>" & vbLf & "</Data>" & vbLf & "</Tag>" & vbLf
    End Function

    Private Shared Function Rung(n As Integer, comment As String, text As String) As String
        Return "<Rung Number=""" & n.ToString() & """ Type=""N"">" & vbLf & "<Comment>" & vbLf & "<![CDATA[" & comment & "]]>" & vbLf & "</Comment>" & vbLf &
               "<Text>" & vbLf & "<![CDATA[" & text & "]]>" & vbLf & "</Text>" & vbLf & "</Rung>" & vbLf
    End Function

    Public Shared Function Rungs(o As GateOptions, usesNE As Boolean) As List(Of String())
        Dim run = If(o.RunTag, "").Trim()
        Dim r As New List(Of String())
        r.Add({"LLM BRIDGE GATE - generated by PlcBridge " & Program.Version & " on " & DateTime.Now.ToString("yyyy-MM-dd") & " - DRAFT FOR REVIEW. " &
               "PlcBridge can read any tag. It can write tags only while LLM_Active = 1, never the tags on its blocklist, and every write is logged and can be reverted. " &
               "A person arms it from the HMI; it disarms itself when the bridge stops talking or the time limit is reached.", "NOP();"})
        r.Add({"DISARM on power-up, at the time limit, when the bridge heartbeat stops, or from the HMI.",
               "[XIC(S:FS) ,XIC(LLM_Arm_TON.DN) ,XIC(LLM_HB_Stale_TON.DN) ,XIC(HMI_PB_LLM_Disarm) ]OTU(LLM_Enable);"})
        r.Add({"HEARTBEAT. PlcBridge changes LLM_Heartbeat every 500 ms, and only while an agent or operator holds its lease.",
               If(usesNE, "NE", "NEQ") & "(LLM_Heartbeat,LLM_Heartbeat_Last)MOVE(LLM_Heartbeat,LLM_Heartbeat_Last)RES(LLM_HB_Stale_TON);"})
        r.Add({"HEARTBEAT STALE after 2 s without a change. Runs all the time, so ARM cannot hold even for a moment unless the bridge is already talking.", "TON(LLM_HB_Stale_TON,?,?);"})
        r.Add({"ARMED TIME LIMIT, " & o.ArmLimitMin.ToString() & " min.", "XIC(LLM_Enable)TON(LLM_Arm_TON,?,?);"})
        r.Add({"LLM_ACTIVE = armed, heartbeat alive, not timed out. PlcBridge checks this before every write.",
               "XIC(LLM_Enable)XIO(LLM_HB_Stale_TON.DN)XIO(LLM_Arm_TON.DN)OTE(LLM_Active);"})
        r.Add({"ARM from the HMI. Take the lease in PlcBridge first: without a heartbeat rung 1 disarms again at once. The button bits are cleared here so a stuck button cannot hold them.",
               "[XIC(HMI_PB_LLM_Arm)OTL(LLM_Enable)OTU(HMI_PB_LLM_Arm) ,XIC(HMI_PB_LLM_Disarm)OTU(HMI_PB_LLM_Disarm) ];"})
        r.Add({"MACHINE PERMIT for a PlcBridge download or controller mode change. The HMI button latches it" & If(run = "", "", ", only while " & run & " is off") & ".",
               "XIC(HMI_PB_LLM_Permit)[" & If(run = "", "", "XIO(" & run & ")") & "OTL(LLM_Online_Permit) ,OTU(HMI_PB_LLM_Permit) ];"})
        r.Add({"PERMIT TIME LIMIT, " & o.PermitS.ToString() & " s.", "XIC(LLM_Online_Permit)TON(LLM_Permit_TON,?,?);"})
        r.Add({"PERMIT OFF on power-up, at the time limit" & If(run = "", "", ", or when " & run & " comes on") & ". PlcBridge only reads LLM_Online_Permit.",
               "[XIC(S:FS) ,XIC(LLM_Permit_TON.DN) " & If(run = "", "", ",XIC(" & run & ") ") & "]OTU(LLM_Online_Permit);"})
        Return r
    End Function

    Private Shared Function RoutineL5x(p As Proj, o As GateOptions, progName As String) As String
        Dim sb As New StringBuilder()
        sb.Append("<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>" & vbLf)
        sb.Append("<RSLogix5000Content SchemaRevision=""1.0"" SoftwareRevision=""" & X(p.Revision) & """ TargetName=""" & o.Routine & """ TargetType=""Routine"" TargetSubType=""RLL"" ContainsContext=""true"" ExportDate=""" &
                  DateTime.Now.ToString("ddd MMM dd HH:mm:ss yyyy", Globalization.CultureInfo.InvariantCulture) & """ ExportOptions=""References NoRawData L5KData DecoratedData Context Dependencies ForceProtectedEncoding AllProjDocTrans"">" & vbLf)
        sb.Append("<Controller Use=""Context"" Name=""" & X(p.Name) & """>" & vbLf)
        sb.Append("<DataTypes Use=""Context"">" & vbLf & "</DataTypes>" & vbLf)
        sb.Append("<Tags Use=""Context"">" & vbLf)
        sb.Append(BoolTag("LLM_Enable", "LLM bridge: 1 = writes from PlcBridge allowed. Set from the HMI. Cleared on power-up, at the time limit, or if the bridge heartbeat stops.", "Read/Write"))
        sb.Append(BoolTag("LLM_Active", "LLM bridge: armed AND heartbeat alive AND not timed out. PlcBridge refuses writes when 0.", "Read Only"))
        sb.Append(DintTag("LLM_Heartbeat", "LLM bridge: counter written by PlcBridge every 500 ms"))
        sb.Append(DintTag("LLM_Heartbeat_Last", "LLM bridge: last heartbeat value seen"))
        sb.Append(TimerTag("LLM_HB_Stale_TON", "LLM bridge: heartbeat not changed for 2 s -> disarm", 2000))
        sb.Append(TimerTag("LLM_Arm_TON", "LLM bridge: max armed time " & o.ArmLimitMin.ToString() & " min -> disarm", o.ArmLimitMin * 60000))
        sb.Append(BoolTag("LLM_Online_Permit", "LLM bridge: 1 = a person at the machine permits a PlcBridge download / mode change. Clears itself.", "Read Only"))
        sb.Append(TimerTag("LLM_Permit_TON", "LLM bridge: permit time limit " & o.PermitS.ToString() & " s", o.PermitS * 1000))
        sb.Append(BoolTag("HMI_PB_LLM_Arm", "LLM bridge: HMI button, arm", "Read/Write"))
        sb.Append(BoolTag("HMI_PB_LLM_Disarm", "LLM bridge: HMI button, disarm", "Read/Write"))
        sb.Append(BoolTag("HMI_PB_LLM_Permit", "LLM bridge: HMI button, permit a PlcBridge download or mode change", "Read/Write"))
        sb.Append("</Tags>" & vbLf)
        sb.Append("<Programs Use=""Context"">" & vbLf & "<Program Use=""Context"" Name=""" & X(progName) & """>" & vbLf & "<Routines Use=""Context"">" & vbLf)
        sb.Append("<Routine Use=""Target"" Name=""" & o.Routine & """ Type=""RLL"">" & vbLf)
        sb.Append("<Description>" & vbLf & "<![CDATA[LLM bridge gate: arm, heartbeat watchdog, machine permit - DRAFT " & DateTime.Now.ToString("yyyy-MM-dd") & "]]>" & vbLf & "</Description>" & vbLf)
        sb.Append("<RLLContent>" & vbLf)
        Dim rs = Rungs(o, p.UsesNE)
        For i = 0 To rs.Count - 1
            sb.Append(Rung(i, rs(i)(0), rs(i)(1)))
        Next
        sb.Append("</RLLContent>" & vbLf & "</Routine>" & vbLf & "</Routines>" & vbLf & "</Program>" & vbLf & "</Programs>" & vbLf & "</Controller>" & vbLf & "</RSLogix5000Content>" & vbLf)
        Return sb.ToString().Replace(vbLf, vbCrLf)
    End Function

    ' ---------------- HMI display (FactoryTalk View ME) ----------------
    Private Shared Function St(id As String, value As String, color As String, caption As String, size As Integer) As String
        Return "<state stateId=""" & id & """" & If(value Is Nothing, "", " value=""" & value & """") & " backColor=""" & color & """ borderColor=""" & color &
               """ patternColor=""white"" patternStyle=""none"" blink=""false"" endColor=""white"" gradientStop=""50"" gradientDirection=""gradientDirectionHorizontal"" gradientShadingStyle=""gradientHorizontalFromRight"">" &
               "<caption fontFamily=""Arial"" fontSize=""" & size.ToString() & """ bold=""true"" italic=""false"" underline=""false"" strikethrough=""false"" caption=""" & X(caption) &
               """ color=""white"" backColor=""navy"" backStyle=""transparent"" alignment=""middleCenter"" wordWrap=""true"" blink=""false"" />" &
               "<imageSettings imageName="""" alignment=""middleCenter"" backStyle=""transparent"" color=""white"" backColor=""navy"" scaled=""false"" blink=""false"" /></state>"
    End Function

    Private Shared Function Pos(name As String, l As Integer, t As Integer, w As Integer, h As Integer) As String
        Return "name=""" & name & """ height=""" & h.ToString() & """ width=""" & w.ToString() & """ left=""" & l.ToString() & """ top=""" & t.ToString() & """ visible=""true"" wallpaper=""false"" isReferenceObject=""false"""
    End Function

    Private Shared Function TextObj(name As String, l As Integer, t As Integer, w As Integer, h As Integer, caption As String, ch As Integer, cw As Integer, color As String, bold As Boolean) As String
        Return "<text " & Pos(name, l, t, w, h) & " backStyle=""transparent"" backColor=""#0B1E2D"" foreColor=""" & color & """ wordWrap=""true"" sizeToFit=""false"" alignment=""middleCenter"" fontFamily=""Arial"" charHeight=""" &
               ch.ToString() & """ charWidth=""" & cw.ToString() & """ bold=""" & If(bold, "true", "false") & """ italic=""false"" underline=""false"" strikethrough=""false"" caption=""" & X(caption) & """ />"
    End Function

    Private Shared Function PanelObj(name As String, l As Integer, t As Integer, w As Integer, h As Integer, color As String) As String
        Return "<panel " & Pos(name, l, t, w, h) & " backStyle=""solid"" patternStyle=""none"" backColor=""" & color & """ patternColor=""white"" blink=""false"" description="""" borderColor=""#2E6DA4"" borderStyle=""inset"" borderWidth=""2"" borderUsesBackColor=""false"" endColor=""white"" gradientStop=""50"" gradientDirection=""gradientDirectionHorizontal"" gradientShadingStyle=""gradientHorizontalFromRight"" />"
    End Function

    Private Shared Function ButtonObj(name As String, l As Integer, t As Integer, w As Integer, h As Integer, tag As String, caption As String, color As String) As String
        Return "<momentaryButton " & Pos(name, l, t, w, h) & " audio=""true"" backStyle=""solid"" borderStyle=""raised"" borderUsesBackColor=""false"" borderWidth=""4"" description="""" holdTime=""250"" highlightColor=""lime"" horizontalMargin=""0"" verticalMargin=""0"" shape=""rectangle"" touch=""true"" currentStateId=""0"" captionOnBorder=""false"" buttonAction=""normallyOpen""><states>" &
               St("Error", Nothing, "navy", "Error", 14) & St("0", Nothing, color, caption, 14) & St("1", Nothing, "#00A000", caption, 14) &
               "</states><connections><connection name=""Value"" expression=""{" & tag & "}"" /></connections></momentaryButton>"
    End Function

    Private Shared Function IndObj(name As String, l As Integer, t As Integer, w As Integer, h As Integer, tag As String, off As String, offColor As String, [on] As String, onColor As String) As String
        Return "<multistateIndicator " & Pos(name, l, t, w, h) & " backStyle=""solid"" borderStyle=""raised"" borderUsesBackColor=""true"" borderWidth=""3"" description="""" shape=""rectangle"" triggerType=""value"" currentStateId=""0"" captionOnBorder=""false"" setLastStateId=""2""><states>" &
               St("Error", Nothing, "navy", "Error", 14) & St("0", "0", offColor, off, 14) & St("1", "1", onColor, [on], 14) &
               "</states><connections><connection name=""Indicator"" expression=""{" & tag & "}"" /></connections></multistateIndicator>"
    End Function

    ' Laid out inside 640 x 480 so it fits the smallest PanelView Plus; on a bigger panel it sits top-left.
    Public Shared Function DisplayXml(o As GateOptions, shortcut As String, schema As String) As String
        Dim T = Function(n As String) "[" & shortcut & "]" & n
        Dim run = If(o.RunTag, "").Trim()
        Dim sb As New StringBuilder()
        sb.Append("<?xml version=""1.0"" encoding=""UTF-8""?>" & vbLf)
        sb.Append("<gfx xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xsi:noNamespaceSchemaLocation=""" & schema & """>" & vbLf)
        Dim objs As New List(Of String) From {
            PanelObj("TitleBar", 0, 0, 640, 40, "#081724"),
            TextObj("Title", 0, 6, 640, 28, "PLC BRIDGE", 18, 11, "white", True),
            PanelObj("PArm", 8, 48, 624, 196, "#12283A"),
            TextObj("LArm", 16, 54, 608, 40, "ARM lets PlcBridge write tags. Start the bridge and take its lease first. It disarms itself after " & o.ArmLimitMin.ToString() & " min or when the bridge stops.", 12, 7, "#D0D0D0", False),
            ButtonObj("ArmPB", 24, 102, 284, 64, T("HMI_PB_LLM_Arm"), "ARM", "#B06000"),
            ButtonObj("DisarmPB", 332, 102, 284, 64, T("HMI_PB_LLM_Disarm"), "DISARM", "#12283A"),
            IndObj("IndArmed", 24, 176, 284, 56, T("LLM_Enable"), "NOT ARMED", "#8A97A3", "ARMED", "#B06000"),
            IndObj("IndActive", 332, 176, 284, 56, T("LLM_Active"), "BRIDGE CANNOT WRITE", "#8A97A3", "BRIDGE CAN WRITE", "#B00000"),
            PanelObj("PPermit", 8, 252, 624, 220, "#12283A"),
            TextObj("LPermit", 16, 258, 608, 40, "PERMIT only when asked to allow a PLC download or mode change from PlcBridge. A download stops the machine and replaces the program. Lasts " & o.PermitS.ToString() & " s.", 12, 7, "#D0D0D0", False),
            ButtonObj("PermitPB", 24, 306, 592, 64, T("HMI_PB_LLM_Permit"), "PERMIT PLC DOWNLOAD / MODE CHANGE", "#B06000")
        }
        If run = "" Then
            objs.Add(IndObj("IndPermit", 24, 380, 592, 56, T("LLM_Online_Permit"), "NO PERMIT", "#8A97A3", "PERMIT ACTIVE", "#00A000"))
        Else
            objs.Add(IndObj("IndPermit", 24, 380, 284, 56, T("LLM_Online_Permit"), "NO PERMIT", "#8A97A3", "PERMIT ACTIVE", "#00A000"))
            objs.Add(IndObj("IndRun", 332, 380, 284, 56, T(run), "MACHINE STOPPED", "#8A97A3", "RUNNING - PERMIT BLOCKED", "#B00000"))
        End If
        sb.Append(String.Join(vbLf, objs))
        sb.Append(vbLf & "</gfx>" & vbLf)
        Return sb.ToString()
    End Function

    ' ---------------- generate ----------------
    Public Shared Function Generate(o As GateOptions) As Dictionary(Of String, Object)
        If String.IsNullOrWhiteSpace(o.OutFolder) Then Throw New ArgumentException("output folder missing")
        If Not Regex.IsMatch(If(o.Routine, ""), "^[A-Za-z_][A-Za-z0-9_]{0,39}$") Then Throw New ArgumentException("routine name must be a valid Logix name (letters, digits, _; up to 40)")
        If o.PermitS < 10 OrElse o.PermitS > 600 Then Throw New ArgumentException("permit time must be 10 to 600 s")
        If o.ArmLimitMin < 1 OrElse o.ArmLimitMin > 480 Then Throw New ArgumentException("armed time limit must be 1 to 480 min")
        Dim p = Load(o.L5x)
        Dim warnings As New List(Of String)

        Dim progName = If(String.IsNullOrWhiteSpace(o.Program), DefaultProgram(p), o.Program.Trim())
        Dim prog = p.Programs.FirstOrDefault(Function(g) CStr(g.Attribute("Name")).Equals(progName, StringComparison.OrdinalIgnoreCase))
        If prog Is Nothing Then Throw New ArgumentException("no program '" & progName & "' in the L5X (programs: " & String.Join(", ", p.Programs.Select(Function(g) CStr(g.Attribute("Name")))) & ")")
        progName = CStr(prog.Attribute("Name"))
        Dim mainRoutine = CStr(prog.Attribute("MainRoutineName"))
        If prog.Elements("Routines").Elements("Routine").Any(Function(r) CStr(r.Attribute("Name")).Equals(o.Routine, StringComparison.OrdinalIgnoreCase)) Then
            warnings.Add("Program " & progName & " already has a routine named " & o.Routine & ": importing this file REPLACES it. Compare first.")
        End If
        Dim present = GateTags.Where(Function(t) p.Tags.Contains(t)).ToList()
        If present.Count > 0 Then warnings.Add("These tags already exist in the controller and the import would overwrite their values: " & String.Join(", ", present))

        Dim run = If(o.RunTag, "").Trim()
        If run <> "" Then
            If Not Regex.IsMatch(run, "^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)*$") Then Throw New ArgumentException("run tag is not a valid tag name: " & run)
            Dim baseName = run.Split("."c)(0)
            If Not p.Tags.Contains(baseName) Then Throw New ArgumentException("run tag '" & baseName & "' is not a controller tag in this L5X")
            If Not run.Contains(".") AndAlso p.TagTypes(baseName) <> "BOOL" Then Throw New ArgumentException("run tag '" & run & "' is " & p.TagTypes(baseName) & ", not BOOL")
        Else
            warnings.Add("No run tag given: the machine permit can be pressed while the machine is running.")
        End If
        If String.IsNullOrEmpty(mainRoutine) Then warnings.Add("Program " & progName & " has no main routine set: decide where the JSR goes.")
        Dim shortcut = If(String.IsNullOrWhiteSpace(o.Shortcut), p.Name, o.Shortcut.Trim())
        If String.IsNullOrWhiteSpace(o.Shortcut) Then warnings.Add("No HMI shortcut given: the display uses [" & shortcut & "]. Change it if the FactoryTalk Linx shortcut has another name.")

        Dim folder = Path.GetFullPath(o.OutFolder)
        Directory.CreateDirectory(folder)
        Dim files As New Dictionary(Of String, String) From {
            {"routine", Path.Combine(folder, o.Routine & "_DRAFT.L5X")},
            {"jsr", Path.Combine(folder, "ADD_JSR_RUNG.txt")},
            {"display", Path.Combine(folder, "LLM_Bridge.xml")},
            {"display_batch", Path.Combine(folder, "BatchImport_LLM_Bridge.xml")},
            {"bridge_json", Path.Combine(folder, "bridge.json")},
            {"readme", Path.Combine(folder, "README_GATE.txt")}
        }
        If Not o.Overwrite Then
            Dim clash = files.Values.FirstOrDefault(Function(f) File.Exists(f))
            If clash IsNot Nothing Then Throw New IOException("already exists (pass overwrite, or choose an empty folder): " & clash)
        End If

        File.WriteAllText(files("routine"), RoutineL5x(p, o, progName), New UTF8Encoding(True))
        Dim jsr = "JSR(" & o.Routine & ",0);"
        Dim jsrThere = prog.Descendants("Text").Any(Function(tx) Regex.IsMatch(tx.Value, "JSR\(\s*" & Regex.Escape(o.Routine) & "\s*[,)]", RegexOptions.IgnoreCase))
        If jsrThere Then
            File.WriteAllText(files("jsr"), "Nothing to add: program " & progName & " already calls " & o.Routine & " (" & jsr & ")." & vbCrLf)
        Else
        File.WriteAllText(files("jsr"), "Add ONE rung to routine " & If(String.IsNullOrEmpty(mainRoutine), "<the routine that calls the others>", mainRoutine) & " of program " & progName & ":" & vbCrLf & vbCrLf &
                          "    " & jsr & vbCrLf & vbCrLf & "Without it the gate routine is never scanned: LLM_Active stays 0 and PlcBridge can read but never write." & vbCrLf)
        End If
        Dim xml = DisplayXml(o, shortcut, "Gfx-ME17.xsd")
        File.WriteAllText(files("display"), xml, New UTF8Encoding(False))
        File.WriteAllText(files("display_batch"), "<gfxImport>" & vbCrLf & "    <import importFile=""LLM_Bridge.xml""/>" & vbCrLf & "</gfxImport>" & vbCrLf, Encoding.Unicode)

        Dim l5xPath = Path.GetFullPath(o.L5x).Replace("\", "\\")
        Dim cfg = "{" & vbCrLf &
            "  // Generated by PlcBridge " & Program.Version & " for controller " & p.Name & " (" & p.Processor & ", v" & p.Revision & "). Review before use." & vbCrLf &
            "  ""plc"": { ""gateway"": """ & If(o.Gateway, "").Trim() & """, ""path"": ""1,0"", ""timeoutMs"": 3000 }," & vbCrLf &
            "  // locked = PlcBridge may only write tags matching lockedAllow. Change to ""open"" on purpose, per project." & vbCrLf &
            "  ""mode"": ""locked""," & vbCrLf &
            "  ""requireArmed"": true, ""armTag"": ""LLM_Active"", ""heartbeatTag"": ""LLM_Heartbeat""," & vbCrLf &
            "  ""requireLease"": true," & vbCrLf &
            "  ""mcp"": { ""enabled"": true, ""port"": 8765 }," & vbCrLf &
            "  ""project"": { ""l5x"": """ & l5xPath & """ }," & vbCrLf &
            "  ""studio5000"": { ""allowOnline"": false, ""permitTag"": ""LLM_Online_Permit"" }," & vbCrLf &
            "  ""lockedAllow"": [""^LLM_""]," & vbCrLf &
            "  // Never written, whatever the mode: module I/O, o_ outputs, anything named safety, the gate's own tags and HMI buttons." & vbCrLf &
            "  ""blocklist"": [""(?i):[OIC](\\.|\\[|$)"", ""(?i)^o_"", ""(?i)safety"", ""(?i)^LLM_(Enable|Active|Heartbeat|Online_Permit)"", ""(?i)^HMI_PB_LLM_""]" & vbCrLf &
            "}" & vbCrLf
        File.WriteAllText(files("bridge_json"), cfg)

        Dim rd As New StringBuilder()
        rd.AppendLine("PlcBridge gate for controller " & p.Name & "  -  DRAFT, generated " & DateTime.Now.ToString("yyyy-MM-dd HH:mm") & " from " & Path.GetFileName(o.L5x))
        rd.AppendLine()
        rd.AppendLine("Nothing has been changed in your project. A controls engineer reviews every file here before it is used.")
        rd.AppendLine()
        rd.AppendLine("1. PLC   Studio 5000, offline: program " & progName & " > Routines > right-click > Import Routine > " & Path.GetFileName(files("routine")))
        rd.AppendLine("         Review the " & Rungs(o, p.UsesNE).Count.ToString() & " rungs. Then add the rung in ADD_JSR_RUNG.txt. Verify, download yourself.")
        rd.AppendLine("2. HMI   View Studio: Displays > Import and Export > Import > Multiple displays batch import file > BatchImport_LLM_Bridge.xml")
        rd.AppendLine("         Tags use the shortcut [" & shortcut & "]. Put a button to the display somewhere operators will not press it by accident.")
        rd.AppendLine("3. PC    Copy bridge.json to a new folder" & If(String.IsNullOrWhiteSpace(o.Gateway), ", fill in plc.gateway,", " (PLC " & o.Gateway.Trim() & ")") & " and start PlcBridge with it.")
        rd.AppendLine()
        rd.AppendLine("How it behaves")
        rd.AppendLine("  - PlcBridge reads any tag at any time.")
        rd.AppendLine("  - It writes only while LLM_Active = 1: someone pressed ARM on the HMI, and the bridge heartbeat is alive.")
        rd.AppendLine("  - Disarms on power-up, after " & o.ArmLimitMin.ToString() & " min, when the bridge or its agent stops, or with DISARM.")
        rd.AppendLine("  - A download or mode change through PlcBridge also needs PERMIT pressed at the machine (" & o.PermitS.ToString() & " s)" & If(run = "", "", ", and " & run & " off") & ", then an approval at the PC.")
        rd.AppendLine()
        If warnings.Count > 0 Then
            rd.AppendLine("Check these")
            For Each w In warnings
                rd.AppendLine("  ! " & w)
            Next
        End If
        File.WriteAllText(files("readme"), rd.ToString())

        Return New Dictionary(Of String, Object) From {
            {"controller", p.Name}, {"software_revision", p.Revision}, {"program", progName}, {"main_routine", mainRoutine}, {"routine", o.Routine},
            {"jsr_rung", jsr}, {"jsr_already_in_program", jsrThere}, {"hmi_shortcut", shortcut}, {"run_tag", run}, {"rungs", Rungs(o, p.UsesNE).Select(Function(r) r(1)).ToList()},
            {"files", files}, {"warnings", warnings},
            {"note", "DRAFT files only. Nothing was imported or downloaded. A person reviews them, imports the routine and the display, and downloads."}
        }
    End Function
End Class
