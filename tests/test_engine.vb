' verbose-basalt engine supervisor test suite (P0.2 M1).
'
' Drives the real supervisor code against tests/mock/mock_engine (a
' scripted protocol stand-in — no GPU, no model): start/READY/INFO, GENT
' request events, ERR, STOP, READY timeout, exec failure, shutdown.

Include "engine.vb"
Include "../../verbose-lang/tests/harness.vb"

Declare Function setenv(name As Pointer, value As Pointer, overwrite As Integer) As Integer
Declare Function unsetenv(name As Pointer) As Integer

Private Static g_mockPath As Pointer = "tests/mock/mock_engine"
Private Static g_logPath As Pointer = "/tmp/vb_basalt_mock.log"

' --- test callback state (reset per request) ---
Private Static g_tokCount As Integer = 0
Private Static g_sawProgress As Integer = 0
Private Static g_sawPretoken As Integer = 0
Private Static g_lastKind As Integer = 0
Private Static g_errLine As Pointer = 0

Private Function TCallback(kind As Integer, data As Pointer, dataLen As Long) As Integer
  If kind = ENG_EV_TOKEN Then
    g_tokCount = g_tokCount + 1
  End If
  If kind = ENG_EV_PROGRESS Then
    g_sawProgress = 1
  End If
  If kind = ENG_EV_PRETOKEN Then
    g_sawPretoken = 1
  End If
  If kind = ENG_EV_ERR Then
    If Not IsNull(g_errLine) Then
      Free(g_errLine)
    End If
    g_errLine = Malloc(Long(dataLen) + 1)
    If Not IsNull(g_errLine) Then
      Dim i As Long = 0
      While i < dataLen Do
        g_errLine(i) = data(i)
        i = i + 1
      End While
      g_errLine(dataLen) = 0
    End If
  End If
  g_lastKind = kind
  Return 0
End Function

Private Sub TResetEvents()
  g_tokCount = 0
  g_sawProgress = 0
  g_sawPretoken = 0
  g_lastKind = 0
End Sub

Private Function TStartMock(readyTimeoutMs As Long) As Integer
  Dim argv(2) As Pointer
  argv(0) = g_mockPath
  argv(1) = 0
  Dim rc As Integer = EngStart(g_mockPath, 0, AddressOf(argv(0)), g_logPath, readyTimeoutMs)
  Return rc
End Function

' Read a whole small file into a NUL-terminated stack buffer; length or -1.
Private Function TReadSmallFile(path As Pointer, buf As Pointer, cap As Long) As Long
  Dim fd As Integer = open(path, 0, 0)
  If fd < 0 Then
    Return -1
  End If
  Dim n As Long = read(fd, buf, cap - 1)
  close(fd)
  If n < 0 Then
    Return -1
  End If
  buf(n) = 0
  Return n
End Function

Test "engine: generate before start is refused"
  TResetEvents()
  Assert EngGenerate(1, "x", 1, AddressOf(TCallback)) = ENG_GEN_NOT_READY
  Assert EngQuit() = -1  ' nothing running
End Test

Test "engine: start, READY, INFO facts, quit, stderr log"
  Assert ProcAccess(g_mockPath, PROC_F_OK)
  Assert system("rm -f /tmp/vb_basalt_mock.log") = 0
  Assert TStartMock(5000) = ENG_OK
  Assert EngIsReady()
  Assert EngReadyCtx() = Long(4096)
  Assert Not EngCanStop()
  Dim v As Pointer = EngInfoGet("mock")
  Assert Not IsNull(v)
  Assert strcmp(v, "1") = 0
  v = EngInfoGet("text_prompt")
  Assert Not IsNull(v)
  Assert strcmp(v, "1") = 0
  v = EngInfoGet("engine")
  Assert Not IsNull(v)
  Assert strcmp(v, "mock-0.1") = 0
  Assert IsNull(EngInfoGet("no_such_key"))
  Assert EngQuit() = 0
  Assert Not EngIsReady()
  ' The stderr pump landed the mock's startup line in the log file.
  Dim buf(512) As Byte
  Assert TReadSmallFile(g_logPath, AddressOf(buf(0)), 512) >= 0
  Assert Not IsNull(strstr(AddressOf(buf(0)), "mock engine up"))
End Test

Test "engine: GENT request — PT/PP/T events + DONE, twice in a row"
  Assert TStartMock(5000) = ENG_OK
  TResetEvents()
  Dim rc As Integer = EngGenerate(5, "hello mock", 10, AddressOf(TCallback))
  Assert rc = ENG_GEN_DONE
  Assert g_tokCount = 5
  Assert g_sawProgress = 1
  Assert g_sawPretoken = 1
  Assert g_lastKind = ENG_EV_DONE
  ' Second request on the same engine (keep-alive equivalent).
  TResetEvents()
  rc = EngGenerate(2, "x", 1, AddressOf(TCallback))
  Assert rc = ENG_GEN_DONE
  Assert g_tokCount = 2
  Assert EngQuit() = 0
End Test

Test "engine: EngGenerateEx — sampling words, clip, plain/cut spans on the wire"
  Assert setenv("MOCK_ECHO_GENT", "1", 1) = 0
  Assert TStartMock(5000) = ENG_OK
  TResetEvents()
  Dim plainA(2) As Integer = (0, 5)
  Dim plainB(2) As Integer = (5, 12)
  Dim cutA(1) As Integer = (5)
  Dim opts As EngGenOpts
  opts.maxNew = 64
  opts.samplingWords = " temperature=0.7 top_p=0.9"
  opts.clip = 1
  opts.plainStarts = AddressOf(plainA(0))
  opts.plainEnds = AddressOf(plainB(0))
  opts.plainCount = 2
  opts.cuts = AddressOf(cutA(0))
  opts.cutCount = 1
  Dim rc2 As Integer = EngGenerateEx(opts, "hello world!", 12, AddressOf(TCallback))
  Assert rc2 = ENG_GEN_DONE
  Assert g_tokCount = 5
  ' The mock echoed the parsed wire back as INFO facts.
  Assert strcmp(EngInfoGet("gent_maxnew"), "64") = 0
  Assert strcmp(EngInfoGet("gent_nbytes"), "12") = 0
  Assert strcmp(EngInfoGet("gent_clip"), "1") = 0
  Assert strcmp(EngInfoGet("gent_opts"), "5") = 0
  Assert strcmp(EngInfoGet("gent_plain"), "plain=0:5,5:12") = 0
  Assert strcmp(EngInfoGet("gent_cut"), "cut=5") = 0
  Assert EngQuit() = 0
  Assert unsetenv("MOCK_ECHO_GENT") = 0
End Test

Test "engine: ERR line fails the request; engine stays usable"
  Assert TStartMock(5000) = ENG_OK
  If Not IsNull(g_errLine) Then
    Free(g_errLine)
    g_errLine = 0
  End If
  TResetEvents()
  Assert EngGenerate(2000, "big", 3, AddressOf(TCallback)) = ENG_GEN_FAILED
  Assert Not IsNull(g_errLine)
  Assert Not IsNull(strstr(g_errLine, "context_overflow"))
  ' The engine must still serve after an ERR.
  TResetEvents()
  Assert EngGenerate(1, "x", 1, AddressOf(TCallback)) = ENG_GEN_DONE
  Assert g_tokCount = 1
  Assert EngQuit() = 0
End Test

Private Static g_stopGenRc As Integer = -99

Private Function TStopGenWrapper(arg As Pointer) As Pointer
  TResetEvents()
  g_stopGenRc = EngGenerate(5, "stop me", 7, AddressOf(TCallback))
  Return 0
End Function

Test "engine: STOP ends an in-flight request early"
  Assert TStartMock(5000) = ENG_OK
  g_stopGenRc = -99
  Dim tid As Long = 0
  Assert ThreadSpawn(AddressOf(TStopGenWrapper), 0, ByRef tid)
  ' Wait until the first token proves the decode is in flight, then STOP.
  Dim guard As Integer = 0
  While (g_tokCount = 0) And (guard < 1000) Do
    usleep(1000)
    guard = guard + 1
  End While
  Assert g_tokCount >= 1
  usleep(25000)
  EngStopRequest()
  Assert ThreadJoin(tid, 0) = 0
  Assert g_stopGenRc = ENG_GEN_DONE
  Assert g_tokCount >= 1
  Assert g_tokCount <= 4  ' stopped early, not the full 5
  Assert EngQuit() = 0
End Test

Test "engine: READY timeout tears the engine down"
  Assert setenv("MOCK_NO_READY", "1", 1) = 0
  Assert TStartMock(300) = ENG_READY_TIMEOUT
  Assert Not EngIsReady()
  Assert unsetenv("MOCK_NO_READY") = 0
End Test

Test "engine: exec failure reports died-early"
  Dim argv(2) As Pointer
  argv(0) = "/vb_nonexistent_engine_xyz"
  argv(1) = 0
  Assert EngStart("/vb_nonexistent_engine_xyz", 0, AddressOf(argv(0)), g_logPath, 2000) = ENG_DIED_EARLY
  Assert Not EngIsReady()
End Test

' =============================================================================
' M2: crash detection, restart policy, silence watchdog
' =============================================================================

' Clean slate for the next test: an aborted assert leaks a live engine
' (and its watchdog) into the following test, so every M2 test starts here.
' Crash/hang modes are prompt-triggered (CRASHME/HANGME) — no env state.
Private Sub TCleanup()
  Dim rc As Integer = EngQuit()
  rc = unsetenv("MOCK_NO_READY")
End Sub

' Wait for the watchdog to perform `want` respawns — the honest restart
' signal (EngIsReady() is stale-true between a crash and the watchdog).
Private Function TWaitRestarts(want As Integer, guardMs As Integer) As Boolean
  Dim guard As Integer = 0
  While (EngRestartCount() < want) And (guard < guardMs) Do
    usleep(50000)
    guard = guard + 1
  End While
  Return EngRestartCount() >= want
End Function

' Wait until a (re)spawned engine reports READY; True within guardMs*50 ms.
' Call only AFTER TWaitRestarts confirmed the respawn (the restart gap has
' ready=0, so this cannot be fooled by the pre-crash stale flag).
Private Function TWaitReady(guardMs As Integer) As Boolean
  Dim guard As Integer = 0
  While (Not EngIsReady()) And (guard < guardMs) Do
    usleep(50000)
    guard = guard + 1
  End While
  Return EngIsReady()
End Function

' Wait until the slot goes idle (watchdog gave up); True within guardMs*50 ms.
Private Function TWaitIdle(guardMs As Integer) As Boolean
  Dim guard As Integer = 0
  While EngIsReady() And (guard < guardMs) Do
    usleep(50000)
    guard = guard + 1
  End While
  Return Not EngIsReady()
End Function

Test "engine: M2 crash mid-request fails it; restart policy respawns"
  TCleanup()
  EngSetRestartPolicy(1, 3)
  Assert TStartMock(5000) = ENG_OK
  ' First request: a CRASHME prompt makes the engine SIGKILL itself after PT/PP.
  TResetEvents()
  Assert EngGenerate(5, "CRASHME now", 10, AddressOf(TCallback)) = ENG_GEN_EOF
  ' The watchdog (100 ms tick) respawns; wait for the respawn, then READY.
  Assert TWaitRestarts(1, 100)
  Assert TWaitReady(100)
  Assert EngDeathCount() = 1
  ' Second request on the respawned engine works (no CRASHME this time).
  TResetEvents()
  Assert EngGenerate(5, "hello there", 11, AddressOf(TCallback)) = ENG_GEN_DONE
  Assert g_tokCount = 5
  Assert EngQuit() = 0
End Test

Test "engine: M2 restart cap stops a crash-looping engine"
  TCleanup()
  EngSetRestartPolicy(1, 2)
  Assert TStartMock(5000) = ENG_OK
  ' Crash 1 -> restart 1.
  Assert EngGenerate(5, "CRASHME a", 9, AddressOf(TCallback)) = ENG_GEN_EOF
  Assert TWaitRestarts(1, 100)
  Assert TWaitReady(100)
  ' Crash 2 -> restart 2.
  Assert EngGenerate(5, "CRASHME b", 9, AddressOf(TCallback)) = ENG_GEN_EOF
  Assert TWaitRestarts(2, 100)
  Assert TWaitReady(100)
  ' Crash 3 -> cap reached (2 >= 2): the slot drops to idle, no respawn.
  Assert EngGenerate(5, "CRASHME c", 9, AddressOf(TCallback)) = ENG_GEN_EOF
  Assert TWaitIdle(100)
  Assert EngDeathCount() = 3
  Assert EngQuit() = -1  ' slot idle: nothing to quit (watchdog joined anyway)
End Test

Test "engine: M2 restart disabled: crash leaves the slot idle (lazy parity)"
  TCleanup()
  EngSetRestartPolicy(0, 0)
  Assert TStartMock(5000) = ENG_OK
  Assert EngGenerate(5, "CRASHME!", 8, AddressOf(TCallback)) = ENG_GEN_EOF
  ' The watchdog reaps and drops the slot; no respawn (Python parity: the
  ' serve layer restarts lazily on the next request).
  Assert TWaitIdle(100)
  Assert EngQuit() = -1
  Assert EngDeathCount() = 1
  ' A fresh start works again.
  Assert TStartMock(5000) = ENG_OK
  Assert EngGenerate(1, "x", 1, AddressOf(TCallback)) = ENG_GEN_DONE
  Assert EngQuit() = 0
End Test

Test "engine: M2 silence watchdog kills a hung engine"
  TCleanup()
  EngSetRestartPolicy(0, 0)
  EngSetSilenceTimeoutMs(300)
  Assert TStartMock(5000) = ENG_OK
  ' A HANGME prompt makes the engine go silent; EngGenerate blocks ~300 ms,
  ' then the watchdog SIGKILLs it and the request ends with EOF.
  Dim rc As Integer = EngGenerate(5, "HANGME now", 9, AddressOf(TCallback))
  Assert rc = ENG_GEN_EOF
  Assert EngSilenced()
  ' The watchdog reaps + drops the slot (policy off) on its 100 ms tick;
  ' only after that is the recorded exit outcome meaningful.
  Assert TWaitIdle(100)
  Assert EngLastTermSig() = 9
  Assert EngDeathCount() = 1
  ' Restore defaults so later suites stay hermetic.
  EngSetSilenceTimeoutMs(300000)
End Test
Test "engine: M2 held prompts — register, generate, continue, free"
  TCleanup()
  Assert TStartMock(5000) = ENG_OK
  If Not IsNull(g_errLine) Then
    Free(g_errLine)
    g_errLine = 0
  End If
  ' the registration: the mock holds the text and answers the pseudo token
  ' count (its body bytes — the mock does not tokenize)
  Dim prompt As Pointer = "MOCKTOK 20,6,21 MOCKTOK2 17,17"
  Dim plen As Long = 0
  While prompt(plen) <> 0 Do
    plen = plen + 1
  End While
  Dim n As Long = 0
  Dim ropts As EngGenOpts
  ropts.maxNew = 0
  ropts.samplingWords = 0
  ropts.clip = 0
  ropts.plainStarts = 0
  ropts.plainEnds = 0
  ropts.plainCount = 0
  ropts.cuts = 0
  ropts.cutCount = 0
  Dim h As Long = EngRegisterPrompt(ropts, prompt, plen, ByRef n)
  Assert h > 0
  Assert n = plen
  ' pass 1: GEN #handle — the MOCKTOK script (3 tokens)
  TResetEvents()
  Dim io As EngIdOpts
  io.maxNew = 10
  io.samplingWords = 0
  io.handle = h
  io.moreIds = 0
  io.moreN = 0
  io.gprompt = 0
  Assert EngGenerateIds(io, AddressOf(TCallback), 0, 0) = ENG_GEN_DONE
  Assert g_tokCount = 3
  ' the continuation: GEN #handle+ids — the MOCKTOK2 script (2 tokens)
  Dim seg(2) As Long
  seg(0) = 17
  seg(1) = 17
  io.moreIds = AddressOf(seg(0))
  io.moreN = 2
  TResetEvents()
  Assert EngGenerateIds(io, AddressOf(TCallback), 0, 0) = ENG_GEN_DONE
  Assert g_tokCount = 2
  ' free: PFREE makes the handle gone; the next GEN fails on the ERR line
  Assert EngFreePrompt(h) = 0
  TResetEvents()
  Assert EngGenerateIds(io, AddressOf(TCallback), 0, 0) = ENG_GEN_FAILED
  Assert Not IsNull(g_errLine)
  Assert Not IsNull(strstr(g_errLine, "held prompt is gone"))
  Assert EngQuit() = 0
End Test
