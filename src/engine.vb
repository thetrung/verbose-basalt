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
Include "threads.vb"   ' ThreadSpawn/ThreadJoin — no more per-repo pthread FFI

' Library version marker: 0 = skeleton, 1 = P0.2 M1 (engine supervisor core),
' 2 = P0.2 M2 (crash detection, restart policy, silence watchdog),
' 3 = P0.3 (config parsing, engine argv, --list-flags validation),
' 4 = P0.5 M2 (EngGenerateEx: sampling words, clip, plain/cut byte spans).
' 5 = guards M2 (held prompts: EngRegisterPrompt/EngGenerateIds/EngFreePrompt).
Public Static BASALT_SERVE_VERSION As Long = 5

' Extra libc FFI (real symbols; duplicate Declare across units is legal).
Declare Function read(fd As Integer, buf As Pointer, count As Long) As Long
Declare Function write(fd As Integer, buf As Pointer, count As Long) As Long
Declare Function poll(fds As Pointer, nfds As Integer, timeoutMs As Integer) As Integer
Declare Function usleep(usec As Long) As Integer
Declare Function open(path As Pointer, flags As Integer, mode As Integer) As Integer
Declare Function close(fd As Integer) As Integer
Declare Function chdir(path As Pointer) As Integer
Declare Function strlen(s As Pointer) As Long
' Monotonic clock for the silence watchdog (M2). clockid 1 = CLOCK_MONOTONIC
' on Linux/macOS; timespec = two i64 fields.
Declare Function clock_gettime(clockId As Integer, ts As Pointer) As Integer

' --- open() flags for the log file (LINUX values; macOS differs on
' O_CREAT/O_TRUNC/O_APPEND — a port task, not today's target). ---
Private Static ENG_O_WRONLY As Integer = 1
Private Static ENG_O_CREAT As Integer = 64
Private Static ENG_O_TRUNC As Integer = 512
Private Static ENG_O_APPEND As Integer = 1024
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

' --- M2: held-prompt registration (PROMPT / GEN #handle / PFREE). The
' registration answers have their own range, far from both above. ---
Public Static ENG_PROMPT_NOT_READY As Integer = -201
Public Static ENG_PROMPT_TIMEOUT As Integer = -202
Public Static ENG_PROMPT_FAILED As Integer = -203
Public Static ENG_PROMPT_OOM As Integer = -204
Public Static ENG_PROMPT_BUSY As Integer = -206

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

' --- M2: held-prompt registration state ("PROMPT <handle> <n>" answers it;
' EngRegisterPrompt polls g_regWait while the engine tokenizes). ---
Private Static g_regLock As SpinLock
Private Static g_regWait As Integer = 0        ' 0 idle, 1 waiting, 2 answered
Private Static g_regHandle As Long = -1
Private Static g_regN As Long = 0
Private Static g_regErr As Integer = 0         ' a "PROMPT ERR ..." line came
Private Static ENG_REG_TIMEOUT_MS As Long = 300000 ' a 1M-token prompt tokenizes in ~3 min

' INFO fact table (latest value per key; strings are heap-copied).
Private Static g_infoKey(64) As Pointer
Private Static g_infoVal(64) As Pointer
Private Static g_infoN As Integer = 0

' --- M2: lifecycle lock + crash detection / restart policy ---
' g_lifeLock serializes the WHOLE of EngStart / EngQuit / the watchdog's
' crash handling, so a restart can never interleave with a user-initiated
' quit (the watchdog's join happens outside it — see EngQuit).
Private Static g_lifeLock As SpinLock
Private Static g_shuttingDown As Integer = 0
Private Static g_restartOnCrash As Integer = 0   ' 1 = respawn on unexpected death
Private Static g_maxRestarts As Integer = 3      ' 0 = unlimited
Private Static g_restartCount As Integer = 0     ' respawns performed
Private Static g_deathCount As Integer = 0       ' unexpected deaths (incl. failed boots)
Private Static g_tidWatch As Long = 0
Private Static g_watchStop As Integer = 0
' Launch parameters kept for restarts. The argv STRINGS are owned by the
' caller and must outlive the engine (the serve layer holds config strings
' for the whole process); only the pointer array is deep-copied here.
Private Static g_binPath As Pointer = 0
Private Static g_cwdPath As Pointer = 0
Private Static g_argvSaved As Pointer = 0
Private Static g_logPathSaved As Pointer = 0
Private Static g_readyTimeoutSaved As Long = 900000
' Last reaped engine's outcome (for logging / health).
Private Static g_lastExitCode As Integer = -1
Private Static g_lastTermSig As Integer = 0
' --- M2: silence watchdog (Python parity: ENGINE_SILENCE_S = 300 s) ---
' While a request is active, no engine line may take longer than this;
' a hung engine is SIGKILLed so the crash path (and any restart policy)
' takes over. 0 = off.
Private Static g_silenceMs As Long = 300000
Private Static g_lastActMs As Long = 0   ' monotonic ms of the last engine byte
Private Static g_silent As Integer = 0   ' the watchdog killed a hung engine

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

' Monotonic milliseconds (clock_gettime CLOCK_MONOTONIC, clockid 1 on
' Linux/macOS; timespec = two i64 fields). Wrap-immune for any sane
' runtime (~292 million years at 1 ms ticks on i64).
Private Function EngNowMs() As Long
  Dim ts(16) As Byte
  clock_gettime(1, AddressOf(ts(0)))
  Dim sec As Long = PtrRead(AddressOf(ts(0)), Long)
  Dim nsec As Long = PtrRead(AddressOf(ts(8)), Long)
  Return sec * Long(1000) + nsec / Long(1000000)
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
  ' --- M2: the registration answer ("PROMPT <handle> <n>"), polled by
  ' EngRegisterPrompt; an error line fails the registration ---
  If EngLineHasPrefix(line, len, "PROMPT ERR") Then
    SpinLockAcquire(ByRef g_regLock)
    If g_regWait = 1 Then
      g_regErr = 1
      g_regWait = 2
    End If
    SpinLockRelease(ByRef g_regLock)
    ' mirror the refusal to the engine log: the line is consumed below, and
    ' a registration failure without its reason is undebuggable from outside
    If g_logFd >= 0 Then
      Dim reoff As Long = 0
      While reoff < len Do
        Dim rw As Long = write(g_logFd, PtrAdd(line, reoff), len - reoff)
        If rw <= 0 Then
          Break
        End If
        reoff = reoff + rw
      End While
      Dim rnlb(2) As Byte
      rnlb(0) = 10
      write(g_logFd, AddressOf(rnlb(0)), 1)
    End If
    Return
  End If
  If EngLineHasPrefix(line, len, "PROMPT ") Then
    SpinLockAcquire(ByRef g_regLock)
    If g_regWait = 1 Then
      Dim q As Long = 7
      While q < len Do
        Dim cq As Integer = Long(line(q)) And 255
        If (cq >= 48) And (cq <= 57) Then
          q = q + 1
        Else
          Break
        End If
      End While
      g_regHandle = EngParseNum(PtrAdd(line, 7))
      While (q < len) And ((Long(line(q)) And 255) = 32) Do
        q = q + 1
      End While
      g_regN = EngParseNum(PtrAdd(line, q))
      g_regWait = 2
    End If
    SpinLockRelease(ByRef g_regLock)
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
    ' Unknown stdout line: mirror it to the engine log (Python parity:
    ' log_unparsed) — console figures, "auto flags:" notes, anything else.
    If g_logFd >= 0 Then
      Dim off As Long = 0
      While off < len Do
        Dim w As Long = write(g_logFd, PtrAdd(line, off), len - off)
        If w <= 0 Then
          Break
        End If
        off = off + w
      End While
      Dim nlb(8) As Byte
      nlb(0) = 10
      write(g_logFd, AddressOf(nlb(0)), 1)
    End If
    Return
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
    ' Wait for readability in 250 ms ticks: the loop re-checks g_alive (so
    ' teardown is never held hostage by a blocked read) and the silence
    ' deadline can fire between engine lines (M2).
    Dim pf(8) As Byte
    PtrWrite(AddressOf(pf(0)), Integer, g_fromEngR)
    pf(4) = 25  ' POLLIN|POLLERR|POLLHUP (short LE: 1|8|16)
    pf(5) = 0
    Dim pr As Integer = poll(AddressOf(pf(0)), 1, 250)
    If pr < 0 Then
      Break
    End If
    Dim doRead As Integer = 0
    If pr > 0 Then
      doRead = 1
    Else
      If pr = 0 Then
        If g_silenceMs > 0 Then
          SpinLockAcquire(ByRef g_lock)
          Dim reqNow As Integer = g_reqActive
          SpinLockRelease(ByRef g_lock)
          If reqNow = 1 Then
            If EngNowMs() - g_lastActMs > g_silenceMs Then
              ' Hung engine: mark it, SIGKILL it; the pipe EOF then ends this
              ' loop through the normal crash path (and any restart policy).
              SpinLockAcquire(ByRef g_lock)
              g_silent = 1
              SpinLockRelease(ByRef g_lock)
              If g_pid > 0 Then
                kill(g_pid, PROC_SIGKILL)
              End If
              doRead = 1  ' the read below now returns EOF
            End If
          End If
        End If
      End If
    End If
    If doRead = 0 Then
      Continue
    End If
    Dim n As Long = read(g_fromEngR, PtrAdd(g_lineBuf, g_lineUsed), g_lineCap - g_lineUsed)
    If n <= 0 Then
      Break
    End If
    SpinLockAcquire(ByRef g_lock)
    g_lastActMs = EngNowMs()
    SpinLockRelease(ByRef g_lock)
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
  ' Record the outcome (health / logging); valid whenever wr = g_pid.
  If wr = g_pid Then
    SpinLockAcquire(ByRef g_lock)
    If ProcExited(status) Then
      g_lastExitCode = ProcExitCode(status)
      g_lastTermSig = 0
    Else
      If ProcSignaled(status) Then
        g_lastExitCode = -1
        g_lastTermSig = ProcTermSig(status)
      End If
    End If
    SpinLockRelease(ByRef g_lock)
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
    ThreadJoin(g_tidRead, 0)
    g_tidRead = 0
  End If
  If g_tidErr <> 0 Then
    ThreadJoin(g_tidErr, 0)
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

' argv[i] (NULL-terminated char*[] passed as a Pointer to element 0).
Private Function EngArgvAt(argv As Pointer, i As Integer) As Pointer
  Return PtrRead(PtrAdd(argv, Long(i) * Long(SizeOf(Pointer))), Pointer)
End Function

' Keep the launch parameters for restarts. Deep-copies the argv POINTER
' array; the strings themselves stay owned by the caller.
Private Sub EngSaveLaunchParams(bin As Pointer, cwd As Pointer, argv As Pointer, logPath As Pointer, timeoutMs As Long)
  If Not IsNull(g_argvSaved) Then
    Free(g_argvSaved)
    g_argvSaved = 0
  End If
  Dim n As Integer = 0
  While Not IsNull(EngArgvAt(argv, n)) Do
    n = n + 1
  End While
  Dim arr As Pointer = Malloc(Long(n + 1) * Long(SizeOf(Pointer)))
  If IsNull(arr) Then
    Return
  End If
  Dim i As Integer = 0
  While i <= n Do
    PtrWrite(PtrAdd(arr, Long(i) * Long(SizeOf(Pointer))), Pointer, EngArgvAt(argv, i))
    i = i + 1
  End While
  g_binPath = bin
  g_cwdPath = cwd
  g_argvSaved = arr
  g_logPathSaved = logPath
  g_readyTimeoutSaved = timeoutMs
End Sub

' (Re)open the stderr log. truncate <> 0: first start (fresh log);
' otherwise: restart (append, so the crashed run's log survives).
Private Sub EngOpenLog(truncate As Integer)
  g_logFd = -1
  If IsNull(g_logPathSaved) Then
    Return
  End If
  Dim flags As Integer = ENG_O_WRONLY Or ENG_O_CREAT
  If truncate <> 0 Then
    flags = flags Or ENG_O_TRUNC
  Else
    flags = flags Or ENG_O_APPEND
  End If
  g_logFd = open(g_logPathSaved, flags, ENG_LOG_MODE)
  If g_logFd < 0 Then
    g_logFd = -1
  End If
End Sub

' Close the parent-side pipe ends (failure paths).
Private Sub EngCloseParentFds()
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
End Sub

' Pipe/fork/exec/threads core shared by EngLaunch (start: blocking READY
' wait) and EngSpawnOnly (restart: non-blocking). Expects state already
' reset and g_logFd opened by the caller. Returns the pid, or -1 on
' failure (fds closed; caller tears down).
Private Function EngForkAndWire(toEngR As Integer, toEngW As Integer, fromEngR As Integer, fromEngW As Integer, errR As Integer, errW As Integer) As Integer
  Dim pid As Integer = fork()
  If pid < 0 Then
    close(toEngR)
    close(toEngW)
    close(fromEngR)
    close(fromEngW)
    close(errR)
    close(errW)
    Return -1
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
    If Not IsNull(g_cwdPath) Then
      chdir(g_cwdPath)
    End If
    execvp(g_binPath, g_argvSaved)
    write(2, "verbose-basalt: engine exec failed\n", 35)
    _exit(PROC_EXEC_FAIL_CODE)
  End If

  ' --- parent: keep only our ends ---
  close(toEngR)
  close(fromEngW)
  close(errW)
  SpinLockAcquire(ByRef g_lock)
  g_pid = pid
  g_toEngW = toEngW
  g_fromEngR = fromEngR
  g_errR = errR
  g_lastActMs = EngNowMs()
  SpinLockRelease(ByRef g_lock)

  g_tidRead = 0
  g_tidErr = 0
  If Not ThreadSpawn(AddressOf(EngReaderThread), 0, ByRef g_tidRead) Then
    EngReap()
    EngCloseParentFds()
    Return -1
  End If
  If Not ThreadSpawn(AddressOf(EngErrPumpThread), 0, ByRef g_tidErr) Then
    EngReap()
    EngCloseParentFds()
    Return -1
  End If
  Return pid
End Function

' Open the three pipes; on any failure close what exists and return -1.
' Fds come back through the ByRef out-params.
Private Function EngOpenPipes(ByRef toEngR As Integer, ByRef toEngW As Integer, ByRef fromEngR As Integer, ByRef fromEngW As Integer, ByRef errR As Integer, ByRef errW As Integer) As Integer
  Dim toEng(8) As Byte
  Dim fromEng(8) As Byte
  Dim errPipe(8) As Byte
  If pipe(AddressOf(toEng(0))) <> 0 Then
    Return -1
  End If
  toEngR = PtrRead(AddressOf(toEng(0)), Integer)
  toEngW = PtrRead(AddressOf(toEng(4)), Integer)
  If pipe(AddressOf(fromEng(0))) <> 0 Then
    close(toEngR)
    close(toEngW)
    Return -1
  End If
  fromEngR = PtrRead(AddressOf(fromEng(0)), Integer)
  fromEngW = PtrRead(AddressOf(fromEng(4)), Integer)
  If pipe(AddressOf(errPipe(0))) <> 0 Then
    close(toEngR)
    close(toEngW)
    close(fromEngR)
    close(fromEngW)
    Return -1
  End If
  errR = PtrRead(AddressOf(errPipe(0)), Integer)
  errW = PtrRead(AddressOf(errPipe(4)), Integer)
  Return 0
End Function

' Start-phase launch: spawn + BLOCKING READY wait (up to the saved
' timeout). Failure paths reap + tear down to an idle slot.
Private Function EngLaunch() As Integer
  Dim toEngR As Integer = -1
  Dim toEngW As Integer = -1
  Dim fromEngR As Integer = -1
  Dim fromEngW As Integer = -1
  Dim errR As Integer = -1
  Dim errW As Integer = -1
  If EngOpenPipes(ByRef toEngR, ByRef toEngW, ByRef fromEngR, ByRef fromEngW, ByRef errR, ByRef errW) <> 0 Then
    EngTeardown()
    Return ENG_FORK_FAIL
  End If
  EngOpenLog(1)  ' first start: fresh log
  If EngForkAndWire(toEngR, toEngW, fromEngR, fromEngW, errR, errW) < 0 Then
    EngTeardown()
    Return ENG_FORK_FAIL
  End If

  ' Wait for READY (the reader sets g_ready).
  Dim waitedMs As Long = 0
  While waitedMs < g_readyTimeoutSaved Do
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

' Restart-phase launch: spawn WITHOUT the blocking READY wait (the
' watchdog must stay responsive). g_ready stays 0 until the new engine's
' READY line arrives, so EngGenerate answers ENG_GEN_NOT_READY meanwhile.
Private Function EngSpawnOnly() As Integer
  Dim toEngR As Integer = -1
  Dim toEngW As Integer = -1
  Dim fromEngR As Integer = -1
  Dim fromEngW As Integer = -1
  Dim errR As Integer = -1
  Dim errW As Integer = -1
  If EngOpenPipes(ByRef toEngR, ByRef toEngW, ByRef fromEngR, ByRef fromEngW, ByRef errR, ByRef errW) <> 0 Then
    EngTeardown()
    Return ENG_FORK_FAIL
  End If
  EngOpenLog(0)  ' restart: append to the log
  ' State FIRST: g_alive gates the reader/pump loop conditions, so the
  ' threads must never start into a slot that looks dead (they would exit
  ' instantly and mark EOF — the restarted engine's stdout would go unread).
  SpinLockAcquire(ByRef g_lock)
  g_alive = 1
  g_ready = 0
  g_eof = 0
  g_silent = 0
  SpinLockRelease(ByRef g_lock)
  If EngForkAndWire(toEngR, toEngW, fromEngR, fromEngW, errR, errW) < 0 Then
    EngTeardown()
    Return ENG_FORK_FAIL
  End If
  Return ENG_OK
End Function

' Watchdog: watches for an unexpected engine death (stdout EOF while the
' slot is alive and no shutdown is in progress). On a crash: reap, count,
' and — per the restart policy — respawn (non-blocking) or drop to an
' idle slot. Serialized against EngStart/EngQuit by g_lifeLock.
Private Function EngWatchThread(arg As Pointer) As Pointer
  While g_watchStop = 0 Do
    usleep(100000)
    SpinLockAcquire(ByRef g_lock)
    Dim eofNow As Integer = g_eof
    Dim aliveNow As Integer = g_alive
    SpinLockRelease(ByRef g_lock)
    If (eofNow = 1) And (aliveNow = 1) Then
      SpinLockAcquire(ByRef g_lifeLock)
      ' Re-check under the lifecycle lock (state may have moved).
      SpinLockAcquire(ByRef g_lock)
      eofNow = g_eof
      aliveNow = g_alive
      Dim shutNow As Integer = g_shuttingDown
      SpinLockRelease(ByRef g_lock)
      If (eofNow = 1) And (aliveNow = 1) And (shutNow = 0) Then
        EngReap()
        SpinLockAcquire(ByRef g_lock)
        g_deathCount = g_deathCount + 1
        Dim wantRestart As Integer = g_restartOnCrash
        Dim overLimit As Boolean = (g_maxRestarts > 0) And (g_restartCount >= g_maxRestarts)
        SpinLockRelease(ByRef g_lock)
        If (wantRestart = 1) And (Not overLimit) Then
          EngTeardown()  ' join reader/err, close fds, reset state
          If EngSpawnOnly() = ENG_OK Then
            SpinLockAcquire(ByRef g_lock)
            g_restartCount = g_restartCount + 1
            SpinLockRelease(ByRef g_lock)
          End If
        Else
          EngTeardown()  ' give up: slot idle, serve layer decides
        End If
      End If
      SpinLockRelease(ByRef g_lifeLock)
    End If
  End While
  Return 0
End Function

' Restart policy (call before EngStart, or any time): onCrash 1 =
' respawn on unexpected death; maxRestarts caps respawns (0 = unlimited;
' a crash-looping engine therefore stops after maxRestarts failed boots).
Public Sub EngSetRestartPolicy(onCrash As Integer, maxRestarts As Integer)
  SpinLockAcquire(ByRef g_lock)
  g_restartOnCrash = onCrash
  g_maxRestarts = maxRestarts
  SpinLockRelease(ByRef g_lock)
End Sub

' Silence watchdog timeout (call before EngStart, or any time): while a
' request is active, an engine that sends no line within this long is
' SIGKILLed (Python parity: ENGINE_SILENCE_S = 300 s). 0 = off. The
' deadline does NOT apply between requests (idle is normal there).
Public Sub EngSetSilenceTimeoutMs(ms As Long)
  SpinLockAcquire(ByRef g_lock)
  g_silenceMs = ms
  SpinLockRelease(ByRef g_lock)
End Sub

' Start the engine: pipes + fork + execvp + reader/pump threads, then wait
' for READY up to readyTimeoutMs (<= 0 -> 900 s, Basalt's ENGINE_READY_S).
'   bin:  engine binary path (e.g. Forks/basalt/bin/basalt)
'   cwd:  directory to chdir into before exec (null = inherit)
'   argv: NULL-terminated char*[] for the new process (argv[0] = bin);
'         the STRINGS must outlive the engine (only the pointer array is
'         deep-copied for restarts)
'   logPath: engine stderr pumped into this file (truncated on start,
'         appended on restart; best-effort)
' Returns ENG_OK / ENG_FORK_FAIL / ENG_DIED_EARLY / ENG_READY_TIMEOUT.
Public Function EngStart(bin As Pointer, cwd As Pointer, argv As Pointer, logPath As Pointer, readyTimeoutMs As Long) As Integer
  If IsNull(bin) Or IsNull(argv) Then
    Return ENG_FORK_FAIL
  End If
  If readyTimeoutMs <= 0 Then
    readyTimeoutMs = 900000
  End If
  SpinLockAcquire(ByRef g_lifeLock)
  SpinLockAcquire(ByRef g_lock)
  If g_alive = 1 Then
    SpinLockRelease(ByRef g_lock)
    SpinLockRelease(ByRef g_lifeLock)
    Return ENG_GEN_BUSY
  End If
  SpinLockRelease(ByRef g_lock)
  EngSaveLaunchParams(bin, cwd, argv, logPath, readyTimeoutMs)
  If IsNull(g_argvSaved) Then
    SpinLockRelease(ByRef g_lifeLock)
    Return ENG_FORK_FAIL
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
  g_shuttingDown = 0
  g_restartCount = 0
  g_deathCount = 0
  g_watchStop = 0
  g_silent = 0
  SpinLockRelease(ByRef g_lock)

  Dim rc As Integer = EngLaunch()
  If rc = ENG_OK Then
    ' Watchdog last: crash detection + optional restart. Its failure is
    ' not fatal — the engine simply runs without crash supervision.
    ' A still-running watchdog from a previous session (cap-reached
    ' teardown left the slot idle) is REUSED, never joined here: it is
    ' parked on its sleep tick, and joining it while g_watchStop was just
    ' reset to 0 would hang. EngQuit owns the stop+join.
    If g_tidWatch = 0 Then
      If Not ThreadSpawn(AddressOf(EngWatchThread), 0, ByRef g_tidWatch) Then
        g_tidWatch = 0
      End If
    End If
  End If
  SpinLockRelease(ByRef g_lifeLock)
  Return rc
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
' Idempotent. Serialized against EngStart/the watchdog by g_lifeLock; the
' watchdog is joined OUTSIDE that lock (it may be mid-crash-handling and
' would deadlock waiting for the lock the joiner holds).
' Returns 0 on success, -1 when the slot was idle.
Public Function EngQuit() As Integer
  SpinLockAcquire(ByRef g_lifeLock)
  SpinLockAcquire(ByRef g_lock)
  Dim aliveNow As Integer = g_alive
  SpinLockRelease(ByRef g_lock)
  If aliveNow <> 0 Then
    SpinLockAcquire(ByRef g_lock)
    g_shuttingDown = 1
    SpinLockRelease(ByRef g_lock)
    EngSendCtrl("QUIT")
    EngReap()
    EngTeardown()
  End If
  SpinLockRelease(ByRef g_lifeLock)
  ' Unconditional watchdog stop+join (AFTER releasing lifeLock — the
  ' watchdog may be blocked on it): a cap-reached teardown can leave the
  ' watchdog running with the slot idle, and an early-return path must not
  ' leak it either.
  If g_tidWatch <> 0 Then
    SpinLockAcquire(ByRef g_lock)
    g_watchStop = 1
    SpinLockRelease(ByRef g_lock)
    ThreadJoin(g_tidWatch, 0)
    g_tidWatch = 0
  End If
  If aliveNow <> 0 Then
    Return 0
  End If
  Return -1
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

' =============================================================================
' EngGenerateEx — the full GENT line (P0.5 M2)
' =============================================================================
'
' The wire (Forks/basalt/serve/engine/process.py _generate_once +
' serve/prompt.py header_words):
'
'   GENT <max_new>[ k=v ...][ clip=1] <nbytes>[ plain=a:b,...][ cut=c,...]\n<body>
'
' - sampling words: each " k=v" with a LEADING space, pre-formatted by the
'   caller (engine.vb stays free of string formatting; the serve layer
'   renders the doubles the way Python's sampling_keys does).
' - clip: 1 sends the " clip=1" word (the engine may clip the prompt to the
'   context room instead of refusing it).
' - plain/cut: BYTE offsets into the UTF-8 body. plain = the a:b spans whose
'   text the engine must treat as opaque (never re-tokenized), cut = the
'   offsets where the tokenizer restarts. CQ4RenderSpans emits exactly
'   these (Integer pools); the arrays may be null when the counts are 0.

Public Structure EngGenOpts
  Dim maxNew As Long             ' the answer cap
  Dim samplingWords As Pointer   ' " k=v k=v ..." (leading space) or 0/empty
  Dim clip As Integer            ' 1: send " clip=1"
  Dim plainStarts As Pointer     ' Integer[] (or 0 when plainCount = 0)
  Dim plainEnds As Pointer
  Dim plainCount As Integer
  Dim cuts As Pointer            ' Integer[] (or 0 when cutCount = 0)
  Dim cutCount As Integer
End Structure

' M2: one request on a held-prompt handle — "GEN <max_new>[ k=v...][ gprompt=N]
' #<handle>[+id,id,...]". The engine rebuilds the held prompt's ids; what
' follows the handle is the reply so far (reply=N defaults to the held
' prompt's size — request_parse.cpp), so a continuation pass carries the
' tokens the engine picked (seg) plus the close/wrap-up the server wrote.
Public Structure EngIdOpts
  Dim maxNew As Long             ' the answer cap of this pass
  Dim samplingWords As Pointer   ' " k=v ..." (leading space) or 0/empty
  Dim handle As Long             ' the held prompt's handle
  Dim moreIds As Pointer         ' Long[] appended after the held prompt (0 when moreN = 0)
  Dim moreN As Long
  Dim gprompt As Long            ' grammar scope: <= 0 none, else the first N ids are the prompt
End Structure

' The decimal digit count of a non-negative Long (0 counts as one digit).
Private Function EngNumLen(v As Long) As Integer
  If v <= 0 Then
    Return 1
  End If
  Dim n As Integer = 0
  Dim w As Long = v
  While w > 0 Do
    n = n + 1
    w = w / 10
  End While
  Return n
End Function

' Read element i of an Integer array passed as a Pointer.
Private Function EngIntAt(arr As Pointer, i As Integer) As Integer
  Return PtrRead(PtrAdd(arr, Long(i) * Long(SizeOf(Integer))), Integer)
End Function

' The plain/cut words' byte length (0 when there are none):
'   " plain=" + a:b joined by ","   +   " cut=" + c joined by ","
Private Function EngSpanWordsLen(opts As EngGenOpts) As Long
  Dim total As Long = 0
  If opts.plainCount > 0 Then
    total = total + 7  ' " plain="
    Dim i As Integer = 0
    While i < opts.plainCount Do
      total = total + Long(EngNumLen(EngIntAt(opts.plainStarts, i)))
      total = total + 1  ' ":"
      total = total + Long(EngNumLen(EngIntAt(opts.plainEnds, i)))
      If i < opts.plainCount - 1 Then
        total = total + 1  ' ","
      End If
      i = i + 1
    End While
  End If
  If opts.cutCount > 0 Then
    total = total + 5  ' " cut="
    Dim j As Integer = 0
    While j < opts.cutCount Do
      total = total + Long(EngNumLen(EngIntAt(opts.cuts, j)))
      If j < opts.cutCount - 1 Then
        total = total + 1  ' ","
      End If
      j = j + 1
    End While
  End If
  Return total
End Function

' The pump hook of EngGenerateExPump: called from the WAITING thread every
' ~20 ms while the request runs (arg = whatever the caller passed). It must
' not block longer than a tick; Eng* APIs are safe on it (it runs on the
' thread that called EngGenerateExPump — only the reply callback is
' reader-thread).
Public Static PUMP_TICK_US As Long = 20000

' EngGenerateEx with a pump: same as EngGenerateEx, but the wait loop calls
' pumpCb(pumpArg) every PUMP_TICK_US from the waiting thread. The streaming
' pipeline drains the engine's tokens on the pump (all HTTP writes stay on
' the handler thread; the reply callback only accumulates ids).
Public Function EngGenerateExPump(opts As EngGenOpts, prompt As Pointer, promptLen As Long, cb As FuncPtr(kind As Integer, data As Pointer, dataLen As Long) As Integer, pumpCb As FuncPtr(arg As Pointer) As Integer, pumpArg As Pointer) As Integer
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
  Return EngRunEx(opts, prompt, promptLen, pumpCb, pumpArg)
End Function

' The write + wait core shared by EngGenerateEx and EngGenerateExPump. The
' request must already be armed (g_reqActive set); on return the slot is
' idle again.
Private Function EngRunEx(opts As EngGenOpts, prompt As Pointer, promptLen As Long, pumpCb As FuncPtr(arg As Pointer) As Integer, pumpArg As Pointer) As Integer
  ' --- assemble the head: GENT <max_new>[sampling][ clip=1] <nbytes>[spans] ---
  Dim samLen As Long = 0
  If Not IsNull(opts.samplingWords) Then
    samLen = strlen(opts.samplingWords)
  End If
  Dim spanLen As Long = EngSpanWordsLen(opts)
  Dim headLen As Long = 5 + Long(EngNumLen(opts.maxNew)) + samLen
  If opts.clip <> 0 Then
    headLen = headLen + 7  ' " clip=1"
  End If
  headLen = headLen + 1 + Long(EngNumLen(promptLen)) + spanLen + 1  ' space, nbytes, LF

  Dim numBuf(24) As Byte
  Dim lenBuf(24) As Byte
  Dim numPos As Long = EngPutNum(AddressOf(numBuf(0)), 0, opts.maxNew)
  Dim lenPos As Long = EngPutNum(AddressOf(lenBuf(0)), 0, promptLen)

  Dim msg As Pointer = Malloc(headLen + promptLen + 1)
  If IsNull(msg) Then
    SpinLockAcquire(ByRef g_lock)
    g_reqActive = 0
    g_reqCb = 0
    SpinLockRelease(ByRef g_lock)
    Return ENG_GEN_NOT_READY
  End If
  Dim pos As Long = 0
  ' "GENT "
  msg(pos) = 71
  msg(pos + 1) = 69
  msg(pos + 2) = 78
  msg(pos + 3) = 84
  msg(pos + 4) = 32
  pos = pos + 5
  EngCopyBytes(PtrAdd(msg, pos), AddressOf(numBuf(0)), numPos)
  pos = pos + numPos
  If samLen > 0 Then
    EngCopyBytes(PtrAdd(msg, pos), opts.samplingWords, samLen)
    pos = pos + samLen
  End If
  If opts.clip <> 0 Then
    ' " clip=1"
    msg(pos) = 32
    msg(pos + 1) = 99
    msg(pos + 2) = 108
    msg(pos + 3) = 105
    msg(pos + 4) = 112
    msg(pos + 5) = 61
    msg(pos + 6) = 49
    pos = pos + 7
  End If
  msg(pos) = 32  ' the space before nbytes (Python's f-string separator)
  pos = pos + 1
  EngCopyBytes(PtrAdd(msg, pos), AddressOf(lenBuf(0)), lenPos)
  pos = pos + lenPos
  ' plain=a:b,... cut=c,...
  If opts.plainCount > 0 Then
    msg(pos) = 32
    msg(pos + 1) = 112
    msg(pos + 2) = 108
    msg(pos + 3) = 97
    msg(pos + 4) = 105
    msg(pos + 5) = 110
    msg(pos + 6) = 61
    pos = pos + 7
    Dim pi As Integer = 0
    While pi < opts.plainCount Do
      If pi > 0 Then
        msg(pos) = 44  ' ","
        pos = pos + 1
      End If
      Dim sp As Long = EngPutNum(PtrAdd(msg, pos), 0, Long(EngIntAt(opts.plainStarts, pi)))
      pos = pos + sp
      msg(pos) = 58  ' ":"
      pos = pos + 1
      Dim ep As Long = EngPutNum(PtrAdd(msg, pos), 0, Long(EngIntAt(opts.plainEnds, pi)))
      pos = pos + ep
      pi = pi + 1
    End While
  End If
  If opts.cutCount > 0 Then
    msg(pos) = 32
    msg(pos + 1) = 99
    msg(pos + 2) = 117
    msg(pos + 3) = 116
    msg(pos + 4) = 61
    pos = pos + 5
    Dim cj As Integer = 0
    While cj < opts.cutCount Do
      If cj > 0 Then
        msg(pos) = 44  ' ","
        pos = pos + 1
      End If
      Dim cp As Long = EngPutNum(PtrAdd(msg, pos), 0, Long(EngIntAt(opts.cuts, cj)))
      pos = pos + cp
      cj = cj + 1
    End While
  End If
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

  Return EngWaitDone(pumpCb, pumpArg)
End Function

' Wait for the active request to end (DONE/ERR/engine-EOF), ticking the
' pump every PUMP_TICK_US when one was given. Shared by EngRunEx and
' EngGenerateIds (M2).
Private Function EngWaitDone(pumpCb As FuncPtr(arg As Pointer) As Integer, pumpArg As Pointer) As Integer
  Dim ticks As Long = 0
  Dim tickUs As Long = PUMP_TICK_US
  If tickUs < 1000 Then
    tickUs = 1000
  End If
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
    If IsNull(pumpCb) Then
      usleep(500)
    Else
      usleep(tickUs)
      ticks = ticks + 1
      pumpCb(pumpArg)
    End If
  End While
End Function

' Run one solo-text request with the full GENT line; then block until
' DONE/ERR/engine-EOF, exactly like EngGenerate. Returns the same codes.
Public Function EngGenerateEx(opts As EngGenOpts, prompt As Pointer, promptLen As Long, cb As FuncPtr(kind As Integer, data As Pointer, dataLen As Long) As Integer) As Integer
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
  Return EngRunEx(opts, prompt, promptLen, 0, 0)
End Function

' Run one solo-text request with the bare GENT line: write "GENT <max_new>
' <nbytes>\n" + prompt, then block until DONE/ERR/engine-EOF. cb fires per
' reply line (whole line, zero-copy, valid during the callback only; it must
' not call Eng* APIs). Returns ENG_GEN_DONE / ENG_GEN_FAILED / ENG_GEN_EOF /
' ENG_GEN_NOT_READY / ENG_GEN_BUSY.
Public Function EngGenerate(maxNew As Long, prompt As Pointer, promptLen As Long, cb As FuncPtr(kind As Integer, data As Pointer, dataLen As Long) As Integer) As Integer
  Dim opts As EngGenOpts
  opts.maxNew = maxNew
  opts.samplingWords = 0
  opts.clip = 0
  opts.plainStarts = 0
  opts.plainEnds = 0
  opts.plainCount = 0
  opts.cuts = 0
  opts.cutCount = 0
  Return EngGenerateEx(opts, prompt, promptLen, cb)
End Function

' =============================================================================
' M2: held prompts — PROMPT registration, GEN #handle continuations, PFREE
' (engine side: protocol.cpp take_text, prompt_handles.cpp, request_parse.cpp)
' =============================================================================

' The plain=/cut= span words at msg[pos] (EngRunEx's GENT spans, shared by
' the PROMPT line); pos advances past them.
Private Sub EngPutSpans(msg As Pointer, ByRef pos As Long, opts As EngGenOpts)
  If opts.plainCount > 0 Then
    msg(pos) = 32
    msg(pos + 1) = 112
    msg(pos + 2) = 108
    msg(pos + 3) = 97
    msg(pos + 4) = 105
    msg(pos + 5) = 110
    msg(pos + 6) = 61
    pos = pos + 7
    Dim pi As Integer = 0
    While pi < opts.plainCount Do
      If pi > 0 Then
        msg(pos) = 44
        pos = pos + 1
      End If
      Dim sp As Long = EngPutNum(PtrAdd(msg, pos), 0, Long(EngIntAt(opts.plainStarts, pi)))
      pos = pos + sp
      msg(pos) = 58
      pos = pos + 1
      Dim ep As Long = EngPutNum(PtrAdd(msg, pos), 0, Long(EngIntAt(opts.plainEnds, pi)))
      pos = pos + ep
      pi = pi + 1
    End While
  End If
  If opts.cutCount > 0 Then
    msg(pos) = 32
    msg(pos + 1) = 99
    msg(pos + 2) = 117
    msg(pos + 3) = 116
    msg(pos + 4) = 61
    pos = pos + 5
    Dim cj As Integer = 0
    While cj < opts.cutCount Do
      If cj > 0 Then
        msg(pos) = 44
        pos = pos + 1
      End If
      Dim cp As Long = EngPutNum(PtrAdd(msg, pos), 0, Long(EngIntAt(opts.cuts, cj)))
      pos = pos + cp
      cj = cj + 1
    End While
  End If
End Sub

' Register the text prompt as a held handle: "PROMPT <nbytes>[ plain=...][
' cut=...]\n<text>"; the engine tokenizes and holds it, answering
' "PROMPT <handle> <n>" (n = the prompt's token count). Nothing generates.
' The handle drives the GEN #handle continuations until EngFreePrompt.
' opts supplies only the plain/cut spans (as EngGenerateEx does). The wait
' covers a full-context tokenize (ENG_REG_TIMEOUT_MS). Returns the handle,
' or an ENG_PROMPT_* negative.
Public Function EngRegisterPrompt(opts As EngGenOpts, prompt As Pointer, promptLen As Long, ByRef n As Long) As Long
  n = 0
  SpinLockAcquire(ByRef g_lock)
  If g_ready = 0 Then
    SpinLockRelease(ByRef g_lock)
    Return ENG_PROMPT_NOT_READY
  End If
  If g_reqActive <> 0 Then
    SpinLockRelease(ByRef g_lock)
    Return ENG_PROMPT_BUSY
  End If
  SpinLockRelease(ByRef g_lock)
  ' the line: "PROMPT <nbytes>[ spans]\n" + the text
  Dim spanLen As Long = EngSpanWordsLen(opts)
  Dim headLen As Long = 7 + Long(EngNumLen(promptLen)) + spanLen + 1
  Dim numBuf(24) As Byte
  Dim lenPos As Long = EngPutNum(AddressOf(numBuf(0)), 0, promptLen)
  Dim msg As Pointer = Malloc(headLen + promptLen + 1)
  If IsNull(msg) Then
    Return ENG_PROMPT_OOM
  End If
  Dim pos As Long = 0
  msg(pos) = 80
  msg(pos + 1) = 82
  msg(pos + 2) = 79
  msg(pos + 3) = 77
  msg(pos + 4) = 80
  msg(pos + 5) = 84
  msg(pos + 6) = 32
  pos = 7
  EngCopyBytes(PtrAdd(msg, pos), AddressOf(numBuf(0)), lenPos)
  pos = pos + lenPos
  EngPutSpans(msg, ByRef pos, opts)
  msg(pos) = 10
  pos = pos + 1
  If promptLen > 0 Then
    EngCopyBytes(PtrAdd(msg, pos), prompt, promptLen)
  End If
  ' arm the wait BEFORE the line goes out (the answer cannot precede it)
  SpinLockAcquire(ByRef g_regLock)
  g_regWait = 1
  g_regHandle = -1
  g_regN = 0
  g_regErr = 0
  SpinLockRelease(ByRef g_regLock)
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
  ' poll for the answer
  Dim t0 As Long = EngNowMs()
  Dim rc As Long = ENG_PROMPT_TIMEOUT
  Dim st As Integer = 0
  While True Do
    SpinLockAcquire(ByRef g_regLock)
    st = g_regWait
    If st = 2 Then
      If g_regErr = 1 Then
        rc = ENG_PROMPT_FAILED
      Else
        rc = g_regHandle
        n = g_regN
      End If
    End If
    SpinLockRelease(ByRef g_regLock)
    If st <> 1 Then
      Break
    End If
    If (EngNowMs() - t0) > ENG_REG_TIMEOUT_MS Then
      Break
    End If
    usleep(2000)
  End While
  ' a timeout disarms the wait; the reader then mirrors a late answer to
  ' the engine log instead of parking on it
  If st = 1 Then
    SpinLockAcquire(ByRef g_regLock)
    g_regWait = 0
    SpinLockRelease(ByRef g_regLock)
  End If
  Free(msg)
  Return rc
End Function

' One request on a held handle (EngIdOpts): "GEN <max_new>[ k=v...][
' gprompt=N] #<handle>[+id,id,...]\n". The engine rebuilds the held prompt
' and takes what follows as the reply so far. Same request lifecycle,
' callback and pump as EngGenerateEx; same ENG_GEN_* return codes.
Public Function EngGenerateIds(opts As EngIdOpts, cb As FuncPtr(kind As Integer, data As Pointer, dataLen As Long) As Integer, pumpCb As FuncPtr(arg As Pointer) As Integer, pumpArg As Pointer) As Integer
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
  ' assemble the line
  Dim samLen As Long = 0
  If Not IsNull(opts.samplingWords) Then
    samLen = strlen(opts.samplingWords)
  End If
  Dim gpLen As Long = 0
  If opts.gprompt > 0 Then
    gpLen = 9 + Long(EngNumLen(opts.gprompt))
  End If
  Dim csvLen As Long = 0
  If opts.moreN > 0 Then
    csvLen = 1 + opts.moreN * Long(21)
  End If
  Dim headLen As Long = 4 + Long(EngNumLen(opts.maxNew)) + samLen + gpLen + 2 + Long(EngNumLen(opts.handle)) + csvLen + 1
  Dim numBuf(24) As Byte
  Dim msg As Pointer = Malloc(headLen + 1)
  If IsNull(msg) Then
    SpinLockAcquire(ByRef g_lock)
    g_reqActive = 0
    g_reqCb = 0
    SpinLockRelease(ByRef g_lock)
    Return ENG_PROMPT_OOM
  End If
  Dim pos As Long = 0
  msg(pos) = 71
  msg(pos + 1) = 69
  msg(pos + 2) = 78
  msg(pos + 3) = 32
  pos = 4
  Dim np As Long = EngPutNum(AddressOf(numBuf(0)), 0, opts.maxNew)
  EngCopyBytes(PtrAdd(msg, pos), AddressOf(numBuf(0)), np)
  pos = pos + np
  If samLen > 0 Then
    EngCopyBytes(PtrAdd(msg, pos), opts.samplingWords, samLen)
    pos = pos + samLen
  End If
  If gpLen > 0 Then
    msg(pos) = 32
    msg(pos + 1) = 103
    msg(pos + 2) = 112
    msg(pos + 3) = 114
    msg(pos + 4) = 111
    msg(pos + 5) = 109
    msg(pos + 6) = 112
    msg(pos + 7) = 116
    msg(pos + 8) = 61
    pos = pos + 9
    np = EngPutNum(AddressOf(numBuf(0)), 0, opts.gprompt)
    EngCopyBytes(PtrAdd(msg, pos), AddressOf(numBuf(0)), np)
    pos = pos + np
  End If
  msg(pos) = 32
  msg(pos + 1) = 35
  pos = pos + 2
  np = EngPutNum(AddressOf(numBuf(0)), 0, opts.handle)
  EngCopyBytes(PtrAdd(msg, pos), AddressOf(numBuf(0)), np)
  pos = pos + np
  If opts.moreN > 0 Then
    msg(pos) = 43
    pos = pos + 1
    Dim mi As Long = 0
    While mi < opts.moreN Do
      If mi > 0 Then
        msg(pos) = 44
        pos = pos + 1
      End If
      np = EngPutNum(AddressOf(numBuf(0)), 0, PtrRead(PtrAdd(opts.moreIds, mi * 8), Long))
      EngCopyBytes(PtrAdd(msg, pos), AddressOf(numBuf(0)), np)
      pos = pos + np
      mi = mi + 1
    End While
  End If
  msg(pos) = 10
  pos = pos + 1
  SpinLockAcquire(ByRef g_wlock)
  Dim off As Long = 0
  While off < pos Do
    Dim w As Long = write(g_toEngW, PtrAdd(msg, off), pos - off)
    If w <= 0 Then
      Break
    End If
    off = off + w
  End While
  SpinLockRelease(ByRef g_wlock)
  Free(msg)
  Return EngWaitDone(pumpCb, pumpArg)
End Function

' Free a held prompt ("PFREE <handle>"): the engine forgets it. A request
' that never frees leaks one (the engine evicts past its cap). Fire and
' forget — the engine answers nothing. 0 sent, -1 no engine.
Public Function EngFreePrompt(handle As Long) As Integer
  If handle <= 0 Then
    Return 0
  End If
  SpinLockAcquire(ByRef g_lock)
  Dim we As Integer = g_toEngW
  SpinLockRelease(ByRef g_lock)
  If we < 0 Then
    Return -1
  End If
  Dim buf(64) As Byte
  buf(0) = 80
  buf(1) = 70
  buf(2) = 82
  buf(3) = 69
  buf(4) = 69
  buf(5) = 32
  Dim np As Long = EngPutNum(AddressOf(buf(0)), 6, handle)
  buf(np) = 10
  SpinLockAcquire(ByRef g_wlock)
  Dim off As Long = 0
  While off <= np Do
    Dim w As Long = write(g_toEngW, PtrAdd(AddressOf(buf(0)), off), np + 1 - off)
    If w <= 0 Then
      Break
    End If
    off = off + w
  End While
  SpinLockRelease(ByRef g_wlock)
  Return 0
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

Public Function EngIsBusy() As Boolean
  SpinLockAcquire(ByRef g_lock)
  Dim a As Integer = g_reqActive
  SpinLockRelease(ByRef g_lock)
  Return a <> 0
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

' True when the silence watchdog killed a hung engine (the death note
' for /health + logs; reset by the next EngStart/restart).
Public Function EngSilenced() As Boolean
  SpinLockAcquire(ByRef g_lock)
  Dim s As Integer = g_silent
  SpinLockRelease(ByRef g_lock)
  Return s = 1
End Function

' Unexpected deaths + respawns so far (health / observability).
Public Function EngDeathCount() As Integer
  SpinLockAcquire(ByRef g_lock)
  Dim c As Integer = g_deathCount
  SpinLockRelease(ByRef g_lock)
  Return c
End Function

Public Function EngRestartCount() As Integer
  SpinLockAcquire(ByRef g_lock)
  Dim c As Integer = g_restartCount
  SpinLockRelease(ByRef g_lock)
  Return c
End Function

' Last reaped engine's exit code (-1 when a signal killed it).
Public Function EngLastExitCode() As Integer
  SpinLockAcquire(ByRef g_lock)
  Dim c As Integer = g_lastExitCode
  SpinLockRelease(ByRef g_lock)
  Return c
End Function

Public Function EngLastTermSig() As Integer
  SpinLockAcquire(ByRef g_lock)
  Dim c As Integer = g_lastTermSig
  SpinLockRelease(ByRef g_lock)
  Return c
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