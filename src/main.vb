' verbose-basalt: CLI entry point (skeleton — P0 not implemented yet)

Include "engine.vb"
Include "strings.vb"

Private Sub PrintUsage()
  Printf("verbose-basalt — native Basalt serve replacement (skeleton)\n")
  Printf("Usage: verbose-basalt serve --config FILE\n")
  Printf("       verbose-basalt --version | --help\n")
  Printf("\nThe serve command lands with phase P0 (see README.md / BASALT_VERBOSE_REWRITE.md).\n")
End Sub

Public Function main(argc As Integer, argv() As Pointer) As Integer
  If argc < 2 Then
    PrintUsage()
    Return 1
  End If
  Dim cmd As String = argv(1)
  If StrEq(cmd, "--version") Or StrEq(cmd, "-v") Then
    Printf("verbose-basalt 0.0.0-skeleton (VerBose-Lang)\n")
    Return 0
  End If
  If StrEq(cmd, "--help") Or StrEq(cmd, "-h") Then
    PrintUsage()
    Return 0
  End If
  Printf("verbose-basalt: '%s' is not implemented yet (skeleton)\n", cmd)
  Return 2
End Function