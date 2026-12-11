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
  Assert pthread_create(AddressOf(tid), 0, AddressOf(TStopGenWrapper), 0) = 0
  ' Wait until the first token proves the decode is in flight, then STOP.
  Dim guard As Integer = 0
  While (g_tokCount = 0) And (guard < 1000) Do
    usleep(1000)
    guard = guard + 1
  End While
  Assert g_tokCount >= 1
  usleep(25000)
  EngStopRequest()
  Assert pthread_join(tid, 0) = 0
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