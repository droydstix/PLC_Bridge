Option Strict Off
Option Infer On

Imports System.Diagnostics
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Text
Imports System.Threading

' NOT USED SINCE v2.11: download and mode change no longer ask anyone (Bridge.vb). Only the window self-test and
' --approval-demo still show this dialog. Original note follows.
' Person-at-the-PC approval for operations that can stop or change a machine.
' It proves someone is at the PC, not at the machine: the machine permit (Bridge.MachinePermit) covers that.
' The dialog is raised on the desktop of the PC running PlcBridge. It is not reachable through the MCP endpoint
' or the mailbox, so a client cannot answer it. Any error, a wrong word or no answer in time means NO.
' There is no setting that skips it.
Public Class Approval
    Public Class Outcome
        Public Approved As Boolean
        Public Method As String     ' typed | yes-no | none
        Public Detail As String
    End Class

    <DllImport("user32.dll", CharSet:=CharSet.Unicode, EntryPoint:="MessageBoxTimeoutW")>
    Private Shared Function MessageBoxTimeout(hWnd As IntPtr, text As String, caption As String, type As UInteger, lang As Short, ms As Integer) As Integer
    End Function

    ' A small topmost form: the message, a text box, Approve / Refuse, and a timer that closes it.
    ' Texts arrive in environment variables, never in the command line.
    Private Const Script As String =
"Add-Type -AssemblyName System.Windows.Forms; Add-Type -AssemblyName System.Drawing;" &
"$f = New-Object System.Windows.Forms.Form; $f.Text = $env:PB_TITLE; $f.TopMost = $true; $f.StartPosition = 'CenterScreen';" &
"$f.ClientSize = New-Object System.Drawing.Size(600,400); $f.FormBorderStyle = 'FixedDialog'; $f.MaximizeBox = $false; $f.MinimizeBox = $false;" &
"$l = New-Object System.Windows.Forms.Label; $l.Text = $env:PB_MSG; $l.SetBounds(14,12,572,290); $l.Font = New-Object System.Drawing.Font('Consolas',10);" &
"$t = New-Object System.Windows.Forms.TextBox; $t.SetBounds(14,310,572,26); $t.Font = New-Object System.Drawing.Font('Consolas',11);" &
"$ok = New-Object System.Windows.Forms.Button; $ok.Text = 'Approve'; $ok.SetBounds(366,352,104,32); $ok.DialogResult = 'OK';" &
"$no = New-Object System.Windows.Forms.Button; $no.Text = 'Refuse'; $no.SetBounds(482,352,104,32); $no.DialogResult = 'Cancel';" &
"$f.Controls.AddRange(@($l,$t,$ok,$no)); $f.CancelButton = $no;" &
"$tm = New-Object System.Windows.Forms.Timer; $tm.Interval = [int]$env:PB_TIMEOUT_MS; $tm.Add_Tick({ $f.DialogResult = 'Abort'; $f.Close() }); $tm.Start();" &
"$f.Add_Shown({ $f.Activate(); $t.Focus() });" &
"$r = $f.ShowDialog();" &
"if ($r -eq 'OK') { [Console]::Out.Write('OK:' + $t.Text) } else { [Console]::Out.Write('NO:' + $r) }"

    ' A front end in the same process (the GUI) can draw the dialog itself. It gets the title, the full text and the
    ' time limit in seconds, and answers "OK:<what was typed>" or "NO:<why>" ("NO:Abort" = timed out). Nothing = could not ask.
    Public Shared Handler As Func(Of String, String, Integer, String)

    Public Shared Function Ask(title As String, message As String, confirmWord As String, timeoutS As Integer) As Outcome
        timeoutS = Math.Max(10, Math.Min(300, timeoutS))
        Dim o As New Outcome With {.Approved = False, .Method = "none"}
        If String.IsNullOrWhiteSpace(confirmWord) Then
            o.Detail = "nothing to confirm against"
            Return o
        End If
        Dim full = message & vbCrLf & vbCrLf & "To approve, type   " & confirmWord & "   below and click Approve." & vbCrLf &
                   "This closes in " & timeoutS.ToString() & " s, which counts as NO."
#If TESTHOOKS Then
        ' Test builds only: the "person" is a file. This block is not compiled into the real program.
        Dim tf = Environment.GetEnvironmentVariable("PLCBRIDGE_TEST_APPROVAL_FILE")
        If Not String.IsNullOrEmpty(tf) Then
            File.WriteAllText(tf & ".ask", title & vbLf & full)
            Dim until = DateTime.UtcNow.AddSeconds(Math.Min(timeoutS, 4))
            While Not File.Exists(tf) AndAlso DateTime.UtcNow < until
                Thread.Sleep(50)
            End While
            o.Method = "typed"
            If Not File.Exists(tf) Then
                o.Detail = "no answer in time"
                Return o
            End If
            Dim typedT = File.ReadAllText(tf).Trim()
            File.Delete(tf)
            Return Judge(o, "OK:" & typedT, confirmWord)
        End If
#End If
        Dim h = Handler
        If h IsNot Nothing Then
            Try
                Dim ans = h(title, full, timeoutS)
                If ans IsNot Nothing AndAlso (ans.StartsWith("OK:") OrElse ans.StartsWith("NO:")) Then
                    o.Method = "typed"
                    Return Judge(o, ans, confirmWord)
                End If
            Catch
            End Try
        End If
        If Not OperatingSystem.IsWindows() Then
            o.Detail = "approval needs a person at the Windows PC running PlcBridge"
            Return o
        End If
        ' 1. typed confirmation
        Try
            Dim ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
            Dim psi As New ProcessStartInfo(ps) With {.UseShellExecute = False, .CreateNoWindow = True, .RedirectStandardOutput = True, .RedirectStandardError = True}
            psi.ArgumentList.Add("-NoProfile")
            psi.ArgumentList.Add("-EncodedCommand")
            psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)))
            psi.Environment("PB_TITLE") = title
            psi.Environment("PB_MSG") = full
            psi.Environment("PB_TIMEOUT_MS") = (timeoutS * 1000).ToString()
            Using pr = Process.Start(psi)
                Dim so = pr.StandardOutput.ReadToEndAsync()
                Dim se = pr.StandardError.ReadToEndAsync()
                If Not pr.WaitForExit((timeoutS + 15) * 1000) Then
                    Try
                        pr.Kill(True)
                    Catch
                    End Try
                    o.Method = "typed"
                    o.Detail = "no answer in time"
                    Return o
                End If
                Dim out = so.Result.Trim()
                If out.StartsWith("OK:") OrElse out.StartsWith("NO:") Then
                    o.Method = "typed"
                    Return Judge(o, out, confirmWord)
                End If
            End Using
        Catch
        End Try
        ' 2. the typed dialog could not be shown on this PC (PowerShell blocked): plain Yes / No, default No.
        Try
            Const MB_YESNO As UInteger = &H4, MB_ICONWARNING As UInteger = &H30, MB_DEFBUTTON2 As UInteger = &H100, MB_SYSTEMMODAL As UInteger = &H1000, MB_SETFOREGROUND As UInteger = &H10000
            Dim r = MessageBoxTimeout(IntPtr.Zero, message & vbCrLf & vbCrLf & "Approve?  (closes in " & timeoutS.ToString() & " s = NO)", title,
                                      MB_YESNO Or MB_ICONWARNING Or MB_DEFBUTTON2 Or MB_SYSTEMMODAL Or MB_SETFOREGROUND, 0, timeoutS * 1000)
            o.Method = "yes-no"
            o.Approved = (r = 6)
            o.Detail = If(r = 6, "approved", If(r = 32000, "no answer in time", "refused"))
        Catch ex As Exception
            o.Detail = "could not show an approval dialog: " & ex.Message
        End Try
        Return o
    End Function

    Private Shared Function Judge(o As Outcome, out As String, confirmWord As String) As Outcome
        If out.StartsWith("OK:") Then
            If out.Substring(3).Trim().Equals(confirmWord.Trim(), StringComparison.OrdinalIgnoreCase) Then
                o.Approved = True
                o.Detail = "approved"
            Else
                o.Detail = "the word typed did not match"
            End If
        Else
            o.Detail = If(out.Contains("Abort"), "no answer in time", "refused")
        End If
        Return o
    End Function
End Class
