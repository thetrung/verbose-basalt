' verbose-basalt mock engine — a scripted stand-in for `basalt --serve` used
' by tests/test_engine.vb (mirrors the role of MockEngine in basalt's
' serve/server.py: deterministic protocol, no GPU, no model).
'
' Speaks the solo/text GENT protocol (see src/engine.vb header):
'   startup:   "INFO mock=1 text_prompt=1 engine=mock-0.1" then "READY 4096"
'              (both skipped when env MOCK_NO_READY is set — READY-timeout
'              test), plus one stderr line "mock engine up".
'   prompt modes (deterministic, no env state — a restarted engine must
'   behave differently, which env flags cannot express per-process):
'              prompt containing "CRASHME" -> SIGKILL self after PT/PP;
'              prompt containing "HANGME"  -> go silent 10 s (a working
'              supervisor's silence watchdog kills us far sooner; if it
'              does not, we resume and finish cleanly).
'   GENT line: "GENT <max_new> [k=v ...] <nbytes>" followed by nbytes of raw
'              prompt. max_new > 1000 answers an ERR context_overflow line;
'              otherwise "PT 0 <max_new>", "PP <nbytes> <nbytes>", then up to
'              5 "T <1000+i>" lines (20 ms apart, checking STOP/QUIT on
'              stdin between tokens via poll-0), then "DONE <count> 0 3".
'   STOP:      ends the active decode early (no reply line of its own).
'   QUIT:      exits 0.
'
' ALL stdout goes through write(1, ...) — stdio buffering would stall the
' parent's line reader on a pipe.

Declare Function read(fd As Integer, buf As Pointer, count As Long) As Long
Declare Function write(fd As Integer, buf As Pointer, count As Long) As Long
Declare Function poll(fds As Pointer, nfds As Integer, timeoutMs As Integer) As Integer
Declare Function usleep(usec As Long) As Integer
Declare Function open(path As Pointer, flags As Integer, mode As Integer) As Integer
Declare Function close(fd As Integer) As Integer
Declare Function _exit(code As Integer) As Integer
Declare Function getenv(name As Pointer) As Pointer
Declare Function strlen(s As Pointer) As Long
Declare Function kill(pid As Integer, sig As Integer) As Integer
Declare Function getpid() As Integer

' Last received GENT prompt (static so the scan helper can see it).
Private Static g_prompt(4096) As Byte
Private Static g_promptLen As Long = 0

' --- low-level output (all stdout goes through write(1, ...); every line
' carries its LF — the parent's reader waits for one) ---

' Copy a NUL-terminated string at buf[pos]; return the new pos.
Private Function MockPutStr(buf As Pointer, pos As Long, s As Pointer) As Long
  Dim i As Long = 0
  While s(i) <> 0 Do
    buf(pos + i) = s(i)
    i = i + 1
  End While
  Return pos + i
End Function

' Append the decimal digits of a non-negative Long at buf[pos]; return the
' NEW position (callers must not re-add it).
Private Function MockPutNum(buf As Pointer, pos As Long, v As Long) As Long
  Dim rev(24) As Byte
  Dim count As Integer = 0
  If v <= 0 Then
    rev(0) = 48
    count = 1
  Else
    Dim w As Long = v
    While w > 0 Do
      rev(count) = 48 + Integer(w Mod 10)
      count = count + 1
      w = w / 10
    End While
  End If
  Dim i As Integer = 0
  While i < count Do
    buf(pos + Long(i)) = rev(count - 1 - i)
    i = i + 1
  End While
  Return pos + Long(count)
End Function

' Flush buf[0..pos) to stdout.
Private Sub MockFlush(buf As Pointer, pos As Long)
  Dim off As Long = 0
  While off < pos Do
    Dim w As Long = write(1, PtrAdd(buf, off), pos - off)
    If w <= 0 Then
      Return
    End If
    off = off + w
  End While
End Sub

' Write one NUL-terminated line (LF appended) to stdout.
Private Sub MockOut(s As Pointer)
  Dim buf(1024) As Byte
  Dim pos As Long = 0
  Dim i As Long = 0
  While s(i) <> 0 Do
    buf(pos) = s(i)
    pos = pos + 1
    i = i + 1
  End While
  buf(pos) = 10
  pos = pos + 1
  MockFlush(AddressOf(buf(0)), pos)
End Sub

' --- stdin helpers ---

' Read one \n-terminated line from fd (byte-at-a-time; control input is tiny).
' Returns the length (without LF); -1 on EOF.
Private Function MockReadLine(fd As Integer, buf As Pointer, cap As Long) As Long
  Dim used As Long = 0
  While used < cap Do
    Dim n As Long = read(fd, PtrAdd(buf, used), 1)
    If n <= 0 Then
      Return -1
    End If
    If buf(used) = 10 Then
      Return used
    End If
    used = used + 1
  End While
  Return used
End Function

' Read exactly n bytes from fd.
Private Sub MockReadExact(fd As Integer, buf As Pointer, n As Long)
  Dim got As Long = 0
  While got < n Do
    Dim r As Long = read(fd, PtrAdd(buf, got), n - got)
    If r <= 0 Then
      Return
    End If
    got = got + r
  End While
End Sub

' Is stdin readable right now (poll-0)? Used between tokens for STOP/QUIT.
Private Function MockStdinReady() As Boolean
  Dim pf(8) As Byte
  PtrWrite(AddressOf(pf(0)), Integer, 0)
  pf(4) = 1
  pf(5) = 0
  Return poll(AddressOf(pf(0)), 1, 0) > 0
End Function

' --- line parsing helpers ---

' First non-negative integer in a NUL-terminated line; -1 when none.
Private Function MockFirstNum(line As Pointer) As Long
  Dim v As Long = -1
  Dim i As Long = 0
  While line(i) <> 0 Do
    Dim c As Integer = line(i)
    If (c >= 48) And (c <= 57) Then
      If v < 0 Then
        v = 0
      End If
      v = v * Long(10) + Long(c - 48)
    Else
      If v >= 0 Then
        Return v  ' first number complete
      End If
    End If
    i = i + 1
  End While
  Return v
End Function

' Last non-negative integer in a NUL-terminated line; -1 when none.
Private Function MockLastNum(line As Pointer) As Long
  Dim v As Long = -1
  Dim cur As Long = -1
  Dim i As Long = 0
  While line(i) <> 0 Do
    Dim c As Integer = line(i)
    If (c >= 48) And (c <= 57) Then
      If cur < 0 Then
        cur = 0
      End If
      cur = cur * Long(10) + Long(c - 48)
    Else
      If cur >= 0 Then
        v = cur
        cur = -1
      End If
    End If
    i = i + 1
  End While
  If cur >= 0 Then
    v = cur
  End If
  Return v
End Function

' Does the last received prompt (g_prompt[0..g_promptLen)) contain needle?
Private Function MockPromptFind(needle As Pointer) As Boolean
  Dim nlen As Long = strlen(needle)
  If nlen <= 0 Then
    Return False
  End If
  Dim i As Long = 0
  While (i + nlen) <= g_promptLen Do
    Dim hit As Boolean = True
    Dim j As Long = 0
    While j < nlen Do
      If g_prompt(i + j) <> needle(j) Then
        hit = False
        Break
      End If
      j = j + 1
    End While
    If hit Then
      Return True
    End If
    i = i + 1
  End While
  Return False
End Function

' Is the word exactly "--list-flags"?
Private Function MockIsListFlags(s As Pointer) As Boolean
  Dim pat(13) As Integer
  pat(0) = 45
  pat(1) = 45
  pat(2) = 108
  pat(3) = 105
  pat(4) = 115
  pat(5) = 116
  pat(6) = 45
  pat(7) = 102
  pat(8) = 108
  pat(9) = 97
  pat(10) = 103
  pat(11) = 115
  pat(12) = 0
  Dim i As Integer = 0
  While i < 12 Do
    Dim sc As Integer = s(i)
    If sc <> pat(i) Then
      Return False
    End If
    i = i + 1
  End While
  Dim endc As Integer = s(12)
  Return endc = 0
End Function

' Is the line exactly "QUIT"?
Private Function MockIsQuit(line As Pointer) As Boolean
  Return (line(0) = 81) And (line(1) = 85) And (line(2) = 73) And (line(3) = 84) And (line(4) = 0)
End Function

' Is the line exactly "STOP"?
Private Function MockIsStop(line As Pointer) As Boolean
  Return (line(0) = 83) And (line(1) = 84) And (line(2) = 79) And (line(3) = 80) And (line(4) = 0)
End Function

Public Function main(argc As Integer, argv() As Pointer) As Integer
  ' --list-flags: answer with the flags this stand-in accepts (what the
  ' config validator tests drive), then exit before the protocol loop.
  If argc >= 2 Then
    If MockIsListFlags(argv(1)) Then
      MockOut("--serve")
      MockOut("--model")
      MockOut("--kv")
      MockOut("--max-context")
      MockOut("--gpu")
      MockOut("--gpu-mode")
      MockOut("--gpu-share")
      MockOut("--grammar")
      MockOut("--max-running")
      MockOut("--kv-pool")
      MockOut("--reproducible")
      MockOut("--seed")
      MockOut("--version")
      Return 0
    End If
  End If
  ' --- startup: one stderr line, then INFO + READY (skippable) ---
  Dim sefd As Integer = open("/dev/stderr", 1, 0)
  If sefd >= 0 Then
    write(sefd, "mock engine up", 14)  ' 14 chars — no NUL terminator leak
    Dim nlbuf(8) As Byte
    nlbuf(0) = 10
    write(sefd, AddressOf(nlbuf(0)), 1)
    close(sefd)
  End If
  Dim envNo As Pointer = getenv("MOCK_NO_READY")
  If (IsNull(envNo)) Or (envNo(0) = 0) Then
    MockOut("INFO mock=1 text_prompt=1 engine=mock-0.1")
    MockOut("READY 4096")
  End If

  ' --- control loop ---
  Dim line(512) As Byte
  Dim out(512) As Byte
  While True Do
    Dim ll As Long = MockReadLine(0, AddressOf(line(0)), 512)
    If ll < 0 Then
      _exit(0)
    End If
    line(ll) = 0
    If MockIsQuit(AddressOf(line(0))) Then
      _exit(0)
    End If
    ' STOP with no active decode: ignored (decode checks stdin itself).
    If MockIsStop(AddressOf(line(0))) Then
      ' nothing to answer
    Else
      If (line(0) = 71) And (line(1) = 69) And (line(2) = 78) And (line(3) = 84) Then
        ' GENT: "GENT <max_new> [k=v ...] <nbytes>" + raw prompt bytes.
        Dim maxNew As Long = MockFirstNum(PtrAdd(AddressOf(line(0)), 5))
        Dim nbytes As Long = MockLastNum(AddressOf(line(0)))
        If nbytes < 0 Then
          nbytes = 0
        End If
        If nbytes > 4096 Then
          nbytes = 4096
        End If
        MockReadExact(0, AddressOf(g_prompt(0)), nbytes)
        g_promptLen = nbytes
        If maxNew > 1000 Then
          Dim epos As Long = 0
          epos = MockPutStr(AddressOf(out(0)), epos, "ERR context_overflow prompt=8 max_new=")
          epos = MockPutNum(AddressOf(out(0)), epos, maxNew)
          epos = MockPutStr(AddressOf(out(0)), epos, " context=4096: mock overflow")
          out(epos) = 10
          MockFlush(AddressOf(out(0)), epos + 1)
        Else
          Dim ppos As Long = 0
          ppos = MockPutStr(AddressOf(out(0)), ppos, "PT 0 ")
          ppos = MockPutNum(AddressOf(out(0)), ppos, maxNew)
          out(ppos) = 10
          MockFlush(AddressOf(out(0)), ppos + 1)
          ppos = 0
          ppos = MockPutStr(AddressOf(out(0)), ppos, "PP ")
          ppos = MockPutNum(AddressOf(out(0)), ppos, nbytes)
          out(ppos) = 32
          ppos = ppos + 1
          ppos = MockPutNum(AddressOf(out(0)), ppos, nbytes)
          out(ppos) = 10
          MockFlush(AddressOf(out(0)), ppos + 1)
          ' M2 crash/hang modes, triggered by the PROMPT (deterministic
          ' across restarts — env flags cannot be): "CRASHME" in the prompt
          ' SIGKILLs this process after PT/PP; "HANGME" goes silent 10 s.
          If MockPromptFind("CRASHME") Then
            kill(getpid(), 9)
          End If
          If MockPromptFind("HANGME") Then
            usleep(10000000)
          End If
          ' Decode: min(max_new, 5) tokens, 20 ms apart, STOP/QUIT
          ' checked between.
          Dim count As Long = 0
          Dim ti As Long = 0
          Dim stopNow As Integer = 0
          Dim limit As Long = 5
          If maxNew < limit Then
            limit = maxNew
          End If
          While (ti < limit) And (stopNow = 0) Do
            If ti > 0 Then
              usleep(20000)
            End If
            If MockStdinReady() Then
              Dim cl As Long = MockReadLine(0, AddressOf(line(0)), 512)
              If cl < 0 Then
                _exit(0)
              End If
              line(cl) = 0
              If MockIsQuit(AddressOf(line(0))) Then
                _exit(0)
              End If
              If MockIsStop(AddressOf(line(0))) Then
                stopNow = 1
              End If
            End If
            If stopNow = 0 Then
              Dim tpos As Long = 0
              tpos = MockPutStr(AddressOf(out(0)), tpos, "T ")
              tpos = MockPutNum(AddressOf(out(0)), tpos, 1000 + ti)
              out(tpos) = 10
              MockFlush(AddressOf(out(0)), tpos + 1)
              count = count + 1
            End If
            ti = ti + 1
          End While
          Dim dpos As Long = 0
          dpos = MockPutStr(AddressOf(out(0)), dpos, "DONE ")
          dpos = MockPutNum(AddressOf(out(0)), dpos, count)
          dpos = MockPutStr(AddressOf(out(0)), dpos, " 0 3")
          out(dpos) = 10
          MockFlush(AddressOf(out(0)), dpos + 1)
        End If
      End If
      ' Unknown commands: ignored.
    End If
  End While
  Return 0
End Function