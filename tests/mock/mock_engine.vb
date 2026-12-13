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
'   GENT line: "GENT <max_new> [k=v ...] [clip=1] <nbytes>[ plain=...][ cut=...]"
'              followed by nbytes of raw prompt. max_new above the overflow
'              threshold (1000, or MOCK_OVERFLOW_ABOVE) answers an ERR
'              context_overflow line; otherwise "PT 0 <max_new>",
'              "PP <nbytes> <nbytes>", then tokens (20 ms apart, checking
'              STOP/QUIT on stdin between via poll-0), then "DONE <count>
'              <nbytes> 0 0 stop". A "MOCKTOK i,i,i" marker in the prompt
'              scripts the reply ids instead of the default 1000+i.
'   STOP:      ends the active decode early (no reply line of its own).
'   QUIT:      exits 0.
'
' ALL stdout goes through IoFdWriteAll(1, ...) — stdio buffering would stall the
' parent's line reader on a pipe.

' No raw libc FFI (the std migration): fd-level I/O + poll from std/io.vb,
' sleeps from std/time.vb, env from std/env.vb, _exit/kill from
' std/process.vb, string lengths from std/strings.vb. The makefile passes
' $(INCS) to this recipe so the bare-name Includes resolve.
Include "io.vb"
Include "time.vb"
Include "env.vb"
Include "process.vb"
Include "strings.vb"

' Last received GENT prompt (static so the scan helper can see it).
Private Static g_prompt(65536) As Byte
Private Static g_promptLen As Long = 0

' Scripted reply ids: a "MOCKTOK i,i,i" marker in the prompt replaces the
' default 1000+i token stream (the chat tests script their replies).
Private Static g_scriptIds(64) As Long
Private Static g_scriptN As Integer = 0

' --- M2: the held prompt (single slot: a test registers one prompt per
' run). PROMPT registers the text and answers "PROMPT <handle> <n>"; GEN
' #<handle>[+ids] continues the reply from the held ids; PFREE forgets it.
' The mock does not tokenize: the pseudo prompt-token count n is the body
' byte count (the GENT branch's DONE line already fakes it the same way).
' A "MOCKTOK2 i,i,i" marker in the held prompt scripts a CONTINUATION
' pass (GEN #h+ids): pass 1 reads MOCKTOK, the continuation reads MOCKTOK2.
Private Static g_heldText(65536) As Byte
Private Static g_heldLen As Long = 0
Private Static g_heldN As Long = 0
Private Static g_heldHandle As Long = 0
Private Static g_heldActive As Integer = 0
Private Static g_nextHandle As Long = 100
Private Static g_moreIds(4096) As Long
Private Static g_moreN As Integer = 0

' The last GEN-id line's facts (MOCK_ECHO_GENT=1 echoes them as INFO, like
' the GENT echo): the handle, the pass's max_new, and the +csv ids.
Private Static g_genIdHandle As Long = 0
Private Static g_genIdMaxNew As Long = -1
Private Static g_genIdMoreBuf(32768) As Byte
Private Static g_genIdMoreLen As Long = 0
Private Static g_genIdSamBuf(256) As Byte
Private Static g_genIdSamLen As Long = 0

' The max_new above which a GENT answers ERR context_overflow (1000 by
' default; MOCK_OVERFLOW_ABOVE raises it for the unset-max_tokens tests,
' whose cap is the context room itself).
Private Static g_overflowAbove As Long = 1000

' --- low-level output (all stdout goes through IoFdWriteAll(1, ...); every line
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

' Flush buf[0..pos) to stdout — IoFdWriteAll carries the partial-write
' loop (a failed write returns early, exactly as the old loop did).
Private Sub MockFlush(buf As Pointer, pos As Long)
  IoFdWriteAll(1, buf, pos)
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
    Dim n As Long = IoFdRead(fd, PtrAdd(buf, used), 1)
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
    Dim r As Long = IoFdRead(fd, PtrAdd(buf, got), n - got)
    If r <= 0 Then
      Return
    End If
    got = got + r
  End While
End Sub

' Is stdin readable right now (poll-0)? Used between tokens for STOP/QUIT.
Private Function MockStdinReady() As Boolean
  Dim pf(8) As Byte
  IoPollSet(AddressOf(pf(0)), 0, 0, IoPollIn)
  Return IoPollWait(AddressOf(pf(0)), 1, 0) > 0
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
  Dim nlen As Long = Long(StrLen(needle))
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

' Scan the received prompt for "MOCKTOK i,i,i"; the ids replace the default
' 1000+i reply stream for this request.
Private Sub MockScanScript()
  g_scriptN = 0
  Dim i As Long = 0
  Dim needle As Pointer = "MOCKTOK "
  Dim nlen As Long = 8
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
      ' parse the comma-separated ids at i+nlen
      i = i + nlen
      While (i < g_promptLen) And (g_scriptN < 64) Do
        ' one id
        Dim v As Long = -1
        While (i < g_promptLen) Do
          Dim c As Integer = Long(g_prompt(i)) And 255
          If (c < 48) Or (c > 57) Then
            Break
          End If
          If v < 0 Then
            v = 0
          End If
          v = v * 10 + Long(c - 48)
          i = i + 1
        End While
        If v >= 0 Then
          g_scriptIds(g_scriptN) = v
          g_scriptN = g_scriptN + 1
        End If
        ' a comma continues the list; anything else ends it
        If (i < g_promptLen) And (g_prompt(i) = 44) Then
          i = i + 1
        Else
          Break
        End If
      End While
      Break
    End If
    i = i + 1
  End While
End Sub

' --- GENT line parsing (M2: the full wire) ---
'
'   GENT <max_new>[ k=v ...][ clip=1] <nbytes>[ plain=a:b,...][ cut=c,...]
'
' Tokenizing by spaces: token 1 is max_new; words containing "=" are option
' words (k=v, clip=1, plain=..., cut=...); the first bare number word from
' index 2 on is nbytes (clip=1 and every sampling word carry an "=", so a
' bare number can only be the byte count).

Private Function MockIsDigit(c As Integer) As Boolean
  Return (c >= 48) And (c <= 57)
End Function

' Parse the decimal number at s (NUL-terminated); -1 when it is not one.
Private Function MockParseNum(s As Pointer) As Long
  If s(0) = 0 Then
    Return -1
  End If
  Dim i As Long = 0
  Dim v As Long = 0
  While s(i) <> 0 Do
    If Not MockIsDigit(s(i)) Then
      Return -1
    End If
    v = v * 10 + Long(s(i) - 48)
    i = i + 1
  End While
  Return v
End Function

' Does the NUL-terminated word contain "="?
Private Function MockHasEq(s As Pointer) As Boolean
  Dim i As Long = 0
  While s(i) <> 0 Do
    If s(i) = 61 Then
      Return True
    End If
    i = i + 1
  End While
  Return False
End Function

' Copy n bytes from src into dst (bounded), NUL-terminated.
Private Function MockCopyWord(dst As Pointer, src As Pointer, n As Long, cap As Long) As Long
  Dim i As Long = 0
  While (i < n) And (i < cap - 1) Do
    dst(i) = src(i)
    i = i + 1
  End While
  dst(i) = 0
  Return i
End Function

' Parsed GENT facts (filled by MockParseGent; the echo mode reports them).
Private Static g_gentMaxNew As Long = -1
Private Static g_gentNbytes As Long = -1
Private Static g_gentClip As Integer = 0
Private Static g_gentOptN As Integer = 0        ' every "=" word (k=v + clip + plain + cut)
Private Static g_gentSamN As Integer = 0        ' the sampling k=v words alone
Private Static g_gentPlain As Pointer = 0       ' the raw plain word or 0
Private Static g_gentCut As Pointer = 0         ' the raw cut word or 0
Private Static g_gentPlainBuf(256) As Byte
Private Static g_gentCutBuf(256) As Byte
Private Static g_gentSamBuf(512) As Byte        ' the sampling words, comma-separated
Private Static g_gentSamLen As Long = 0

' Split the GENT line into its facts. line is NUL-terminated.
Private Sub MockParseGent(line As Pointer)
  g_gentMaxNew = -1
  g_gentNbytes = -1
  g_gentClip = 0
  g_gentOptN = 0
  g_gentSamN = 0
  g_gentSamLen = 0
  g_gentSamBuf(0) = 0
  g_gentPlain = 0
  g_gentCut = 0
  ' walk space-separated tokens
  Dim i As Long = 0
  Dim tokStart As Long = 0
  Dim tokIdx As Integer = 0
  While True Do
    Dim c As Integer = line(i)
    If (c = 32) Or (c = 0) Then
      ' token line[tokStart..i) complete
      Dim tlen As Long = i - tokStart
      If tlen > 0 Then
        Dim word(600) As Byte
        MockCopyWord(AddressOf(word(0)), PtrAdd(line, tokStart), tlen, 600)
        If tokIdx = 1 Then
          g_gentMaxNew = MockParseNum(AddressOf(word(0)))
        Else
          If MockHasEq(AddressOf(word(0))) Then
            g_gentOptN = g_gentOptN + 1
            If MockStrEq(AddressOf(word(0)), "clip=1") Then
              g_gentClip = 1
            Else
              ' the sampling words: every "=" word that is not clip/plain/cut
              Dim isSpan As Integer = 0
              If MockStrPrefix(AddressOf(word(0)), "plain=") Then
                isSpan = 1
                MockCopyWord(AddressOf(g_gentPlainBuf(0)), PtrAdd(line, tokStart), tlen, 256)
                g_gentPlain = AddressOf(g_gentPlainBuf(0))
              End If
              If MockStrPrefix(AddressOf(word(0)), "cut=") Then
                isSpan = 1
                MockCopyWord(AddressOf(g_gentCutBuf(0)), PtrAdd(line, tokStart), tlen, 256)
                g_gentCut = AddressOf(g_gentCutBuf(0))
              End If
              If isSpan = 0 Then
                g_gentSamN = g_gentSamN + 1
                ' accumulate the word (comma-separated) for the echo
                If (g_gentSamLen + tlen + 1) < 512 Then
                  If g_gentSamLen > 0 Then
                    g_gentSamBuf(g_gentSamLen) = 44   ' comma
                    g_gentSamLen = g_gentSamLen + 1
                  End If
                  Dim wi As Long = 0
                  While wi < tlen Do
                    g_gentSamBuf(g_gentSamLen + wi) = line(tokStart + wi)
                    wi = wi + 1
                  End While
                  g_gentSamLen = g_gentSamLen + tlen
                  g_gentSamBuf(g_gentSamLen) = 0
                End If
              End If
            End If
          Else
            If g_gentNbytes < 0 Then
              g_gentNbytes = MockParseNum(AddressOf(word(0)))
            End If
          End If
        End If
        tokIdx = tokIdx + 1
      End If
      If c = 0 Then
        Break
      End If
      tokStart = i + 1
    End If
    i = i + 1
  End While
End Sub

' Does the NUL-terminated s start with the NUL-terminated prefix?
Private Function MockStrPrefix(s As Pointer, prefix As Pointer) As Boolean
  Dim i As Long = 0
  While prefix(i) <> 0 Do
    If s(i) <> prefix(i) Then
      Return False
    End If
    i = i + 1
  End While
  Return True
End Function

' M2: skip spaces at line[pos], parse digits, advance pos past them.
' The value, or -1 when no digit stands there.
Private Function MockNumAt(line As Pointer, ByRef pos As Long) As Long
  While line(pos) = 32 Do
    pos = pos + 1
  End While
  Dim v As Long = -1
  While (line(pos) >= 48) And (line(pos) <= 57) Do
    If v < 0 Then
      v = 0
    End If
    v = v * 10 + Long(line(pos) - 48)
    pos = pos + 1
  End While
  Return v
End Function

' M2: scan the held prompt for a marker and fill the script arrays from
' its id list (MockScanScript's parser, over the held text). cont 1 reads
' "MOCKTOK2 " (the continuation pass), falling back to "MOCKTOK "; cont 0
' reads "MOCKTOK " only. The arrays the decode loop reads are always
' g_scriptIds/g_scriptN.
Private Sub MockScanHeld(cont As Integer)
  g_scriptN = 0
  Dim needle As Pointer = "MOCKTOK "
  If cont = 1 Then
    needle = "MOCKTOK2 "
  End If
  Dim nlen As Long = 0
  While needle(nlen) <> 0 Do
    nlen = nlen + 1
  End While
  Dim i As Long = 0
  Dim at As Long = -1
  While (i + nlen) <= g_heldLen Do
    Dim hit As Integer = 1
    Dim j As Long = 0
    While j < nlen Do
      If g_heldText(i + j) <> needle(j) Then
        hit = 0
        Break
      End If
      j = j + 1
    End While
    If hit = 1 Then
      at = i + nlen
      Break
    End If
    i = i + 1
  End While
  If cont = 1 Then
    If at < 0 Then
      MockScanHeld(0)
      Return
    End If
  End If
  If at < 0 Then
    Return
  End If
  i = at
  While (i < g_heldLen) And (g_scriptN < 64) Do
    Dim v As Long = -1
    While i < g_heldLen Do
      Dim c As Integer = Long(g_heldText(i)) And 255
      If (c < 48) Or (c > 57) Then
        Break
      End If
      If v < 0 Then
        v = 0
      End If
      v = v * 10 + Long(c - 48)
      i = i + 1
    End While
    If v >= 0 Then
      g_scriptIds(g_scriptN) = v
      g_scriptN = g_scriptN + 1
    End If
    If (i < g_heldLen) And (g_heldText(i) = 44) Then
      i = i + 1
    Else
      Break
    End If
  End While
End Sub

' Byte-compare two NUL-terminated strings.
Private Function MockStrEq(a As Pointer, b As Pointer) As Boolean
  Dim i As Long = 0
  While True Do
    If a(i) <> b(i) Then
      Return False
    End If
    If a(i) = 0 Then
      Return True
    End If
    i = i + 1
  End While
End Function

' The GEN-id line's facts as the echo reports them (M3): the handle, the
' pass's max_new, and the +csv ids as the wire carried them.
Private Sub MockNoteGenId(maxNewG As Long, handleG As Long)
  g_genIdHandle = handleG
  g_genIdMaxNew = maxNewG
  g_genIdMoreLen = 0
  Dim mi As Integer = 0
  While mi < g_moreN Do
    If mi > 0 Then
      g_genIdMoreBuf(g_genIdMoreLen) = 44
      g_genIdMoreLen = g_genIdMoreLen + 1
    End If
    g_genIdMoreLen = MockPutNum(AddressOf(g_genIdMoreBuf(0)), g_genIdMoreLen, g_moreIds(mi))
    mi = mi + 1
  End While
  If g_genIdMoreLen < 32767 Then
    g_genIdMoreBuf(g_genIdMoreLen) = 0
  End If
End Sub

Private Sub MockEchoGenId()
  Dim envE As Pointer = GetEnv("MOCK_ECHO_GENT")
  If (IsNull(envE)) Or (envE(0) = 0) Then
    Return
  End If
  If g_genIdHandle <= 0 Then
    Return
  End If
  Dim buf(33024) As Byte
  Dim pos As Long = 0
  pos = MockPutStr(AddressOf(buf(0)), pos, "INFO genid_handle=")
  pos = MockPutNum(AddressOf(buf(0)), pos, g_genIdHandle)
  buf(pos) = 32
  pos = pos + 1
  pos = MockPutStr(AddressOf(buf(0)), pos, "genid_maxnew=")
  pos = MockPutNum(AddressOf(buf(0)), pos, g_genIdMaxNew)
  buf(pos) = 32
  pos = pos + 1
  pos = MockPutStr(AddressOf(buf(0)), pos, "genid_more=")
  pos = MockPutStr(AddressOf(buf(0)), pos, AddressOf(g_genIdMoreBuf(0)))
  buf(pos) = 32
  pos = pos + 1
  pos = MockPutStr(AddressOf(buf(0)), pos, "genid_sam=")
  pos = MockPutStr(AddressOf(buf(0)), pos, AddressOf(g_genIdSamBuf(0)))
  buf(pos) = 10
  pos = pos + 1
  MockFlush(AddressOf(buf(0)), pos)
End Sub

' Echo the parsed GENT facts as INFO lines (MOCK_ECHO_GENT=1): the wire is
' then observable from the parent (EngInfoGet), so a test can assert the
' exact GENT the serve layer built.
Private Sub MockEchoGent()
  Dim envE As Pointer = GetEnv("MOCK_ECHO_GENT")
  If (IsNull(envE)) Or (envE(0) = 0) Then
    Return
  End If
  Dim buf(1200) As Byte
  Dim pos As Long = 0
  pos = MockPutStr(AddressOf(buf(0)), pos, "INFO gent_maxnew=")
  pos = MockPutNum(AddressOf(buf(0)), pos, g_gentMaxNew)
  buf(pos) = 32
  pos = pos + 1
  pos = MockPutStr(AddressOf(buf(0)), pos, "gent_nbytes=")
  pos = MockPutNum(AddressOf(buf(0)), pos, g_gentNbytes)
  buf(pos) = 32
  pos = pos + 1
  pos = MockPutStr(AddressOf(buf(0)), pos, "gent_clip=")
  pos = MockPutNum(AddressOf(buf(0)), pos, Long(g_gentClip))
  buf(pos) = 32
  pos = pos + 1
  pos = MockPutStr(AddressOf(buf(0)), pos, "gent_opts=")
  pos = MockPutNum(AddressOf(buf(0)), pos, Long(g_gentOptN))
  buf(pos) = 32
  pos = pos + 1
  pos = MockPutStr(AddressOf(buf(0)), pos, "gent_sam=")
  pos = MockPutNum(AddressOf(buf(0)), pos, Long(g_gentSamN))
  buf(pos) = 32
  pos = pos + 1
  pos = MockPutStr(AddressOf(buf(0)), pos, "gent_samw=")
  pos = MockPutStr(AddressOf(buf(0)), pos, AddressOf(g_gentSamBuf(0)))
  If Not IsNull(g_gentPlain) Then
    buf(pos) = 32
    pos = pos + 1
    pos = MockPutStr(AddressOf(buf(0)), pos, "gent_plain=")
    pos = MockPutStr(AddressOf(buf(0)), pos, g_gentPlain)
  End If
  If Not IsNull(g_gentCut) Then
    buf(pos) = 32
    pos = pos + 1
    pos = MockPutStr(AddressOf(buf(0)), pos, "gent_cut=")
    pos = MockPutStr(AddressOf(buf(0)), pos, g_gentCut)
  End If
  buf(pos) = 10
  pos = pos + 1
  MockFlush(AddressOf(buf(0)), pos)
End Sub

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
  Dim sefd As Integer = IoFdOpen("/dev/stderr", IoO_WRONLY, 0)
  If sefd >= 0 Then
    IoFdWriteAll(sefd, "mock engine up", 14)  ' 14 chars — no NUL terminator leak
    Dim nlbuf(8) As Byte
    nlbuf(0) = 10
    IoFdWriteAll(sefd, AddressOf(nlbuf(0)), 1)
    IoFdClose(sefd)
  End If
  Dim envNo As Pointer = GetEnv("MOCK_NO_READY")
  If (IsNull(envNo)) Or (envNo(0) = 0) Then
    MockOut("INFO mock=1 text_prompt=1 engine=mock-0.1")
    MockOut("READY 4096")
  End If
  ' the overflow threshold, when the test raises it
  Dim envOa As Pointer = GetEnv("MOCK_OVERFLOW_ABOVE")
  If Not IsNull(envOa) Then
    Dim v As Long = 0
    Dim has As Integer = 0
    Dim k As Long = 0
    While envOa(k) >= 48 And envOa(k) <= 57 Do
      v = v * 10 + Long(envOa(k) - 48)
      has = 1
      k = k + 1
    End While
    If has = 1 Then
      g_overflowAbove = v
    End If
  End If

  ' --- control loop ---
  Dim line(8192) As Byte
  Dim out(512) As Byte
  While True Do
    Dim ll As Long = MockReadLine(0, AddressOf(line(0)), 8192)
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
        ' GENT: the full wire (M2): "GENT <max_new>[ k=v ...][ clip=1]
        ' <nbytes>[ plain=...][ cut=...]" + raw prompt bytes.
        MockParseGent(AddressOf(line(0)))
        MockEchoGent()
        Dim maxNew As Long = g_gentMaxNew
        Dim nbytes As Long = g_gentNbytes
        If maxNew < 0 Then
          maxNew = 0
        End If
        If nbytes < 0 Then
          nbytes = 0
        End If
        Dim origNbytes As Long = nbytes
        If nbytes > 65536 Then
          nbytes = 65536
        End If
        MockReadExact(0, AddressOf(g_prompt(0)), nbytes)
        If origNbytes > nbytes Then
          ' Drain the excess: the parent writes all origNbytes to our stdin,
          ' and unread pipe bytes block its write once the pipe fills (a
          ' deadlock for any prompt over ~64 KiB). Consume and discard.
          Dim drainLeft As Long = origNbytes - nbytes
          Dim drainBuf(4096) As Byte
          While drainLeft > 0 Do
            Dim dchunk As Long = drainLeft
            If dchunk > 4096 Then
              dchunk = 4096
            End If
            Dim dr As Long = IoFdRead(0, AddressOf(drainBuf(0)), dchunk)
            If dr <= 0 Then
              Break
            End If
            drainLeft = drainLeft - dr
          End While
        End If
        g_promptLen = nbytes
        MockScanScript()
        If maxNew > g_overflowAbove Then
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
            kill(ProcGetPid(), 9)
          End If
          If MockPromptFind("HANGME") Then
            TimeSleepUs(10000000)
          End If
          ' Decode: min(max_new, 5) tokens by default — or the scripted
          ' ids when the prompt carried a MOCKTOK list — 20 ms apart,
          ' STOP/QUIT checked between.
          Dim count As Long = 0
          Dim ti As Long = 0
          Dim stopNow As Integer = 0
          Dim limit As Long = 5
          If g_scriptN > 0 Then
            limit = Long(g_scriptN)
            If (maxNew > 0) And (maxNew < limit) Then
              limit = maxNew
            End If
          Else
            If maxNew < limit Then
              limit = maxNew
            End If
          End If
          While (ti < limit) And (stopNow = 0) Do
            If ti > 0 Then
              TimeSleepUs(20000)
            End If
            If MockStdinReady() Then
              Dim cl As Long = MockReadLine(0, AddressOf(line(0)), 8192)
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
              Dim tid As Long = 1000 + ti
              If g_scriptN > 0 Then
                tid = g_scriptIds(ti)
              End If
              tpos = MockPutStr(AddressOf(out(0)), tpos, "T ")
              tpos = MockPutNum(AddressOf(out(0)), tpos, tid)
              out(tpos) = 10
              MockFlush(AddressOf(out(0)), tpos + 1)
              count = count + 1
            End If
            ti = ti + 1
          End While
          ' DONE <generated> <prompt_tokens> <prompt_ms> <decode_ms> <finish>
          ' (Python's _parse_done field order; the mock's prompt "tokens"
          ' are its body bytes — it does not tokenize).
          Dim dpos As Long = 0
          dpos = MockPutStr(AddressOf(out(0)), dpos, "DONE ")
          dpos = MockPutNum(AddressOf(out(0)), dpos, count)
          dpos = MockPutStr(AddressOf(out(0)), dpos, " ")
          dpos = MockPutNum(AddressOf(out(0)), dpos, nbytes)
          dpos = MockPutStr(AddressOf(out(0)), dpos, " 0 0 stop")
          out(dpos) = 10
          MockFlush(AddressOf(out(0)), dpos + 1)
        End If
      Else
        If (line(0) = 80) And (line(1) = 82) And (line(2) = 79) And (line(3) = 77) And (line(4) = 80) And (line(5) = 84) And (line(6) = 32) Then
          ' PROMPT <nbytes>[ plain=...][ cut=...]: register the held prompt
          ' (M2). The mock does not tokenize: the pseudo token count is the
          ' body byte count. The answer: "PROMPT <handle> <n>".
          Dim posP As Long = 7
          Dim nbytesP As Long = MockNumAt(AddressOf(line(0)), ByRef posP)
          If nbytesP < 0 Then
            nbytesP = 0
          End If
          Dim origP As Long = nbytesP
          If nbytesP > 65536 Then
            nbytesP = 65536
          End If
          MockReadExact(0, AddressOf(g_heldText(0)), nbytesP)
          Dim drainP As Long = origP - nbytesP
          Dim drainPBuf(4096) As Byte
          While drainP > 0 Do
            Dim dpc As Long = drainP
            If dpc > 4096 Then
              dpc = 4096
            End If
            Dim drp As Long = IoFdRead(0, AddressOf(drainPBuf(0)), dpc)
            If drp <= 0 Then
              Break
            End If
            drainP = drainP - drp
          End While
          g_heldLen = nbytesP
          g_heldN = nbytesP
          g_heldHandle = g_nextHandle
          g_nextHandle = g_nextHandle + 1
          g_heldActive = 1
          Dim epp As Long = 0
          epp = MockPutStr(AddressOf(out(0)), epp, "PROMPT ")
          epp = MockPutNum(AddressOf(out(0)), epp, g_heldHandle)
          epp = MockPutStr(AddressOf(out(0)), epp, " ")
          epp = MockPutNum(AddressOf(out(0)), epp, g_heldN)
          out(epp) = 10
          MockFlush(AddressOf(out(0)), epp + 1)
        Else
          If (line(0) = 71) And (line(1) = 69) And (line(2) = 78) And (line(3) = 32) Then
            ' GEN-id (M2): "GEN <max_new>[ k=v...][ gprompt=N] #<handle>[+id,id,...]"
            ' — the held prompt plus the ids this request adds after it; what
            ' follows the held prompt is the reply so far.
            Dim posG As Long = 4
            Dim maxNewG As Long = MockNumAt(AddressOf(line(0)), ByRef posG)
            If maxNewG < 0 Then
              maxNewG = 0
            End If
            g_moreN = 0
            g_genIdSamLen = 0
            g_genIdSamBuf(0) = 0
            Dim handleG As Long = -1
            While posG < ll Do
              While line(posG) = 32 Do
                posG = posG + 1
              End While
              If posG >= ll Then
                Break
              End If
              If line(posG) = 35 Then
                posG = posG + 1
                handleG = MockNumAt(AddressOf(line(0)), ByRef posG)
                If line(posG) = 43 Then
                  posG = posG + 1
                  While posG < ll Do
                    Dim vg As Long = MockNumAt(AddressOf(line(0)), ByRef posG)
                    If vg < 0 Then
                      Break
                    End If
                    If g_moreN < 4096 Then
                      g_moreIds(g_moreN) = vg
                      g_moreN = g_moreN + 1
                    End If
                    If line(posG) = 44 Then
                      posG = posG + 1
                    Else
                      Break
                    End If
                  End While
                End If
                Break
              Else
                Dim ws As Long = posG
                While (posG < ll) And (line(posG) <> 32) Do
                  posG = posG + 1
                End While
                ' a k=v key word (not the handle, not the csv): the echo's
                ' sam — the wire's sampling keys, in order
                Dim hasEq As Integer = 0
                Dim wk As Long = ws
                While wk < posG Do
                  If line(wk) = 61 Then
                    hasEq = 1
                    Break
                  End If
                  wk = wk + 1
                End While
                If hasEq = 1 Then
                  Dim wkc As Integer = Integer(posG - ws)
                  If (g_genIdSamLen + Long(wkc) + 1) < 250 Then
                    If g_genIdSamLen > 0 Then
                      g_genIdSamBuf(g_genIdSamLen) = 44   ' comma: an INFO value ends at a space
                      g_genIdSamLen = g_genIdSamLen + 1
                    End If
                    Dim ki As Integer = 0
                    While ki < wkc Do
                      g_genIdSamBuf(g_genIdSamLen) = line(ws + Long(ki))
                      g_genIdSamLen = g_genIdSamLen + 1
                      ki = ki + 1
                    End While
                    g_genIdSamBuf(g_genIdSamLen) = 0
                  End If
                End If
              End If
            End While
            ' record the line's facts for the echo (MOCK_ECHO_GENT)
            MockNoteGenId(maxNewG, handleG)
            MockEchoGenId()
            If (handleG < 0) Or (g_heldActive = 0) Or (handleG <> g_heldHandle) Then
              MockOut("ERR the held prompt is gone")
            Else
              If g_moreN > 0 Then
                MockScanHeld(1)
              Else
                MockScanHeld(0)
              End If
              If maxNewG > g_overflowAbove Then
                Dim eposG As Long = 0
                eposG = MockPutStr(AddressOf(out(0)), eposG, "ERR context_overflow prompt=8 max_new=")
                eposG = MockPutNum(AddressOf(out(0)), eposG, maxNewG)
                eposG = MockPutStr(AddressOf(out(0)), eposG, " context=4096: mock overflow")
                out(eposG) = 10
                MockFlush(AddressOf(out(0)), eposG + 1)
              Else
                Dim pposG As Long = 0
                pposG = MockPutStr(AddressOf(out(0)), pposG, "PT ")
                pposG = MockPutNum(AddressOf(out(0)), pposG, g_heldN)
                pposG = MockPutStr(AddressOf(out(0)), pposG, " ")
                pposG = MockPutNum(AddressOf(out(0)), pposG, maxNewG)
                out(pposG) = 10
                MockFlush(AddressOf(out(0)), pposG + 1)
                pposG = 0
                pposG = MockPutStr(AddressOf(out(0)), pposG, "PP ")
                pposG = MockPutNum(AddressOf(out(0)), pposG, g_heldN)
                out(pposG) = 32
                pposG = pposG + 1
                pposG = MockPutNum(AddressOf(out(0)), pposG, g_heldN)
                out(pposG) = 10
                MockFlush(AddressOf(out(0)), pposG + 1)
                Dim countG As Long = 0
                Dim tiG As Long = 0
                Dim stopG As Integer = 0
                Dim limitG As Long = 5
                If g_scriptN > 0 Then
                  limitG = Long(g_scriptN)
                  If (maxNewG > 0) And (maxNewG < limitG) Then
                    limitG = maxNewG
                  End If
                Else
                  If maxNewG < limitG Then
                    limitG = maxNewG
                  End If
                End If
                While (tiG < limitG) And (stopG = 0) Do
                  If tiG > 0 Then
                    TimeSleepUs(20000)
                  End If
                  If MockStdinReady() Then
                    Dim clG As Long = MockReadLine(0, AddressOf(line(0)), 8192)
                    If clG < 0 Then
                      _exit(0)
                    End If
                    line(clG) = 0
                    If MockIsQuit(AddressOf(line(0))) Then
                      _exit(0)
                    End If
                    If MockIsStop(AddressOf(line(0))) Then
                      stopG = 1
                    End If
                  End If
                  If stopG = 0 Then
                    Dim tposG As Long = 0
                    Dim tidG As Long = 1000 + tiG
                    If g_scriptN > 0 Then
                      tidG = g_scriptIds(tiG)
                    End If
                    tposG = MockPutStr(AddressOf(out(0)), tposG, "T ")
                    tposG = MockPutNum(AddressOf(out(0)), tposG, tidG)
                    out(tposG) = 10
                    MockFlush(AddressOf(out(0)), tposG + 1)
                    countG = countG + 1
                  End If
                  tiG = tiG + 1
                End While
                Dim dposG As Long = 0
                dposG = MockPutStr(AddressOf(out(0)), dposG, "DONE ")
                dposG = MockPutNum(AddressOf(out(0)), dposG, countG)
                dposG = MockPutStr(AddressOf(out(0)), dposG, " ")
                dposG = MockPutNum(AddressOf(out(0)), dposG, g_heldN)
                dposG = MockPutStr(AddressOf(out(0)), dposG, " 0 0 stop")
                out(dposG) = 10
                MockFlush(AddressOf(out(0)), dposG + 1)
              End If
            End If
          Else
            If (line(0) = 80) And (line(1) = 70) And (line(2) = 82) And (line(3) = 69) And (line(4) = 69) And (line(5) = 32) Then
              ' PFREE <handle>: forget the held prompt. No answer.
              Dim posF As Long = 6
              Dim hF As Long = MockNumAt(AddressOf(line(0)), ByRef posF)
              If (hF = g_heldHandle) And (g_heldActive = 1) Then
                g_heldActive = 0
                g_heldLen = 0
                g_heldN = 0
              End If
            End If
          End If
        End If
      End If
      ' Unknown commands: ignored.
    End If
  End While
  Return 0
End Function