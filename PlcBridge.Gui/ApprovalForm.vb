Option Strict Off
Option Infer On

Imports System.Drawing
Imports System.Windows.Forms

' The person-at-the-PC approval, drawn by the GUI instead of PowerShell.
' Answer is "OK:<typed>" (Approve), "NO:Cancel" (Refuse or closed) or "NO:Abort" (time ran out). Approval.Ask compares the word.
Public Class ApprovalForm
    Inherits Form

    Public Answer As String = "NO:Cancel"
    Private ReadOnly _box As New TextBox()
    Private ReadOnly _left As New Label()
    Private ReadOnly _timer As New System.Windows.Forms.Timer With {.Interval = 1000}
    Private _remaining As Integer

    Public Sub New(title As String, message As String, timeoutS As Integer)
        _remaining = timeoutS
        Text = title
        TopMost = True
        StartPosition = FormStartPosition.CenterScreen
        FormBorderStyle = FormBorderStyle.FixedDialog
        MaximizeBox = False
        MinimizeBox = False
        ShowInTaskbar = True
        ClientSize = New Size(680, 470)
        BackColor = Color.FromArgb(255, 248, 225)

        Dim lbl As New Label With {.Text = message, .Font = New Font("Consolas", 10.0F), .AutoSize = False}
        lbl.SetBounds(16, 14, 648, 340)
        _box.Font = New Font("Consolas", 12.0F)
        _box.SetBounds(16, 362, 648, 28)
        _left.SetBounds(16, 412, 300, 24)
        _left.Font = New Font("Segoe UI", 10.0F, FontStyle.Bold)
        Dim ok As New Button With {.Text = "Approve"}
        ok.SetBounds(424, 406, 114, 38)
        Dim no As New Button With {.Text = "Refuse"}
        no.SetBounds(550, 406, 114, 38)
        Controls.AddRange(New Control() {lbl, _box, _left, ok, no})
        CancelButton = no

        AddHandler ok.Click, Sub(s, e)
                                 Answer = "OK:" & _box.Text
                                 Close()
                             End Sub
        AddHandler no.Click, Sub(s, e)
                                 Answer = "NO:Cancel"
                                 Close()
                             End Sub
        AddHandler _timer.Tick, Sub(s, e)
                                    _remaining -= 1
                                    ShowLeft()
                                    If _remaining <= 0 Then
                                        Answer = "NO:Abort"
                                        Close()
                                    End If
                                End Sub
        AddHandler Shown, Sub(s, e)
                              Activate()
                              _box.Focus()
                              Try
                                  Media.SystemSounds.Exclamation.Play()
                              Catch
                              End Try
                          End Sub
        AddHandler FormClosed, Sub(s, e) _timer.Stop()
        ShowLeft()
        _timer.Start()
    End Sub

    ' Used by --selftest: answers as a person would, by typing and pressing a button.
    Public Sub SelfTestAnswer(word As String, approve As Boolean)
        _box.Text = word
        Answer = If(approve, "OK:" & _box.Text, "NO:Cancel")
        Close()
    End Sub

    Private Sub ShowLeft()
        _left.Text = "Closes in " & Math.Max(0, _remaining).ToString() & " s (= NO)"
    End Sub
End Class
