' verbose-basalt src/engine.vb — engine supervisor for the Basalt C++/CUDA
' engine (P0.2 M1: solo/text GENT core).
'
' The engine (Forks/basalt/bin/basalt --serve) is driven over a line
' protocol on stdin/stdout (observed in Forks/basalt/serve/engine/process.py):
'   engine stdout:  "INFO k=v ..." lines, then "READY <ctx> [stop]", then
'                   per-request PT/PP/RESUME/T/P lines and a final DONE or ERR
'   engine stderr:  free-form log lines (pumped to the log file here)
'   server -> engine stdin: "GENT <max_new> <nbytes>\n" + raw UTF-8 prompt
'                   (solo text path — the Python server uses only GENT),
'                   plus control: STOP, QUIT (STATS is P2)
'   non-reply lines (INFO/CONV/AUTO_FLAGS/VRAM/YIELDED/TRACE/REUSED):
'                   recognized, never part of a request
'
' Threading: one reader thread (stdout line pump + dispatch), one stderr
' pump thread (log file), the caller thread blocks in EngGenerate. One
' engine per process (Basalt runs exactly one — same single-slot model as
' verbose-http); a multi-engine refactor is a later milestone if needed.
'
' Process primitives come from std/process.vb (fork/execvp/waitpid/kill/
' pipe/dup2/_exit); stdio wiring is raw dup2 in the child between fork and
' execvp. Self-contained: no strings.vb dependency (itoa is hand-rolled).

Include "process.vb"
Include "sync.vb"

' Library version marker: 0 = skeleton, 1 = P0.2 M1 (engine supervisor core).
Public Static BASALT_SERVE_VERSION As Long = 1

' Extra libc FFI (real symbols; duplicate Declare across units is legal).
Declare Function read(fd As Integer, buf As Pointer, count As Long) As Long
Declare Function write(fd As Integer, buf As Pointer, count As Long) As Long
Declare Function poll(fds As Pointer, nfds As Integer, timeoutMs As Integer) As Integer
Declare Function usleep(usec As Long) As Integer
Declare Function open(path As Pointer, flags As Integer, mode As Integer) As Integer
Declare Function close(fd As Integer) As Integer
Declare Function chdir(path As Pointer) As Integer
Declare Function strlen(s As Pointer) As Long
Declare Function pthread_create(tid As Pointer, attr As Pointer, start As FuncPtr(arg As Pointer) As Pointer, arg As Pointer) As Integer
Declare Function pthread_join(tid As Long, retval As Pointer) As Integer

' --- open() flags for the log file (Linux/macOS agree) ---
Private Static ENG_O_WRONLY As Integer = 1
Private Static ENG_O_CREAT As Integer = 64
Private Static ENG_O_TRUNC As Integer = 512
Private Static ENG_LOG_MODE As Integer = 420 ' 0644

' --- engine line-buffer cap (a line this long is a protocol violation) ---
Private Static ENG_MAX_LINE As Long = 1048576

' --- callback event kinds (data = the WHOLE line incl. prefix, zero-copy,
'     valid only during the callback; the callback must not call Eng* APIs) ---
Public Static ENG_EV_TOKEN As Integer = 1     ' T <id>
Public Static ENG_EV_LOGPROB As Integer = 2   ' P <id> <lp> [...] (logprobs=K)
Public Static ENG_EV_PROGRESS As Integer = 3  ' PP <read> <total> ...
Public Static ENG_EV_PRETOKEN As Integer = 4  ' PT <n> <max_new>
Public Static ENG_EV_RESUME As Integer = 5    ' RESUME <n>
Public Static ENG_EV_DONE As Integer = 6      ' DONE ... (request end)
Public Static ENG_EV_ERR As Integer = 7       ' ERR ... (request failed)

' --- EngStart return codes ---
Public Static ENG_OK As Integer = 0
Public Static ENG_FORK_FAIL As Integer = -1
Public Static ENG_DIED_EARLY As Integer = -2   ' exited before READY
Public Static ENG_READY_TIMEOUT As Integer = -3

' --- EngGenerate return codes (negative values stay far from EngStart's
' range so a failure can never be misread across the two APIs) ---
Public Static ENG_GEN_NOT_READY As Integer = -101
Public Static ENG_GEN_BUSY As Integer = -102
Public Static ENG_GEN_DONE As Integer = 0      ' DONE received
Public Static ENG_GEN_FAILED As Integer = 1    ' ERR received
Public Static ENG_GEN_EOF As Integer = 2       ' engine died mid-request

' =============================================================================
' State (single engine slot)
' =============================================================================

Private Static g_lock As SpinLock
Private Static g_wlock As SpinLock   ' serializes stdin writes (GENT/STOP/QUIT)
Private Static g_pid As Integer = -1
Private Static g_alive As Integer = 0
Private Static g_ready As Integer = 0
Private Static g_readyCtx As Long = 0
Private Static g_canStop As Integer = 0
Private Static g_eof As Integer = 0
Private Static g_toEngW As Integer = -1   ' parent: write end of engine stdin
Private Static g_fromEngR As Integer = -1 ' parent: read end of engine stdout
Private Static g_errR As Integer = -1     ' parent: read end of engine stderr
Private Static g_logFd As Integer = -1
Private Static g_tidRead As Long = 0
Private Static g_tidErr As Long = 0

' Reader-thread line buffer (only the reader touches it).
Private Static g_lineBuf As Pointer = 0
Private Static g_lineCap As Long = 0
Private Static g_lineUsed As Long = 0

' Active request (GENT-only in M1; serialized — one at a time).
Private Static g_reqActive As Integer = 0
Private Static g_reqDone As Integer = 0
Private Static g_reqRc As Integer = 0
Private Static g_reqCb As FuncPtr(kind As Integer, data As Pointer, dataLen As Long) As Integer

' INFO fact table (latest value per key; strings are heap-copied).
Private Static g_infoKey(64) As Pointer
Private Static g_infoVal(64) As Pointer
Private Static g_infoN As Integer = 0

' =============================================================================
' Small helpers
' =============================================================================

' Does line[0..len) start with the NUL-terminated prefix?
Private Function EngLineHasPrefix(line As Pointer, len As Long, prefix As Pointer) As Boolean
  Dim i As Long = 0
  While prefix(i) <> 0 Do
    If i >= len Then
      Return False
    End If
    If line(i) <> prefix(i) Then
      Return False
    End If
    i = i + 1
  End While
  Return True
End Function

' Byte-compare n bytes at a against the NUL-terminated b.
Private Function EngMemEqN(a As Pointer, b As Pointer, n As Long) As Boolean
  Dim i As Long = 0
  While i < n Do
    If a(i) <> b(i) Then
      Return False
    End If
    i = i + 1
  End While
  Return True
End Function

Private Sub EngCopyBytes(dst As Pointer, src As Pointer, n As Long)
  Dim i As Long = 0
  While i < n Do
    dst(i) = src(i)
    i = i + 1
  End While
End Sub

' Parse a non-negative decimal at s; -1 when no digits are present.
Private Function EngParseNum(s As Pointer) As Long
  Dim v As Long = 0
  Dim any As Integer = 0
  Dim c As Integer = s(0)
  While (c >= 48) And (c <= 57) Do
    v = v * Long(10) + Long(c - 48)
    any = 1
    c = s(1)
    s = PtrAdd(s, 1)
  End While
  If any = 0 Then
    Return -1
  End If
  Return v
End Function

' Append the decimal digits of a non-negative Long at buf[pos]; return the
' NEW position (callers must NOT re-add it — verbose-http M2 lesson).
Private Function EngPutNum(buf As Pointer, pos As Long, v As Long) As Long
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

' Case-insensitive 4-byte compare at p against a 4-char literal.
Private Function EngCaseEq4(p As Pointer, lit As Pointer) As Boolean
  Dim i As Integer = 0
  While i < 4 Do
    Dim ca As Integer = p(i)
    Dim cb As Integer = lit(i)
    If (ca >= 65) And (ca <= 90) Then
      ca = ca + 32
    End If
    If (cb >= 65) And (cb <= 90) Then
      cb = cb + 32
    End If
    If ca <> cb Then
      Return False
    End If
    i = i + 1
  End While
  Return True
End Function

' =============================================================================
' INFO fact table
' =============================================================================

' Set key=value (heap copies; overwrites in place when the key exists).
Private Sub EngInfoSet(key As Pointer, keyLen As Integer, val As Pointer, valLen As Integer)
  Dim i As Integer = 0
  While i < g_infoN Do
    If Integer(strlen(g_infoKey(i))) = Integer(keyLen) Then
      If EngMemEqN(g_infoKey(i), key, Long(keyLen)) Then
        Dim nv As Pointer = Malloc(Long(valLen) + 1)
        If Not IsNull(nv) Then
          EngCopyBytes(nv, val, Long(valLen))
          nv(Long(valLen)) = 0
          Free(g_infoVal(i))
          g_infoVal(i) = nv
        End If
        Return
      End If
    End If
    i = i + 1
  End While
  If g_infoN >= 64 Then
    Return
  End If
  Dim nk As Pointer = Malloc(Long(keyLen) + 1)
  Dim nv2 As Pointer = Malloc(Long(valLen) + 1)
  If IsNull(nk) Or IsNull(nv2) Then
    If Not IsNull(nk) Then
      Free(nk)
    End If
    If Not IsNull(nv2) Then
      Free(nv2)
    End If
    Return
  End If
  EngCopyBytes(nk, key, Long(keyLen))
  nk(Long(keyLen)) = 0
  EngCopyBytes(nv2, val, Long(valLen))
  nv2(Long(valLen)) = 0
  g_infoKey(g_infoN) = nk
  g_infoVal(g_infoN) = nv2
  g_infoN = g_infoN + 1
End Sub

' "INFO k=v k=v ..." — space-separated pairs; value ends at the next space.
Private Sub EngInfoParseLine(line As Pointer, len As Long)
  Dim i As Long = 5  ' skip "INFO "
  While i < len Do
    While (i < len) And (line(i) = 32) Do
      i = i + 1
    End While
    If i >= len Then
      Break
    End If
    Dim ts As Long = i
    While (i < len) And (line(i) <> 32) Do
      i = i + 1
    End While
    Dim te As Long = i
    If te <= ts Then
      ' Empty token (double space): skip, keep scanning.
      Break
    End If
    Dim eq As Long = -1
    Dim k As Long = ts
    While k < te Do
      If line(k) = 61 Then
        eq = k
        Break
      End If
      k = k + 1
    End While
    If eq > ts Then
      EngInfoSet(PtrAdd(line, ts), Integer(eq - ts), PtrAdd(line, eq + 1), Integer(te - eq - 1))
    End If
  End While
End Sub

' =============================================================================
' Line dispatch (reader thread)
' =============================================================================

' One decoded line (no CRLF). The callback runs OUTSIDE the lock so it may
' not deadlock on Eng* accessors (it still must not call them — documented).
Private Sub EngHandleLine(line As Pointer, len As Long)
  If len = 0 Then
    Return
  End If
  If EngLineHasPrefix(line, len, "AUTO_FLAGS") Then
    Return
  End If
  If EngLineHasPrefix(line, len, "INFO ") Then
    EngInfoParseLine(line, len)
    Return
  End If
  If EngLineHasPrefix(line, len, "READY") Then
    SpinLockAcquire(ByRef g_lock)
    ' "READY <ctx> [stop]"
    Dim rem As Long = len - 5
    Dim p As Pointer = PtrAdd(line, 5)
    While (rem > 0) And (p(0) = 32) Do
      p = PtrAdd(p, 1)
      rem = rem - 1
    End While
    g_readyCtx = EngParseNum(p)
    g_canStop = 0
    Dim si As Long = 0
    While (si + 4) <= len Do
      If EngCaseEq4(PtrAdd(line, si), "stop") Then
        g_canStop = 1
      End If
      si = si + 1
    End While
    g_ready = 1
    SpinLockRelease(ByRef g_lock)
    Return
  End If
  ' --- non-reply figures (never part of a request) ---
  If EngLineHasPrefix(line, len, "CONV ") Then
    Return
  End If
  If EngLineHasPrefix(line, len, "VRAM") Then
    Return
  End If
  If EngLineHasPrefix(line, len, "YIELDED") Then
    Return
  End If
  If EngLineHasPrefix(line, len, "TRACE") Then
    Return
  End If
  If EngLineHasPrefix(line, len, "REUSED") Then
    Return
  End If
  ' --- request reply lines ---
  Dim kind As Integer = 0
  If EngLineHasPrefix(line, len, "T ") Then
    kind = ENG_EV_TOKEN
  End If
  If (kind = 0) And EngLineHasPrefix(line, len, "P ") Then
    kind = ENG_EV_LOGPROB
  End If
  If (kind = 0) And EngLineHasPrefix(line, len, "PP ") Then
    kind = ENG_EV_PROGRESS
  End If
  If (kind = 0) And EngLineHasPrefix(line, len, "PT ") Then
    kind = ENG_EV_PRETOKEN
  End If
  If (kind = 0) And EngLineHasPrefix(line, len, "RESUME ") Then
    kind = ENG_EV_RESUME
  End If
  If (kind = 0) And EngLineHasPrefix(line, len, "DONE") Then
    kind = ENG_EV_DONE
  End If
  If (kind = 0) And EngLineHasPrefix(line, len, "ERR") Then
    kind = ENG_EV_ERR
  End If
  If kind = 0 Then
    Return  ' unknown line: ignore (stderr carries the detail)
  End If
  SpinLockAcquire(ByRef g_lock)
  Dim active As Integer = g_reqActive
  Dim cb As FuncPtr(kind As Integer, data As Pointer, dataLen As Long) As Integer = g_reqCb
  If kind = ENG_EV_DONE Then
    g_reqDone = 1
    g_reqRc = ENG_GEN_DONE
  End If
  If kind = ENG_EV_ERR Then
    g_reqDone = 1
    g_reqRc = ENG_GEN_FAILED
  End If
  SpinLockRelease(ByRef g_lock)
  If (active <> 0) And (Not IsNull(cb)) Then
    cb(kind, line, len)
  End If
End Sub

' =============================================================================
' Threads
' =============================================================================

' Grow the reader line buffer (doubling). False on OOM.
Private Function EngLineEnsure(need As Long) As Boolean
  If need <= g_lineCap Then
    Return True
  End If
  Dim newCap As Long = g_lineCap
  If newCap < 4096 Then
    newCap = 4096
  End If
  While newCap < need Do
    newCap = newCap * Long(2)
  End While
  Dim nb As Pointer = Malloc(newCap)
  If IsNull(nb) Then
    Return False
  End If
  If (g_lineCap > 0) And (Not IsNull(g_lineBuf)) Then
    EngCopyBytes(nb, g_lineBuf, g_lineUsed)
    Free(g_lineBuf)
  End If
  g_lineBuf = nb
  g_lineCap = newCap
  Return True
End Function

Private Function EngReaderThread(arg As Pointer) As Pointer
  g_lineUsed = 0
  While g_alive = 1 Do
    If Not EngLineEnsure(g_lineUsed + 1) Then
      Break
    End If
    Dim n As Long = read(g_fromEngR, PtrAdd(g_lineBuf, g_lineUsed), g_lineCap - g_lineUsed)
    If n <= 0 Then
      Break
    End If
    g_lineUsed = g_lineUsed + n
    ' Dispatch every complete line in the buffer.
    Dim start As Long = 0
    While start < g_lineUsed Do
      Dim nl As Long = start
      While (nl < g_lineUsed) And (g_lineBuf(nl) <> 10) Do
        nl = nl + 1
      End While
      If nl < g_lineUsed Then
        Dim ll As Long = nl - start
        If (ll > 0) And (g_lineBuf(nl - 1) = 13) Then
          ll = ll - 1
        End If
        EngHandleLine(PtrAdd(g_lineBuf, start), ll)
        start = nl + 1
      Else
        Break  ' incomplete tail: keep it, read more
      End If
    End While
    If start > 0 Then
      Dim tail As Long = g_lineUsed - start
      If tail > 0 Then
        EngCopyBytes(g_lineBuf, PtrAdd(g_lineBuf, start), tail)
      End If
      g_lineUsed = tail
    End If
    If g_lineUsed >= ENG_MAX_LINE Then
      Break
    End If
  End While
  ' stdout closed: the engine is gone.
  SpinLockAcquire(ByRef g_lock)
  g_eof = 1
  If g_reqActive <> 0 Then
    g_reqDone = 1
    g_reqRc = ENG_GEN_EOF
  End If
  SpinLockRelease(ByRef g_lock)
  Return 0
End Function

Private Function EngErrPumpThread(arg As Pointer) As Pointer
  Dim chunk(4096) As Byte
  While g_alive = 1 Do
    Dim n As Long = read(g_errR, AddressOf(chunk(0)), 4096)
    If n <= 0 Then
      Break
    End If
    If g_logFd >= 0 Then
      Dim off As Long = 0
      While off < n Do
        Dim w As Long = write(g_logFd, PtrAdd(chunk, off), n - off)
        If w <= 0 Then
          Break
        End If
        off = off + w
      End While
    End If
  End While
  Return 0
End Function

' =============================================================================
' Shutdown machinery
' =============================================================================

' Reap the engine: wait up to 2 s (WNOHANG), escalate SIGTERM (0.5 s), then
' SIGKILL. The engine exiting closes its stdout -> the reader thread ends on
' its own, so threads can always be joined afterwards.
Private Sub EngReap()
  If g_pid < 0 Then
    Return
  End If
  Dim status As Integer = 0
  Dim wr As Integer = -1
  Dim i As Integer = 0
  While i < 40 Do
    wr = waitpid(g_pid, AddressOf(status), PROC_WNOHANG)
    If wr = g_pid Then
      Break
    End If
    usleep(50000)
    i = i + 1
  End While
  If wr <> g_pid Then
    kill(g_pid, PROC_SIGTERM)
    i = 0
    While i < 10 Do
      wr = waitpid(g_pid, AddressOf(status), PROC_WNOHANG)
      If wr = g_pid Then
        Break
      End If
      usleep(50000)
      i = i + 1
    End While
  End If
  If wr <> g_pid Then
    kill(g_pid, PROC_SIGKILL)
    wr = waitpid(g_pid, AddressOf(status), 0)
  End If
End Sub

' Join threads, close fds, free buffers, reset state (EngQuit + failure paths).
Private Sub EngTeardown()
  SpinLockAcquire(ByRef g_lock)
  g_alive = 0
  g_ready = 0
  g_readyCtx = 0
  g_canStop = 0
  g_eof = 0
  SpinLockRelease(ByRef g_lock)
  If g_tidRead <> 0 Then
    pthread_join(g_tidRead, 0)
    g_tidRead = 0
  End If
  If g_tidErr <> 0 Then
    pthread_join(g_tidErr, 0)
    g_tidErr = 0
  End If
  If g_toEngW >= 0 Then
    close(g_toEngW)
    g_toEngW = -1
  End If
  If g_fromEngR >= 0 Then
    close(g_fromEngR)
    g_fromEngR = -1
  End If
  If g_errR >= 0 Then
    close(g_errR)
    g_errR = -1
  End If
  If g_logFd >= 0 Then
    close(g_logFd)
    g_logFd = -1
  End If
  If Not IsNull(g_lineBuf) Then
    Free(g_lineBuf)
    g_lineBuf = 0
    g_lineCap = 0
    g_lineUsed = 0
  End If
  g_pid = -1
  g_reqActive = 0
  g_reqCb = 0
End Sub

' =============================================================================
' Public API
' =============================================================================

' Start the engine: pipes + fork + execvp + reader/pump threads, then wait
' for READY up to readyTimeoutMs (<= 0 -> 900 s, Basalt's own ENGINE_READY_S).
'   bin:  engine binary path (e.g. Forks/basalt/bin/basalt)
'   cwd:  directory to chdir into before exec (null = inherit)
'   argv: NULL-terminated char*[] for the new process (argv[0] = bin)
'   logPath: engine stderr pumped into this file (truncated; best-effort)
' Returns ENG_OK / ENG_FORK_FAIL / ENG_DIED_EARLY / ENG_READY_TIMEOUT.
Public Function EngStart(bin As Pointer, cwd As Pointer, argv As Pointer, logPath As Pointer, readyTimeoutMs As Long) As Integer
  If g_alive = 1 Then
    Return ENG_GEN_BUSY
  End If
  If IsNull(bin) Or IsNull(argv) Then
    Return ENG_FORK_FAIL
  End If
  If readyTimeoutMs <= 0 Then
    readyTimeoutMs = 900000
  End If
  SpinLockAcquire(ByRef g_lock)
  g_ready = 0
  g_readyCtx = 0
  g_canStop = 0
  g_eof = 0
  g_reqActive = 0
  g_reqDone = 0
  g_reqCb = 0
  g_pid = -1
  g_alive = 1
  g_infoN = 0
  SpinLockRelease(ByRef g_lock)

  ' Three pipes: parent->engine stdin, engine stdout->parent, engine stderr->parent.
  Dim toEng(8) As Byte
  Dim fromEng(8) As Byte
  Dim errPipe(8) As Byte
  If pipe(AddressOf(toEng(0))) <> 0 Then
    Return ENG_FORK_FAIL
  End If
  Dim toEngR As Integer = PtrRead(AddressOf(toEng(0)), Integer)
  Dim toEngW As Integer = PtrRead(AddressOf(toEng(4)), Integer)
  Dim fromEngR As Integer = PtrRead(AddressOf(fromEng(0)), Integer)
  Dim fromEngW As Integer = PtrRead(AddressOf(fromEng(4)), Integer)
  Dim errR As Integer = PtrRead(AddressOf(errPipe(0)), Integer)
  Dim errW As Integer = PtrRead(AddressOf(errPipe(4)), Integer)
  If pipe(AddressOf(fromEng(0))) <> 0 Then
    close(toEngR)
    close(toEngW)
    Return ENG_FORK_FAIL
  End If
  fromEngR = PtrRead(AddressOf(fromEng(0)), Integer)
  fromEngW = PtrRead(AddressOf(fromEng(4)), Integer)
  If pipe(AddressOf(errPipe(0))) <> 0 Then
    close(toEngR)
    close(toEngW)
    close(fromEngR)
    close(fromEngW)
    Return ENG_FORK_FAIL
  End If
  errR = PtrRead(AddressOf(errPipe(0)), Integer)
  errW = PtrRead(AddressOf(errPipe(4)), Integer)

  ' Log file (stderr destination); best-effort.
  g_logFd = -1
  If Not IsNull(logPath) Then
    g_logFd = open(logPath, ENG_O_WRONLY Or ENG_O_CREAT Or ENG_O_TRUNC, ENG_LOG_MODE)
    If g_logFd < 0 Then
      g_logFd = -1
    End If
  End If

  Dim pid As Integer = fork()
  If pid < 0 Then
    close(toEngR)
    close(toEngW)
    close(fromEngR)
    close(fromEngW)
    close(errR)
    close(errW)
    Return ENG_FORK_FAIL
  End If
  If pid = 0 Then
    ' --- child: wire stdio, then exec ---
    dup2(toEngR, 0)
    dup2(fromEngW, 1)
    dup2(errW, 2)
    close(toEngR)
    close(toEngW)
    close(fromEngR)
    close(fromEngW)
    close(errR)
    close(errW)
    If Not IsNull(cwd) Then
      chdir(cwd)
    End If
    execvp(bin, argv)
    write(2, "verbose-basalt: engine exec failed\n", 35)
    _exit(PROC_EXEC_FAIL_CODE)
  End If

  ' --- parent: keep only our ends ---
  close(toEngR)
  close(fromEngW)
  close(errW)
  g_pid = pid
  g_toEngW = toEngW
  g_fromEngR = fromEngR
  g_errR = errR

  g_tidRead = 0
  g_tidErr = 0
  If pthread_create(AddressOf(g_tidRead), 0, AddressOf(EngReaderThread), 0) <> 0 Then
    EngReap()
    EngTeardown()
    Return ENG_FORK_FAIL
  End If
  If pthread_create(AddressOf(g_tidErr), 0, AddressOf(EngErrPumpThread), 0) <> 0 Then
    EngReap()
    EngTeardown()
    Return ENG_FORK_FAIL
  End If

  ' Wait for READY (the reader sets g_ready).
  Dim waitedMs As Long = 0
  While waitedMs < readyTimeoutMs Do
    SpinLockAcquire(ByRef g_lock)
    Dim rd As Integer = g_ready
    Dim eofNow As Integer = g_eof
    SpinLockRelease(ByRef g_lock)
    If rd = 1 Then
      Return ENG_OK
    End If
    If eofNow = 1 Then
      EngReap()
      EngTeardown()
      Return ENG_DIED_EARLY
    End If
    usleep(2000)
    waitedMs = waitedMs + 2
  End While
  SpinLockAcquire(ByRef g_lock)
  Dim rd2 As Integer = g_ready
  SpinLockRelease(ByRef g_lock)
  If rd2 = 1 Then
    Return ENG_OK
  End If
  ' Timeout: the engine may still be alive — ask it to quit, then escalate.
  EngSendCtrl("QUIT")
  EngReap()
  EngTeardown()
  Return ENG_READY_TIMEOUT
End Function

' Write a control word + LF to the engine stdin (STOP / QUIT).
Private Sub EngSendCtrl(word As Pointer)
  If g_toEngW < 0 Then
    Return
  End If
  Dim wl As Long = strlen(word)
  Dim buf(64) As Byte
  If wl > 60 Then
    Return
  End If
  EngCopyBytes(AddressOf(buf(0)), word, wl)
  buf(wl) = 10
  SpinLockAcquire(ByRef g_wlock)
  Dim off As Long = 0
  While off < wl + 1 Do
    Dim w As Long = write(g_toEngW, PtrAdd(AddressOf(buf(0)), off), wl + 1 - off)
    If w <= 0 Then
      Break
    End If
    off = off + w
  End While
  SpinLockRelease(ByRef g_wlock)
End Sub

' Shut the engine down: QUIT, reap (TERM/KILL escalation), join, close.
' Idempotent. Returns the engine's exit code, or -1 when it was not running
' or had to be signalled.
Public Function EngQuit() As Integer
  If g_alive = 0 Then
    Return -1
  End If
  EngSendCtrl("QUIT")
  EngReap()
  EngTeardown()
  Return 0
End Function

' End the active request early (the engine honours STOP mid-request).
Public Sub EngStopRequest()
  SpinLockAcquire(ByRef g_lock)
  Dim active As Integer = g_reqActive
  SpinLockRelease(ByRef g_lock)
  If active = 0 Then
    Return
  End If
  EngSendCtrl("STOP")
End Sub

' Run one solo-text request: write "GENT <max_new> <nbytes>\n" + prompt,
' then block until DONE/ERR/engine-EOF. cb fires per reply line (whole line,
' zero-copy, valid during the callback only; it must not call Eng* APIs).
' Returns ENG_GEN_DONE / ENG_GEN_FAILED / ENG_GEN_EOF / ENG_GEN_NOT_READY /
' ENG_GEN_BUSY.
Public Function EngGenerate(maxNew As Long, prompt As Pointer, promptLen As Long, cb As FuncPtr(kind As Integer, data As Pointer, dataLen As Long) As Integer) As Integer
  SpinLockAcquire(ByRef g_lock)
  If g_ready = 0 Then
    SpinLockRelease(ByRef g_lock)
    Return ENG_GEN_NOT_READY
  End If
  If g_reqActive <> 0 Then
    SpinLockRelease(ByRef g_lock)
    Return ENG_GEN_BUSY
  End If
  g_reqActive = 1
  g_reqDone = 0
  g_reqRc = ENG_GEN_EOF
  g_reqCb = cb
  SpinLockRelease(ByRef g_lock)

  ' Assemble "GENT <max_new> <nbytes>\n" + prompt into one buffer.
  Dim numBuf(24) As Byte
  Dim lenBuf(24) As Byte
  Dim numPos As Long = EngPutNum(AddressOf(numBuf(0)), 0, maxNew)
  Dim lenPos As Long = EngPutNum(AddressOf(lenBuf(0)), 0, promptLen)
  Dim headLen As Long = 5 + numPos + 1 + lenPos + 1
  Dim msg As Pointer = Malloc(headLen + promptLen)
  If IsNull(msg) Then
    SpinLockAcquire(ByRef g_lock)
    g_reqActive = 0
    g_reqCb = 0
    SpinLockRelease(ByRef g_lock)
    Return ENG_GEN_NOT_READY
  End If
  Dim pos As Long = 0
  msg(pos) = 71
  msg(pos + 1) = 69
  msg(pos + 2) = 78
  msg(pos + 3) = 84
  msg(pos + 4) = 32
  pos = pos + 5
  EngCopyBytes(PtrAdd(msg, pos), AddressOf(numBuf(0)), numPos)
  pos = pos + numPos
  msg(pos) = 32
  pos = pos + 1
  EngCopyBytes(PtrAdd(msg, pos), AddressOf(lenBuf(0)), lenPos)
  pos = pos + lenPos
  msg(pos) = 10
  pos = pos + 1
  If promptLen > 0 Then
    EngCopyBytes(PtrAdd(msg, pos), prompt, promptLen)
  End If

  SpinLockAcquire(ByRef g_wlock)
  Dim off As Long = 0
  While off < headLen + promptLen Do
    Dim w As Long = write(g_toEngW, PtrAdd(msg, off), headLen + promptLen - off)
    If w <= 0 Then
      Break
    End If
    off = off + w
  End While
  SpinLockRelease(ByRef g_wlock)
  Free(msg)

  ' Wait for the request to end.
  While True Do
    SpinLockAcquire(ByRef g_lock)
    Dim done As Integer = g_reqDone
    Dim rc As Integer = g_reqRc
    SpinLockRelease(ByRef g_lock)
    If done = 1 Then
      SpinLockAcquire(ByRef g_lock)
      g_reqActive = 0
      g_reqCb = 0
      SpinLockRelease(ByRef g_lock)
      Return rc
    End If
    usleep(500)
  End While
End Function

' =============================================================================
' Accessors
' =============================================================================

Public Function EngIsReady() As Boolean
  SpinLockAcquire(ByRef g_lock)
  Dim r As Integer = g_ready
  SpinLockRelease(ByRef g_lock)
  Return r = 1
End Function

Public Function EngReadyCtx() As Long
  SpinLockAcquire(ByRef g_lock)
  Dim c As Long = g_readyCtx
  SpinLockRelease(ByRef g_lock)
  Return c
End Function

Public Function EngCanStop() As Boolean
  SpinLockAcquire(ByRef g_lock)
  Dim c As Integer = g_canStop
  SpinLockRelease(ByRef g_lock)
  Return c = 1
End Function

' Latest INFO value for key, NUL-terminated, or null.
Public Function EngInfoGet(key As Pointer) As Pointer
  If IsNull(key) Then
    Return 0
  End If
  SpinLockAcquire(ByRef g_lock)
  Dim out As Pointer = 0
  Dim kl As Long = strlen(key)
  Dim i As Integer = 0
  While i < g_infoN Do
    If Integer(strlen(g_infoKey(i))) = Integer(kl) Then
      If EngMemEqN(g_infoKey(i), key, kl) Then
        out = g_infoVal(i)
      End If
    End If
    i = i + 1
  End While
  SpinLockRelease(ByRef g_lock)
  Return out
End Function