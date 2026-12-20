' verbose-basalt src/chat.vb — P0.5 M2: /v1/chat/completions end to end.
'
' The chat path of Forks/basalt (handler.py _openai + service.py run +
' api/openai.py chunk shapes) as one pipeline:
'
'   ReqNormalize -> CQ4Encode -> CQ4RenderSpans -> GENT (EngGenerateEx)
'   -> T-id accumulation -> TkDetok (marks) -> CQ4Parse -> OpenAI JSON/SSE.
'
' M2 decisions (documented divergences):
' - SSE emission is FINAL-PARSE: the whole reply is generated, parsed and
'   only then written as its chunk sequence (the role chunk, one reasoning
'   delta, one content delta, one chunk per completed tool call, the finish
'   chunk + usage, [DONE]). Chunk order and content match openai_chunks;
'   timing does not (Python streams deltas as they are produced). The
'   incremental emitter lands before the service swap.
' - Sampling keys: temperature, top_p, top_k, min_p, the three penalties
'   (+ penalty_last_n) and seed. The wide-path keys (tfs, typical, top_a,
'   xtc, dynatemp, smoothing, relaxed_drafting, think_temp) are P1. Doubles
'   format as up-to-12-decimal fixed point; Python sends repr().
' - Server sampling defaults (P0.6): the config's model entry's sampling
'   keys merge under each request — request wins, a greedy request (temp 0)
'   drops the defaults' penalties (python service.py with_defaults).
' - finish_reason: "tool_calls" when the reply completed at least one call
'   and the engine said "stop"; "length" on the engine's "length"; else
'   "stop" (api/openai.py finish_reason).
' - usage: prompt/completion tokens from the engine's DONE line; reasoning_tokens counted per id while the parser is reasoning;
'   cached_tokens 0 (the conversation cache is P1), reasoning_tokens 0 (P1).
' - tool_calls arguments are RE-SERIALIZED from the parsed values with
'   Python's json.dumps separators (", " and ": "); Python streams the raw
'   argument text as written. Both parse to the same value.
' - call ids and chat ids: "call_"/"chatcmpl-" + 24 random hex (the
'   parser's ToolCall default and openai.py's uuid).
' - Engine ERR text: coded errors (context_overflow & co) report the
'   message after ": "; a REQUEST_ERRS prefix reads as the request's fault
'   (400), the rest as server_error (500) — process.py request_err.
' - One request at a time: the module gate (a mutex) serializes the whole
'   request (Python's fifo). ChatInit once before the first request.
'
' Prerequisites for the first request: TkLoadFromPack (the tokenizer) and
' EngStart (the engine). The model name is ChatSetModel.
'
' Bodies are arena-owned: the caller writes them out, then destroys the
' arena. NOT reentrant; the gate holds one request at a time.

Include "openai_req.vb"
Include "qwen4_chat.vb"
Include "engine.vb"
Include "tokenizer.vb"
Include "sync.vb"
Include "time.vb"
Include "env.vb"
Include "io.vb"
' fd-level I/O (IoFd*) comes from std/io.vb — engine.vb's raw declares are
' gone with the std migration; time from std/time.vb; env from std/env.vb.

Public Static CHAT_OK As Integer = 0

' --- the response shape the HTTP layer writes ---
Public Structure ChatOut
  Dim status As Integer          ' 200 / 400 / 500 / 503
  Dim contentType As Pointer     ' "application/json" | "text/event-stream"
  Dim body As Pointer            ' the whole body (arena-owned, NUL-terminated)
  Dim bodyLen As Long
End Structure

' =============================================================================
' Module state (the gate holds one request at a time)
' =============================================================================

Private Static g_gate As Mutex
Private Static g_inited As Integer = 0
Private Static g_model As Pointer = "qwen4"

' --- the in-flight request's token accumulation (callback side) ---
Private Static g_tokIds As Pointer = 0        ' Long[]
Private Static g_tokCap As Long = 0
Private Static g_tokN As Long = 0
Private Static g_doneGen As Long = 0
Private Static g_donePromptTokens As Long = 0
Private Static g_doneFinish As Pointer = 0    ' Malloc'd, NUL-terminated
Private Static g_errText As Pointer = 0       ' Malloc'd, NUL-terminated (after "ERR ")

' --- the streaming request's state (M2d; the gate serializes a request, the
' SpinLock the id ring: the reader thread appends, the pump thread drains) ---
Private Static g_stMode As Integer = 0         ' 1: ChatTokCb feeds the ring
Private Static g_stArena As Arena              ' the request arena (a copy)
Private Static g_stLock As SpinLock            ' guards the id ring
Private Static g_stIds As Pointer = 0          ' Long[] (append: reader; drain: pump)
Private Static g_stIdsCap As Long = 0
Private Static g_stIdsN As Long = 0            ' ids appended
Private Static g_stIdsHead As Long = 0         ' ids drained
Private Static g_stTextBuf As Pointer = 0      ' the detok output accumulator
Private Static g_stTextLen As Long = 0
Private Static g_stTextCap As Long = 0
Private Static g_stFeedBuf As Pointer = 0      ' this tick's detok bytes
Private Static g_stFeedLen As Long = 0
Private Static g_stFeedCap As Long = 0
Private Static g_thinkN As Long = 0            ' tokens fed while reasoning (usage)
Private Static g_thinkRgN As Integer = 0       ' the tick's per-id byte ranges
Private Static g_thinkRgs As Pointer = 0       ' Long[]: (start, len) pairs
Private Static g_thinkRgCap As Integer = 0
Private Static g_stEvN As Long = 0             ' the queued SSE payloads
Private Static g_stEvCap As Long = 0
Private Static g_stEvPtr As Pointer = 0        ' Pointer[] (Malloc'd payloads)
Private Static g_stEvLen As Pointer = 0        ' Long[]
Private Static g_stScratch As Pointer = 0
Private Static g_stScratchCap As Long = 0
Private Static g_stIdBuf As Pointer = 0        ' "chatcmpl-<24hex>" NUL-terminated
Private Static g_stCreated As Long = 0
Private Static g_stCallSeq As Integer = 0      ' the tool_calls index counter
Private Static g_stIncludeUsage As Integer = 0
Private Static g_stMark As Long = 0            ' the parser arena's rewind mark
Private Static g_stOpts As EngGenOpts
Private Static g_stPrompt As Pointer = 0
Private Static g_stPromptLen As Long = 0

' --- the thinking guards (GUARDS.md M1+M3; python service.py run()'s loop
' breakers): a thinking block that repeats one token, or completes fenced
' code blocks past its cap, or reaches its budget, ends at the next clean
' point — the engine gets STOP and the reply either CONTINUES on a held-
' handle pass (M3: the close/wrap-up is written, the model answers) or,
' with no room for the answer, finishes "length" (M1's circuit). The reopen
' force and the phase sampling are later milestones. ---
Private Static g_grLoopTokens As Long = 256    ' one token run this long ends the thinking (0: off)
Private Static g_grMaxBlocks As Integer = 0    ' completed ``` blocks in the thinking end it (0: off)
Private Static g_grRunId As Long = -1          ' the token the thinking is repeating
Private Static g_grRunN As Long = 0            ' how many in a row
Private Static g_grFences As Integer = 0       ' ``` fences counted across pieces
Private Static g_grCarry(2) As Byte            ' the piece tail a fence may straddle
Private Static g_grCarryN As Integer = 0
Private Static g_grFired As Integer = 0        ' a guard ended the thinking this request
Private Static g_grReason(96) As Byte          ' the log line's reason text
Private Static g_grScan(2120) As Byte          ' carry + this piece's bytes, for the fence scan
Private Static g_grBudgetDefault As Long = 0   ' the config's thinking budget (0: none)
Private Static g_grThought As Long = 0         ' the reasoning tokens fed this request
Private Static g_grBudget As Long = 0          ' this request's resolved budget (0: none)
Private Static g_grAnswerRoom As Long = -2     ' the answer reserve: -2 auto, -1 none, >= 0 fixed
Private Static g_grErrBuf(96) As Byte          ' a budget-field error's message

' --- the content-aware loop detector (GUARDS.md M5; a verbose-basalt addition,
' no python counterpart): the run breaker only sees ONE token repeated, so a
' phrase spiral ("OK, outputting now. Here goes." over and over) resets it and
' only the budget catches it — after burning the whole budget. This watches the
' token stream itself: a ring of the last ids, and when the block of the last
' g_lpBlock ids repeats an earlier block g_lpMin times over, the reply is stuck
' in a loop. It fires in BOTH phases — in the thinking it wraps like the other
' breakers (the model answers), in the answer (no thinking left to close) it
' stops the generation. g_lpBlock 0 = off. ---
Private Static g_lpBlock As Long = 16           ' the repeating block's length in ids (0: off)
Private Static g_lpMin As Long = 2              ' earlier repeats needed to fire (block seen g_lpMin+1 times)
Private Static g_lpWin(512) As Long             ' the ring of the last ids (logical pos k at k mod 512)
Private Static g_lpCount As Long = 0            ' ids pushed this request (monotonic; the ring index)

' --- the server's sampling defaults (P0.6; python service.py
' with_defaults). The config's model entry's sampling keys, one slot per
' key in the merge order: 0 temperature, 1 top_p, 2 top_k, 3 min_p,
' 4 presence_penalty, 5 frequency_penalty, 6 repetition_penalty,
' 7 penalty_last_n, 8 seed. set[i] = 1 when the entry sets the key;
' val[i] carries the number (the int keys hold whole numbers). main.vb
' pushes them here; ChatSamplingWords lets a request's own field win. ---
Private Static g_sampSet(9) As Integer
Private Static g_sampVal(9) As Double

' --- M3: the wrap continuation (GUARDS.md). A fired guard with a held
' handle and room for the answer CLOSES the thinking and CONTINUES the
' reply (python's wrap): the pass's seg ids plus the written extra ids ride
' the next GEN #handle line, and the model answers instead of the stream
' ending. g_stGenN is python's n; the pass/reply accumulators carry the
' ids; g_stWrapping marks the pending continuation. ---
Private Static g_stHandle As Long = 0           ' the held prompt's handle (0: GENT fallback)
Private Static g_stGenN As Long = 0             ' tokens generated this request, all passes
Private Static g_stPassIds As Pointer = 0       ' Long[]: this pass's ids (the seg)
Private Static g_stPassN As Long = 0
Private Static g_stPassCap As Long = 0
Private Static g_stReplyIds As Pointer = 0      ' Long[]: the cumulative reply (seg + extra)
Private Static g_stReplyN As Long = 0
Private Static g_stReplyCap As Long = 0
Private Static g_stWrapping As Integer = 0      ' a guard fired with room: a pass follows
Private Static g_stWrapWasBudget As Integer = 0 ' the fire was the budget's
Private Static g_stWrapsDone As Integer = 0     ' continuations completed after the last fire
Private Static g_stEndedOnFire As Integer = 0   ' the stream ended on a fire that did not continue
Private Static g_grPassStopped As Integer = 0   ' this pass fired: the pump stops draining it
Private Static g_stWrapReason(160) As Byte      ' the fire's reason, for the wrap's log line
' thinking_temperature phase sampling (python, M4b): the request's thinking
' block runs at its own temperature — the engine's phase machine watches the
' picks, samples at think_temp inside the block and ends the pass on the
' close tag (think_close), so the next pass takes the answer phase's words.
Private Static g_stPhaseThink As Integer = 0     ' the request set thinking_temperature (1)
Private Static g_stPhaseWords As Pointer = 0     ' the base words + think_temp/think_close
Private Static g_stPassWasThinking As Integer = 0 ' the pass started inside the thinking
Private Static g_wrapFixIds(15) As Long         ' the wrap-up sentence's ids (real pack)
Private Static g_wrapFixGuard As Long = 248069  ' the close id the fixture was computed for
Private Static g_wrapFixN As Integer = 0        ' the fixture's id count (0: not filled)

' The guard knobs from the config's model entry (main.vb; the text words
' carry the numbers, null keeps the default: 256 loop tokens, 0 blocks).
Public Sub ChatSetThinkingGuard(loopText As Pointer, blocksText As Pointer)
  If Not IsNull(loopText) Then
    Dim v As Long = ChatParseWordNum(loopText)
    If v < 0 Then
      v = 0
    End If
    g_grLoopTokens = v
  End If
  If Not IsNull(blocksText) Then
    Dim b As Integer = Integer(ChatParseWordNum(blocksText))
    If b < 0 Then
      b = 0
    End If
    g_grMaxBlocks = b
  End If
End Sub

' The thinking budget from the config's model entry (python's
' --reasoning-budget-tokens default: 0 = none). Null keeps the default.
Public Sub ChatSetThinkingBudget(budgetText As Pointer)
  If Not IsNull(budgetText) Then
    Dim v As Long = ChatParseWordNum(budgetText)
    If v < 0 Then
      v = 0
    End If
    g_grBudgetDefault = v
  End If
End Sub

' The answer room (python's --answer-room, M4b): "auto" (a quarter of the
' cap, at least 512, at most half) or a whole number of tokens kept for
' closing the thinking and the answer (0: none). Null keeps the default;
' python's argparse refuses a negative, a config word that is not a number
' reads as none here.
Public Sub ChatSetAnswerRoom(text As Pointer)
  If IsNull(text) Then
    Return
  End If
  If StrEq(text, "auto") Then
    g_grAnswerRoom = -2
    Return
  End If
  Dim v As Long = ChatParseWordNum(text)
  If v < 0 Then
    v = 0
  End If
  g_grAnswerRoom = v
End Sub

' The content-aware loop detector's block length (GUARDS.md M5): the number of
' ids a repeated block must span before it counts as a loop (0: off). Null
' keeps the default (16); a negative reads as off. The repeat count (g_lpMin)
' is fixed at 2 — the block must be seen three times over.
Public Sub ChatSetLoopBlock(text As Pointer)
  If IsNull(text) Then
    Return
  End If
  Dim v As Long = ChatParseWordNum(text)
  If v < 0 Then
    v = 0
  End If
  g_lpBlock = v
End Sub

' One server sampling default (P0.6; main.vb pushes the config's model
' entry). key is the merge-order index (0 temperature, 1 top_p, 2 top_k,
' 3 min_p, 4 presence_penalty, 5 frequency_penalty, 6 repetition_penalty,
' 7 penalty_last_n, 8 seed); v is the number. Out-of-range keys are
' ignored. Quirk: a default is only ever set, never cleared here — a
' second CfgLoad in one process would stack on the first (the serve path
' loads once).
Public Sub ChatSetSampDefault(key As Integer, v As Double)
  If (key >= 0) And (key < 9) Then
    g_sampSet(key) = 1
    g_sampVal(key) = v
  End If
End Sub

' Clear every server sampling default (P0.6). The serve path loads the
' config once and never clears; the test harness resets between cases so
' one test's defaults do not ride the next test's requests.
Public Sub ChatClearSampDefaults()
  Dim i As Integer = 0
  While i < 9 Do
    g_sampSet(i) = 0
    g_sampVal(i) = 0.0
    i = i + 1
  End While
End Sub

' python's answer_reserve: the tokens of a thinking reply's cap kept for
' its answer. auto: 0 under the min cap, else a quarter at least 512 and at
' most half; a fixed room: min(N, cap - 1) (thinking keeps at least one
' token); none: 0.
Private Function ChatAnswerReserve(maxNew As Long) As Long
  If g_grAnswerRoom = -1 Then
    Return 0
  End If
  If g_grAnswerRoom >= 0 Then
    Dim fx As Long = g_grAnswerRoom
    If fx > (maxNew - 1) Then
      fx = maxNew - 1
    End If
    If fx < 0 Then
      fx = 0
    End If
    Return fx
  End If
  If maxNew < 32 Then
    Return 0
  End If
  Dim res As Long = maxNew / 4
  If res < 512 Then
    res = 512
  End If
  Dim halfCap As Long = maxNew / 2
  If res > halfCap Then
    res = halfCap
  End If
  Return res
End Function

' The answer-room's text for the budget log line (python prints the option
' itself: "auto" or the number).
Private Sub ChatAnswerRoomText(ByRef buf As Pointer)
  If g_grAnswerRoom = -2 Then
    buf = "auto"
    Return
  End If
  If g_grAnswerRoom = -1 Then
    buf = "0"
    Return
  End If
  buf = ChatLongStr(ByRef g_stArena, g_grAnswerRoom)
End Sub

' 1 when a guard fired (the HTTP layer's finish override reads it too).
Public Function ChatStreamGuardFired() As Integer
  Return g_grFired
End Function

' An unbuffered "[server] ..." note from the serve layer (main.vb): the
' registration fallback and the request's ending carry their reasons, so a
' fast failure is never dark (the big1m lesson).
Public Sub ChatLogNote(body As Pointer)
  ChatLogLine(body)
End Sub

' The engine's last ERR line text (null when none rode this request).
Public Function ChatStreamErr() As Pointer
  Return g_errText
End Function

' Format "prefix<rc>:<tail>" into a caller buffer (the tail bounded).
Public Sub ChatNoteRc(prefix As Pointer, rc As Long, tail As Pointer, buf As Pointer)
  Dim p As Long = 0
  p = ChatCopy(buf, p, prefix, Long(StrLen(prefix)))
  p = ChatPutNum(buf, p, rc)
  If Not IsNull(tail) Then
    buf(p) = 58
    p = p + 1
    Dim tl As Long = Long(StrLen(tail))
    If tl > 200 Then
      tl = 200
    End If
    p = ChatCopy(buf, p, tail, tl)
  End If
  buf(p) = 0
End Sub

' One log line on stdout, one write, no buffering (python's prints).
' M4b+: the line also rides the serve journal (below) when it is open.
Private Sub ChatLogLine(body As Pointer)
  VbJournalLine(body)
End Sub

' =============================================================================
' The serve journal: every note rides stdout AND ~/.cache/verbose-basalt/serve.log
' — timestamped (UTC+7, the deployment's zone), unbuffered, append-only — so a
' request's whole story (open, guard fires, wrap, finish, any failure's rc and
' the engine's ERR text) survives a killed server without a systemd journal.
' The engine's own log stays beside it (engine.log). ServeMain opens the file
' (VbJournalInit); the test suites drive chat.vb without it, so they never
' write into the deployment's journal. No rotation: a line per request — the
' deployment's file to clear when it grows.
' =============================================================================
Private Static g_sjFd As Integer = -1
Private Static g_sjPath As Pointer = 0

Public Sub VbJournalInit()
  If g_sjFd >= 0 Then
    Return
  End If
  Dim home As Pointer = GetEnv("HOME")
  If IsNull(home) Then
    Return
  End If
  g_sjPath = home & "/.cache/verbose-basalt/serve.log"
  ' O_WRONLY|O_CREAT|O_APPEND, mode 0644
  g_sjFd = IoFdOpen(g_sjPath, IoO_WRONLY Or IoO_CREAT Or IoO_APPEND, 420)
  If g_sjFd < 0 Then
    g_sjFd = -1
  End If
End Sub

' One journal line: "[YYYY-MM-DD HH:MM:SS] [server] body" — one unbuffered
' write to the journal (when open) and one to stdout. A killed server keeps
' its last word. The stamp is std/time.vb's (the machine's zone).
Private Sub VbJournalLine(body As Pointer)
  Dim line(512) As Byte
  Dim stamp(24) As Byte
  Dim p As Integer = 0
  If TimeStampNow(AddressOf(stamp(0)), 24, True) = 19 Then
    line(p) = 91
    p = p + 1
    Dim si As Integer = 0
    While si < 19 Do
      line(p) = stamp(si)
      p = p + 1
      si = si + 1
    End While
    line(p) = 93
    p = p + 1
    line(p) = 32
    p = p + 1
  End If
  line(p) = 91
  line(p + 1) = 115
  line(p + 2) = 101
  line(p + 3) = 114
  line(p + 4) = 118
  line(p + 5) = 101
  line(p + 6) = 114
  line(p + 7) = 93
  line(p + 8) = 32
  p = p + 9
  Dim i As Long = 0
  While (body(i) <> 0) And (p < 500) Do
    line(p) = body(i)
    p = p + 1
    i = i + 1
  End While
  line(p) = 10
  p = p + 1
  If g_sjFd >= 0 Then
    IoFdWriteAll(g_sjFd, AddressOf(line(0)), p)
  End If
  ' stdout: a lost line is not worth a retry (parity with the raw write)
  IoFdWriteAll(1, AddressOf(line(0)), p)
End Sub

' The breakers' log line, python's shape: "thinking <reason>, ending it".
Private Sub ChatGuardLog(reason As Pointer)
  Dim body(160) As Byte
  Dim pre As Pointer = "thinking "
  Dim post As Pointer = ", ending it"
  Dim n As Long = 0
  Dim i As Integer = 0
  While pre(i) <> 0 Do
    body(n) = pre(i)
    n = n + 1
    i = i + 1
  End While
  i = 0
  While reason(i) <> 0 Do
    body(n) = reason(i)
    n = n + 1
    i = i + 1
  End While
  i = 0
  While post(i) <> 0 Do
    body(n) = post(i)
    n = n + 1
    i = i + 1
  End While
  ChatLogLine(AddressOf(body(0)))
End Sub

' python's wrap_up_fits: whether the cap holds the wrap-up past its answer's
' reserve (a smaller cap closes the thinking with the bare close). The
' wrap-up costs 16 ids: the fixture sentence (15) + the close tag (1);
' qwen4's answer_lead is "". The reserve is answer_budget's (the
' answer-room knob: auto / fixed / none).
Private Function ChatWrapUpFits(maxNew As Long) As Boolean
  Return (maxNew - ChatAnswerReserve(maxNew) - 16) >= 1
End Function

' What a fired breaker does (python's wrap). With a held handle and room
' for the answer, the thinking is closed and the reply CONTINUES (M3): the
' pass ends, ChatWrapContinue writes the extra ids, logs python's line
' (once the room check passed — python logs there, not here) and runs the
' next pass. Without (no room, or the GENT fallback): the stream ends at
' "length" (python's break writes and logs nothing; the GENT fallback
' keeps the M1 circuit close visible instead). The budget's wrap turns the
' budget off (python: budget = None — the wrap is the budget's last word).
Private Sub ChatGuardFire(reason As Pointer, isBudget As Integer)
  g_grFired = 1
  g_grFences = 0
  g_grCarryN = 0
  g_grPassStopped = 1
  EngStopRequest()
  ' drop what was not fed: the ring's remaining ids (the engine's last
  ' tokens before the STOP land but are never read — python breaks out of
  ' the token loop and closes), this tick's ranges and feed bytes
  SpinLockAcquire(ByRef g_stLock)
  g_stIdsHead = 0
  g_stIdsN = 0
  SpinLockRelease(ByRef g_stLock)
  g_thinkRgN = 0
  g_stFeedLen = 0
  If (g_stHandle > 0) And (g_stOpts.maxNew - g_stGenN >= 1) Then
    ' python's wrap: close the thinking, continue into the answer
    g_stWrapping = 1
    g_stWrapWasBudget = isBudget
    If isBudget = 1 Then
      g_grBudget = 0
    Else
      ' the looped fire's reason rides to the wrap's log line
      Dim wn As Long = 0
      If Not IsNull(reason) Then
        wn = ChatCopy(AddressOf(g_stWrapReason(0)), 0, reason, Long(StrLen(reason)))
      End If
      g_stWrapReason(wn) = 0
    End If
  Else
    ' no room (or no handle): python's break — the stream ends at "length",
    ' nothing written, nothing logged; the GENT fallback keeps the M1
    ' circuit close visible instead
    g_stEndedOnFire = 1
    If g_stHandle = 0 Then
      If isBudget = 1 Then
        Dim bpn As Long = 0
        Dim bnc1 As Pointer = "thinking budget reached ("
        bpn = ChatCopy(AddressOf(g_grReason(0)), bpn, bnc1, Long(StrLen(bnc1)))
        bpn = ChatPutNum(AddressOf(g_grReason(0)), bpn, g_grThought)
        Dim bnc2 As Pointer = " tokens), ending it"
        bpn = ChatCopy(AddressOf(g_grReason(0)), bpn, bnc2, Long(StrLen(bnc2)))
        g_grReason(bpn) = 0
        ChatLogLine(AddressOf(g_grReason(0)))
      Else
        ChatGuardLog(reason)
      End If
      Dim mb As Pointer = TkMarkBytes(TK_SLOT_THINK_CLOSE)
      If Not IsNull(mb) Then
        Dim frc As Integer = CQ4StreamFeed(mb, 4, 0)
        If frc <> CQ4_OK Then
          frc = 0   ' the close could not be written; the stop stands
        End If
      End If
    End If
  End If
End Sub

' --- the content-aware loop detector (GUARDS.md M5) ---

' Push one id onto the detector's ring. The ring keeps the last 512 ids; the
' logical position k (0 = oldest kept) lives at k mod 512, g_lpCount counting
' every id pushed this request so the most recent sits at (g_lpCount-1) mod 512.
Private Sub ChatLoopPush(rid As Long)
  g_lpWin(Integer(g_lpCount Mod 512)) = rid
  g_lpCount = g_lpCount + 1
End Sub

' How many earlier blocks in the ring equal the block of the last g_lpBlock
' ids. An earlier block sits s ids back (s >= 1); it matches when all g_lpBlock
' ids line up. The scan stops at g_lpMin matches (the fire threshold) — a
' spiral reaches it in a few hundred ids, ordinary text never does. 0 when the
' detector is off or the ring holds less than two blocks.
Private Function ChatLoopRepeat() As Long
  If g_lpBlock < 2 Then
    Return 0
  End If
  Dim avail As Long = g_lpCount
  If avail > 512 Then
    avail = 512
  End If
  Dim L As Long = g_lpBlock
  If avail < (2 * L) Then
    Return 0
  End If
  Dim matches As Long = 0
  Dim s As Long = 1
  While (s + L) <= avail Do
    Dim m As Integer = 1
    Dim j As Long = 0
    While j < L Do
      Dim cur As Integer = Integer((g_lpCount - 1 - j) Mod 512)
      Dim old As Integer = Integer((g_lpCount - 1 - (s + j)) Mod 512)
      If g_lpWin(cur) <> g_lpWin(old) Then
        m = 0
        Break
      End If
      j = j + 1
    End While
    If m = 1 Then
      matches = matches + 1
      If matches >= g_lpMin Then
        Break
      End If
    End If
    s = s + 1
  End While
  Return matches
End Function

' The answer phase's loop stop (GUARDS.md M5): the model is repeating a block
' in its answer and there is no thinking left to close. Stop the engine, drop
' the undrained ring (the engine's last tokens before the STOP are never read,
' the ChatGuardFire shape), and end the stream at "length" — the reply was cut,
' not completed. Python has no counterpart (its answer phase is unguarded).
Private Sub ChatAnswerLoopStop()
  g_grFired = 1
  g_grPassStopped = 1
  EngStopRequest()
  SpinLockAcquire(ByRef g_stLock)
  g_stIdsHead = 0
  g_stIdsN = 0
  SpinLockRelease(ByRef g_stLock)
  g_thinkRgN = 0
  g_stFeedLen = 0
  g_stEndedOnFire = 1
  Dim bp As Long = 0
  Dim bc1 As Pointer = "answer repeated a "
  bp = ChatCopy(AddressOf(g_grReason(0)), bp, bc1, Long(StrLen(bc1)))
  bp = ChatPutNum(AddressOf(g_grReason(0)), bp, g_lpBlock)
  Dim bc2 As Pointer = "-token block, stopping"
  bp = ChatCopy(AddressOf(g_grReason(0)), bp, bc2, Long(StrLen(bc2)))
  g_grReason(bp) = 0
  ChatLogLine(AddressOf(g_grReason(0)))
End Sub

' Resolve this request's thinking budget (python service.py reasoning_budget
' + answer_budget): the request's field wins (reasoning_budget_tokens, then
' thinking_budget_tokens, then llama.cpp's reasoning_budget, then
' Anthropic's thinking.budget_tokens; a null reads as absent; a whole float
' is its integer; an explicit non-positive opts out), the config default
' fills in, and the answer-room's room cap keeps the answer its share
' (ANSWER_ROOM_MIN_CAP 32, ANSWER_RESERVE_MIN 512, a quarter of the cap at
' most half; the wrap-up's 16 ids come out of the thinking's share when it
' fits — M3). Sets g_grBudget; 0 ok, -1: not a whole number
' (the message lands in g_grErrBuf).
Private Function ChatResolveBudget(reqDoc As JsonDoc, reqId As Integer, maxNew As Long, thinking As Integer) As Integer
  Dim bid As Integer = JsonGet(ByRef reqDoc, reqId, "reasoning_budget_tokens")
  If bid < 0 Then
    bid = JsonGet(ByRef reqDoc, reqId, "thinking_budget_tokens")
  End If
  If bid < 0 Then
    bid = JsonGet(ByRef reqDoc, reqId, "reasoning_budget")
  End If
  If bid < 0 Then
    Dim tid As Integer = JsonGet(ByRef reqDoc, reqId, "thinking")
    If tid >= 0 Then
      If JsonKindOf(ByRef reqDoc, tid) = 7 Then
        bid = JsonGet(ByRef reqDoc, tid, "budget_tokens")
      End If
    End If
  End If
  Dim explicit As Integer = 0
  Dim value As Long = 0
  If (bid >= 0) And (Not JsonIsNull(ByRef reqDoc, bid)) Then
    explicit = 1
    If JsonKindOf(ByRef reqDoc, bid) = 3 Then
      value = JsonAsLong(ByRef reqDoc, bid, 0)
    Else
      If JsonKindOf(ByRef reqDoc, bid) = 4 Then
        ' a whole float is its integer (python takes 5.0 as 5)
        Dim fv As Double = JsonAsDouble(ByRef reqDoc, bid, 0.0)
        Dim iv As Long = Long(fv)
        If fv = Double(iv) Then
          value = iv
        Else
          Dim em As Pointer = "reasoning_budget_tokens: expected a whole number (0 = none)"
          Dim ei As Integer = 0
          While em(ei) <> 0 Do
            g_grErrBuf(ei) = em(ei)
            ei = ei + 1
          End While
          g_grErrBuf(ei) = 0
          Return -1
        End If
      Else
        Dim em2 As Pointer = "reasoning_budget_tokens: expected a whole number (0 = none)"
        Dim ei2 As Integer = 0
        While em2(ei2) <> 0 Do
          g_grErrBuf(ei2) = em2(ei2)
          ei2 = ei2 + 1
        End While
        g_grErrBuf(ei2) = 0
        Return -1
      End If
    End If
  End If
  Dim budget As Long = 0
  If explicit = 1 Then
    If value > 0 Then
      budget = value
    End If
  Else
    budget = g_grBudgetDefault
  End If
  If (thinking = 1) And (budget > 0) Then
    Dim reserve As Long = ChatAnswerReserve(maxNew)
    If reserve > 0 Then
      Dim room As Long = maxNew - reserve
      ' python's answer_budget: the wrap-up written at the limit comes out
      ' of the thinking's share, so the answer keeps its whole reserve
      If ChatWrapUpFits(maxNew) Then
        room = room - 16
      End If
      If budget > room Then
        budget = room
        Dim rn As Long = 0
        Dim b1 As Pointer = "thinking budget "
        rn = ChatCopy(AddressOf(g_grReason(0)), rn, b1, Long(StrLen(b1)))
        rn = ChatPutNum(AddressOf(g_grReason(0)), rn, room)
        Dim b2 As Pointer = " tokens, output cap "
        rn = ChatCopy(AddressOf(g_grReason(0)), rn, b2, Long(StrLen(b2)))
        rn = ChatPutNum(AddressOf(g_grReason(0)), rn, maxNew)
        Dim b3 As Pointer = " (answer-room "
        rn = ChatCopy(AddressOf(g_grReason(0)), rn, b3, Long(StrLen(b3)))
        Dim rt As Pointer = 0
        ChatAnswerRoomText(ByRef rt)
        rn = ChatCopy(AddressOf(g_grReason(0)), rn, rt, Long(StrLen(rt)))
        Dim b4 As Pointer = ")"
        rn = ChatCopy(AddressOf(g_grReason(0)), rn, b4, Long(StrLen(b4)))
        g_grReason(rn) = 0
        ChatLogLine(AddressOf(g_grReason(0)))
      End If
    End If
  End If
  g_grBudget = budget
  Return 0
End Function

' Start the request gate. Call once at startup, before any request thread.
Public Sub ChatInit()
  If g_inited = 0 Then
    MutexInit(ByRef g_gate)
    g_inited = 1
    ' the wrap-up fixture (GUARDS.md M2): "\n\nI have thought about this long
    ' enough; time to give my answer." on Qwen4-35B-A3B-NVFP4 (round-trip
    ' verified). The ids are pack-bound: the runtime appends the resolved
    ' TkControlId(THINK_CLOSE) and drops the sentence when the loaded pack
    ' does not resolve the guard's close id (a bare close then).
    g_wrapFixIds(0) = 271
    g_wrapFixIds(1) = 40
    g_wrapFixIds(2) = 599
    g_wrapFixIds(3) = 3272
    g_wrapFixIds(4) = 883
    g_wrapFixIds(5) = 411
    g_wrapFixIds(6) = 1248
    g_wrapFixIds(7) = 3213
    g_wrapFixIds(8) = 26
    g_wrapFixIds(9) = 854
    g_wrapFixIds(10) = 310
    g_wrapFixIds(11) = 2873
    g_wrapFixIds(12) = 821
    g_wrapFixIds(13) = 4087
    g_wrapFixIds(14) = 13
    g_wrapFixN = 15
  End If
End Sub

' The model name the responses carry (caller-owned; lives for the process).
Public Sub ChatSetModel(name As Pointer)
  If Not IsNull(name) Then
    g_model = name
  End If
End Sub

' =============================================================================
' Small helpers
' =============================================================================

' Decimal digits at p; advances *pos past them. -1 when no digits.
Private Function ChatNumAt(p As Pointer, ByRef pos As Long) As Long
  Dim v As Long = -1
  Dim c As Integer = Long(p(pos)) And 255
  While (c >= 48) And (c <= 57) Do
    If v < 0 Then
      v = 0
    End If
    v = v * Long(10) + Long(c - 48)
    pos = pos + 1
    c = Long(p(pos)) And 255
  End While
  Return v
End Function

' The word of line starting at *pos (advanced past it and its trailing
' spaces). Malloc'd NUL-terminated copy; 0 when empty.
Private Function ChatWordAt(line As Pointer, len As Long, ByRef pos As Long) As Pointer
  Dim c As Integer = Long(line(pos)) And 255
  While (pos < len) And (c = 32) Do
    pos = pos + 1
    c = Long(line(pos)) And 255
  End While
  Dim start As Long = pos
  c = Long(line(pos)) And 255
  While (pos < len) And (c <> 32) And (c <> 0) Do
    pos = pos + 1
    c = Long(line(pos)) And 255
  End While
  Dim n As Long = pos - start
  If n <= 0 Then
    Return 0
  End If
  Dim w As Pointer = Malloc(n + 1)
  If IsNull(w) Then
    Return 0
  End If
  Dim i As Long = 0
  While i < n Do
    w(i) = line(start + i)
    i = i + 1
  End While
  w(n) = 0
  Return w
End Function

' n random hex chars (arena-owned NUL-terminated string).
Private Function ChatRandHex(ByRef a As Arena, n As Integer) As Pointer
  Dim out As Pointer = ArenaAllocBytes(ByRef a, Long(n) + 1)
  If IsNull(out) Then
    Return 0
  End If
  Dim raw(16) As Byte
  Dim fd As Integer = IoFdOpen("/dev/urandom", IoO_RDONLY, 0)
  Dim have As Long = 0
  If fd >= 0 Then
    Dim want As Long = Long((n + 1) / 2)
    If want > 16 Then
      want = 16
    End If
    have = IoFdRead(fd, AddressOf(raw(0)), want)
    IoFdClose(fd)
  End If
  If have < 0 Then
    have = 0
  End If
  Dim hexd(16) As Byte
  hexd(0) = 48
  hexd(1) = 49
  hexd(2) = 50
  hexd(3) = 51
  hexd(4) = 52
  hexd(5) = 53
  hexd(6) = 54
  hexd(7) = 55
  hexd(8) = 56
  hexd(9) = 57
  hexd(10) = 97
  hexd(11) = 98
  hexd(12) = 99
  hexd(13) = 100
  hexd(14) = 101
  hexd(15) = 102
  Dim i As Integer = 0
  While i < n Do
    Dim b As Integer = 48
    If Long(i) < Long(have) * Long(2) Then
      Dim rb As Integer = Long(raw(i / 2)) And 255
      If (i Mod 2) = 0 Then
        rb = rb / 16
      Else
        rb = rb Mod 16
      End If
      b = Long(hexd(rb)) And 255
    End If
    out(i) = Byte(b)
    i = i + 1
  End While
  out(n) = 0
  Return out
End Function

' A non-negative Long as an arena string (local itoa: engine.vb's is Private).
Private Function ChatLongStr(ByRef a As Arena, v As Long) As Pointer
  Dim buf As Pointer = ArenaAllocBytes(ByRef a, 24)
  If IsNull(buf) Then
    Return "0"
  End If
  If v <= 0 Then
    buf(0) = 48
    buf(1) = 0
    Return buf
  End If
  Dim rev(24) As Byte
  Dim count As Integer = 0
  Dim w As Long = v
  While w > 0 Do
    rev(count) = 48 + Integer(w Mod 10)
    count = count + 1
    w = w / 10
  End While
  Dim i As Integer = 0
  While i < count Do
    buf(i) = rev(count - 1 - i)
    i = i + 1
  End While
  buf(count) = 0
  Return buf
End Function

' The unix timestamp as a Long (std/time.vb's TimeNow).
Private Function ChatNow() As Long
  Return TimeNow()
End Function

' =============================================================================
' Sampling words (process.py sampling_keys, the M2 subset)
' =============================================================================

' Is the node a number (int or float; a bool is not)? Fill v (double) and
' i (long, the integral value). Returns 1 when it is one.
Private Function ChatNumOf(reqDoc As JsonDoc, id As Integer, ByRef v As Double, ByRef i As Long) As Integer
  If id < 0 Then
    Return 0
  End If
  Dim k As Integer = JsonKindOf(ByRef reqDoc, id)
  If k = 3 Then
    i = JsonAsLong(ByRef reqDoc, id, 0)
    v = Double(i)
    Return 1
  End If
  If k = 4 Then
    v = JsonAsDouble(ByRef reqDoc, id, 0.0)
    i = Long(v)
    Return 1
  End If
  Return 0
End Function

' Format one double into an arena string (the writer's fixed-point form).
Private Function ChatFmtDouble(ByRef a As Arena, v As Double) As Pointer
  Dim w As JsonWriter = JwNew(ByRef a, 64)
  If w.overflow Then
    Return 0
  End If
  JwPutDoubleRaw(ByRef w, v)
  Return JwFinish(ByRef w)
End Function

' Append " key=value" to buf (each word carries its LEADING space, the way
' Python's sampling_keys builds them). Returns the new string.
Private Function ChatAppendWord(ByRef a As Arena, cur As Pointer, key As Pointer, val As Pointer) As Pointer
  If IsNull(cur) Then
    Return " " & key & "=" & val
  End If
  Return cur & " " & key & "=" & val
End Function

' The effective sampling value for one key: the request's field when it
' names a number, else the server default (when set and not greedy-
' dropped). dropIt = 1 skips the default (the request's temperature is 0
' and the key is one of python's GREEDY_DROPS). Returns 1 with v (double)
' and i (the integral value) filled, 0 when neither names the key.
' Quirk: an int key whose default is not whole (top_k 2.5) fails the
' caller's Double(i)=v check and is dropped, as python's range check would
' refuse at load.
Private Function ChatSampEffVal(reqDoc As JsonDoc, reqId As Integer, field As Pointer, key As Integer, dropIt As Integer, ByRef v As Double, ByRef i As Long) As Integer
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, field), ByRef v, ByRef i) = 1 Then
    Return 1
  End If
  If (dropIt = 0) And (g_sampSet(key) = 1) Then
    v = g_sampVal(key)
    i = Long(v)
    Return 1
  End If
  Return 0
End Function

' The sampling words: " temperature=0.7 top_p=0.9 ..." (each with a
' leading space, Python's order) or 0 when nothing is set. The request's
' fields win over the server defaults (python service.py with_defaults:
' {**defaults, **req_values}); a request that sets temperature 0 drops
' the defaults' penalties (GREEDY_DROPS), its own staying. Values are
' sent as given (the engine validates its own flags).
Private Function ChatSamplingWords(ByRef a As Arena, reqDoc As JsonDoc, reqId As Integer) As Pointer
  Dim words As Pointer = 0
  Dim v As Double = 0.0
  Dim i As Long = 0

  ' the request's temperature == 0 (greedy): the server's default penalties
  ' are dropped (python GREEDY_DROPS); the request's own penalties stay
  Dim greedy As Integer = 0
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "temperature"), ByRef v, ByRef i) = 1 Then
    If v = 0.0 Then
      greedy = 1
    End If
  End If

  ' temperature: only when > 0 (0 is greedy, as an absent one)
  If ChatSampEffVal(reqDoc, reqId, "temperature", 0, 0, ByRef v, ByRef i) = 1 Then
    If v > 0.0 Then
      words = ChatAppendWord(ByRef a, words, "temperature", ChatFmtDouble(ByRef a, v))
    End If
  End If
  ' top_p
  If ChatSampEffVal(reqDoc, reqId, "top_p", 1, 0, ByRef v, ByRef i) = 1 Then
    words = ChatAppendWord(ByRef a, words, "top_p", ChatFmtDouble(ByRef a, v))
  End If
  ' top_k: a whole number
  If ChatSampEffVal(reqDoc, reqId, "top_k", 2, 0, ByRef v, ByRef i) = 1 Then
    If Double(i) = v Then
      words = ChatAppendWord(ByRef a, words, "top_k", ChatLongStr(ByRef a, i))
    End If
  End If
  ' min_p
  If ChatSampEffVal(reqDoc, reqId, "min_p", 3, 0, ByRef v, ByRef i) = 1 Then
    words = ChatAppendWord(ByRef a, words, "min_p", ChatFmtDouble(ByRef a, v))
  End If
  ' the penalties: repetition != 1, frequency != 0, presence != 0
  Dim rpOn As Integer = 0
  Dim pfOn As Integer = 0
  Dim ppOn As Integer = 0
  If ChatSampEffVal(reqDoc, reqId, "repetition_penalty", 6, greedy, ByRef v, ByRef i) = 1 Then
    If v <> 1.0 Then
      rpOn = 1
      words = ChatAppendWord(ByRef a, words, "penalty_repeat", ChatFmtDouble(ByRef a, v))
    End If
  End If
  If ChatSampEffVal(reqDoc, reqId, "frequency_penalty", 5, greedy, ByRef v, ByRef i) = 1 Then
    If v <> 0.0 Then
      pfOn = 1
      words = ChatAppendWord(ByRef a, words, "penalty_freq", ChatFmtDouble(ByRef a, v))
    End If
  End If
  If ChatSampEffVal(reqDoc, reqId, "presence_penalty", 4, greedy, ByRef v, ByRef i) = 1 Then
    If v <> 0.0 Then
      ppOn = 1
      words = ChatAppendWord(ByRef a, words, "penalty_present", ChatFmtDouble(ByRef a, v))
    End If
  End If
  ' the penalty window: the effective value, else llama.cpp's default (64)
  If (rpOn = 1) Or (pfOn = 1) Or (ppOn = 1) Then
    If ChatSampEffVal(reqDoc, reqId, "penalty_last_n", 7, greedy, ByRef v, ByRef i) = 1 Then
      words = ChatAppendWord(ByRef a, words, "penalty_last_n", ChatLongStr(ByRef a, i))
    Else
      words = ChatAppendWord(ByRef a, words, "penalty_last_n", "64")
    End If
  End If
  ' seed: a whole number
  If ChatSampEffVal(reqDoc, reqId, "seed", 8, 0, ByRef v, ByRef i) = 1 Then
    If Double(i) = v Then
      words = ChatAppendWord(ByRef a, words, "seed", ChatLongStr(ByRef a, i))
    End If
  End If
  Return words
End Function

' =============================================================================
' The engine callback: T-id accumulation + the DONE/ERR facts
' =============================================================================

Private Function ChatTokCb(kind As Integer, data As Pointer, dataLen As Long) As Integer
  If kind = ENG_EV_TOKEN Then
    ' "T <id>"
    Dim pos As Long = 2
    Dim id As Long = ChatNumAt(data, ByRef pos)
    If id >= 0 Then
      If g_stMode = 1 Then
        ' a streaming request: the id rides a ring the pump thread drains
        SpinLockAcquire(ByRef g_stLock)
        If g_stIdsN >= g_stIdsCap Then
          Dim newCap As Long = g_stIdsCap
          If newCap < 1024 Then
            newCap = 1024
          End If
          newCap = newCap * Long(2)
          Dim nb As Pointer = Malloc(newCap * Long(8))
          If IsNull(nb) Then
            SpinLockRelease(ByRef g_stLock)
            Return 0
          End If
          Dim gi As Long = 0
          While gi < g_stIdsN Do
            PtrWrite(PtrAdd(nb, gi * Long(8)), Long, PtrRead(PtrAdd(g_stIds, gi * Long(8)), Long))
            gi = gi + 1
          End While
          If Not IsNull(g_stIds) Then
            Free(g_stIds)
          End If
          g_stIds = nb
          g_stIdsCap = newCap
        End If
        PtrWrite(PtrAdd(g_stIds, g_stIdsN * Long(8)), Long, id)
        g_stIdsN = g_stIdsN + 1
        SpinLockRelease(ByRef g_stLock)
        ' M3: the pass's seg accumulator and the request's token count
        ' (python's n): every id the engine picks rides both, so a fire's
        ' continuation carries exactly what this pass generated. The
        ' callback owns these arrays for the pass's lifetime (the request
        ' thread reads them only after the pass ended).
        If g_stPassN >= g_stPassCap Then
          Dim newPC As Long = g_stPassCap
          If newPC < 1024 Then
            newPC = 1024
          End If
          newPC = newPC * Long(2)
          Dim npb As Pointer = Malloc(newPC * Long(8))
          If IsNull(npb) Then
            Return 0
          End If
          Dim pi2 As Long = 0
          While pi2 < g_stPassN Do
            PtrWrite(PtrAdd(npb, pi2 * Long(8)), Long, PtrRead(PtrAdd(g_stPassIds, pi2 * Long(8)), Long))
            pi2 = pi2 + 1
          End While
          If Not IsNull(g_stPassIds) Then
            Free(g_stPassIds)
          End If
          g_stPassIds = npb
          g_stPassCap = newPC
        End If
        PtrWrite(PtrAdd(g_stPassIds, g_stPassN * Long(8)), Long, id)
        g_stPassN = g_stPassN + 1
        g_stGenN = g_stGenN + 1
      Else
        ' grow the id buffer (pre-grow: no failure mid-append)
        If g_tokN >= g_tokCap Then
          Dim newCap2 As Long = g_tokCap
          If newCap2 < 1024 Then
            newCap2 = 1024
          End If
          newCap2 = newCap2 * Long(2)
          Dim nb2 As Pointer = Malloc(newCap2 * Long(8))
          If IsNull(nb2) Then
            Return 0
          End If
          If g_tokN > 0 Then
            Dim gi2 As Long = 0
            While gi2 < g_tokN Do
              PtrWrite(PtrAdd(nb2, gi2 * Long(8)), Long, PtrRead(PtrAdd(g_tokIds, gi2 * Long(8)), Long))
              gi2 = gi2 + 1
            End While
          End If
          If Not IsNull(g_tokIds) Then
            Free(g_tokIds)
          End If
          g_tokIds = nb2
          g_tokCap = newCap2
        End If
        PtrWrite(PtrAdd(g_tokIds, g_tokN * Long(8)), Long, id)
        g_tokN = g_tokN + 1
      End If
    End If
  Else
    If kind = ENG_EV_DONE Then
      ' "DONE <generated> <prompt_tokens> <prompt_ms> <decode_ms> <finish> ..."
      Dim dpos As Long = 0
      Dim w As Pointer
      w = ChatWordAt(data, dataLen, ByRef dpos)   ' DONE
      If Not IsNull(w) Then
        Free(w)
      End If
      w = ChatWordAt(data, dataLen, ByRef dpos)   ' generated
      If Not IsNull(w) Then
        g_doneGen = ChatParseWordNum(w)
        Free(w)
      End If
      w = ChatWordAt(data, dataLen, ByRef dpos)   ' prompt_tokens
      If Not IsNull(w) Then
        g_donePromptTokens = ChatParseWordNum(w)
        Free(w)
      End If
      w = ChatWordAt(data, dataLen, ByRef dpos)   ' prompt_ms
      If Not IsNull(w) Then
        Free(w)
      End If
      w = ChatWordAt(data, dataLen, ByRef dpos)   ' decode_ms
      If Not IsNull(w) Then
        Free(w)
      End If
      w = ChatWordAt(data, dataLen, ByRef dpos)   ' finish
      If Not IsNull(w) Then
        If Not IsNull(g_doneFinish) Then
          Free(g_doneFinish)
        End If
        g_doneFinish = w
      End If
    Else
      If kind = ENG_EV_ERR Then
        ' the whole line; keep the text after "ERR "
        Dim off As Long = 4
        If off > dataLen Then
          off = dataLen
        End If
        While (off < dataLen) And (data(off) = 32) Do
          off = off + 1
        End While
        Dim n As Long = dataLen - off
        If Not IsNull(g_errText) Then
          Free(g_errText)
        End If
        g_errText = Malloc(n + 1)
        If Not IsNull(g_errText) Then
          Dim ei As Long = 0
          While ei < n Do
            g_errText(ei) = data(off + ei)
            ei = ei + 1
          End While
          g_errText(n) = 0
        End If
      End If
    End If
  End If
  Return 0
End Function

Private Function ChatParseWordNum(w As Pointer) As Long
  Dim pos As Long = 0
  Return ChatNumAt(w, ByRef pos)
End Function

' =============================================================================
' Detokenize the answer: ids -> the reply text (marks for the controls)
' =============================================================================

' The reply buffer grows BEFORE each push (a token emits at most 2048 token
' bytes + a held U+FFFD), so a push never fails mid-token: the detok
' stream's held-byte state stays consistent.
Private Function ChatDetokIds(a As Arena, ids As Pointer, count As Long) As Pointer
  If count <= 0 Then
    Return 0
  End If
  Dim cap As Long = 1048576
  Dim buf As Pointer = Malloc(cap)
  If IsNull(buf) Then
    Return 0
  End If
  Dim pos As Integer = 0
  TkDetokReset()
  Dim i As Long = 0
  While i < count Do
    Dim need As Long = Long(pos) + 2100
    If need > cap Then
      Dim newCap As Long = cap
      While newCap < need Do
        newCap = newCap * Long(2)
      End While
      If newCap > 268435456 Then
        Free(buf)
        Return 0
      End If
      Dim nb As Pointer = Malloc(newCap)
      If IsNull(nb) Then
        Free(buf)
        Return 0
      End If
      Dim j As Integer = 0
      While j < pos Do
        nb(j) = buf(j)
        j = j + 1
      End While
      Free(buf)
      buf = nb
      cap = newCap
    End If
    Dim id As Long = PtrRead(PtrAdd(ids, i * Long(8)), Long)
    If TkDetokPush(id, buf, ByRef pos, Integer(cap)) <> 0 Then
      Free(buf)
      Return 0
    End If
    i = i + 1
  End While
  TkDetokFinal(buf, ByRef pos, Integer(cap))
  buf(pos) = 0
  Return buf
End Function

' The reasoning-token count of a batch reply: the same per-id pass the stream
' driver runs live (Python: thinking_n += parser.state == "reasoning" before
' each token's feed). The stream parser is idle in batch mode, so it is
' borrowed here; its destroy also tears the shared arena down, so the caller
' re-resets the single pass before parsing for real.
Private Function ChatCountThink(ids As Pointer, count As Long, thinking As Integer,
                                norm As ReqNorm) As Long
  If CQ4StreamReset(thinking, norm.doc, norm.toolsId) <> CQ4_OK Then
    Return 0
  End If
  Dim n As Long = 0
  Dim tbuf(2100) As Byte
  TkDetokReset()
  Dim i As Long = 0
  While i < count Do
    Dim id As Long = PtrRead(PtrAdd(ids, i * Long(8)), Long)
    If TkIsStopId(id) Then
      Break                       ' Python: the stop token is not fed nor counted
    End If
    If CQ4StreamInReasoning() = 1 Then
      n = n + 1
    End If
    Dim pos As Integer = 0
    If TkDetokPush(id, AddressOf(tbuf(0)), ByRef pos, 2100) = 0 Then
      If CQ4StreamFeed(AddressOf(tbuf(0)), pos, 0) <> CQ4_OK Then
        Break
      End If
    End If
    i = i + 1
  End While
  CQ4StreamDestroy()
  Return n
End Function

' =============================================================================
' Tool call arguments: the parsed values as Python's json.dumps text
' =============================================================================

' One argument value as json.dumps text (the parser's kinds are JsonKind).
Private Function ChatArgValueJson(ByRef a As Arena, i As Integer, j As Integer) As Pointer
  Dim kind As Integer = CQ4ParseCallArgKind(i, j)
  If kind = 5 Then
    ' text (declared string or an unparsable value kept as written)
    Dim w As JsonWriter = JwNew(ByRef a, 4096)
    If w.overflow Then
      Return 0
    End If
    JwPutEscapedBytes(ByRef w, CQ4ParseCallArgStr(i, j), StrLen(CQ4ParseCallArgStr(i, j)))
    Return JwFinish(ByRef w)
  End If
  If kind = 1 Then
    Return "null"
  End If
  Dim doc As JsonDoc = CQ4ParseCallArgDoc(i, j)
  Dim node As Integer = CQ4ParseCallArgNode(i, j)
  If node < 0 Then
    Return "null"
  End If
  If kind = 2 Then
    If JsonAsBool(ByRef doc, node, False) Then
      Return "true"
    End If
    Return "false"
  End If
  If kind = 3 Then
    Return ChatLongStr(ByRef a, JsonAsLong(ByRef doc, node, 0))
  End If
  If kind = 4 Then
    Return ChatFmtDouble(ByRef a, JsonAsDouble(ByRef doc, node, 0.0))
  End If
  ' array/object: the parser's own DOM, serialized as written
  Return JsonStringify(ByRef a, ByRef doc, node)
End Function

' The call's arguments object: {"k": v, ...} with Python's separators.
Private Function ChatArgsJson(ByRef a As Arena, i As Integer) As Pointer
  Dim n As Integer = CQ4ParseCallArgCount(i)
  Dim w As JsonWriter = JwNew(ByRef a, 8192)
  If w.overflow Then
    Return 0
  End If
  JwPutStr(ByRef w, "{")
  Dim j As Integer = 0
  While j < n Do
    If j > 0 Then
      JwPutStr(ByRef w, ", ")
    End If
    JwPutEscapedBytes(ByRef w, CQ4ParseCallArgKey(i, j), StrLen(CQ4ParseCallArgKey(i, j)))
    JwPutStr(ByRef w, ": ")
    Dim valJson As Pointer = ChatArgValueJson(ByRef a, i, j)
    If IsNull(valJson) Then
      valJson = "null"
    End If
    JwPutStr(ByRef w, valJson)
    j = j + 1
  End While
  JwPutStr(ByRef w, "}")
  If w.overflow Then
    Return 0
  End If
  Return JwFinish(ByRef w)
End Function

' =============================================================================
' The response bodies
' =============================================================================

' {"error": {"type": T, "message": M}} — handler.py's shapes.
Private Function ChatErrorJson(ByRef a As Arena, errType As Pointer, message As Pointer) As Pointer
  Dim w As JsonWriter = JwNew(ByRef a, StrLen(message) + 256)
  If w.overflow Then
    Return 0
  End If
  JwPutStr(ByRef w, "{\"error\": {")
  JwPutStr(ByRef w, "\"type\": ")
  JwPutEscapedBytes(ByRef w, errType, StrLen(errType))
  JwPutStr(ByRef w, ", \"message\": ")
  JwPutEscapedBytes(ByRef w, message, StrLen(message))
  JwPutStr(ByRef w, "}}")
  If w.overflow Then
    Return 0
  End If
  Return JwFinish(ByRef w)
End Function

' =============================================================================
' The pipeline
' =============================================================================

' Fill a ChatOut error (the body arena-owned).
Private Sub ChatFail(ByRef a As Arena, ByRef out As ChatOut, status As Integer, errType As Pointer, message As Pointer)
  out.status = status
  out.contentType = "application/json"
  out.body = ChatErrorJson(ByRef a, errType, message)
  If IsNull(out.body) Then
    out.status = 500
    out.body = "{\"error\": {\"type\": \"server_error\", \"message\": \"out of memory\"}}"
  End If
  out.bodyLen = Long(StrLen(out.body))
End Sub

' The whole chat-completions request (the gate serializes it).
Public Sub ChatCompletions(ByRef a As Arena, reqDoc As JsonDoc, reqId As Integer, ByRef out As ChatOut)
  ChatInit()
  MutexLock(ByRef g_gate)
  ChatCompletionsLocked(ByRef a, reqDoc, reqId, ByRef out)
  MutexUnlock(ByRef g_gate)
End Sub

Private Sub ChatCompletionsLocked(ByRef a As Arena, reqDoc As JsonDoc, reqId As Integer, ByRef out As ChatOut)
  out.status = 200
  out.contentType = "application/json"
  out.body = 0
  out.bodyLen = 0

  ' --- reset the per-request engine state ---
  g_tokN = 0
  g_doneGen = 0
  g_donePromptTokens = 0
  If Not IsNull(g_doneFinish) Then
    Free(g_doneFinish)
    g_doneFinish = 0
  End If
  If Not IsNull(g_errText) Then
    Free(g_errText)
    g_errText = 0
  End If

  ' --- 1. normalize ---
  Dim rc As Integer = ReqNormalize(ByRef a, reqDoc, reqId)
  Dim norm As ReqNorm = ReqResult()
  If norm.errCode = REQ_ERR_RANGE Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    Return
  End If
  If rc <> REQ_OK Then
    ChatFail(ByRef a, ByRef out, 400, "invalid_request_error", norm.errMsg)
    Return
  End If

  ' --- 2. encode + render spans ---
  rc = CQ4Encode(ByRef a, norm.doc, norm.msgsId, norm.toolsId, norm.addGen,
                 norm.enableThinking, norm.reasoningEffort, norm.preserveThinking)
  If rc <> CQ4_OK Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", CQ4Err())
    Return
  End If
  Dim prompt As Pointer = 0
  rc = CQ4RenderSpans(ByRef a, ByRef prompt)
  If rc <> CQ4_OK Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", CQ4Err())
    Return
  End If
  Dim promptLen As Long = Long(StrLen(prompt))

  ' --- 3. the answer cap (service.py _prepare_text): unset means the rest
  ' of the context, and the prompt rides with clip=1 ---
  Dim maxNew As Long = norm.maxNew
  Dim clip As Integer = 0
  If maxNew <= 0 Then
    Dim ctx As Long = EngReadyCtx()
    maxNew = ctx - 8  ' CTX_SLACK
    If maxNew < 1 Then
      maxNew = 1
    End If
    clip = 1
  End If

  ' --- 4. the engine run ---
  Dim words As Pointer = ChatSamplingWords(ByRef a, reqDoc, reqId)
  Dim opts As EngGenOpts
  opts.maxNew = maxNew
  opts.samplingWords = words
  opts.clip = clip
  opts.plainStarts = 0
  opts.plainEnds = 0
  opts.plainCount = CQ4PlainCount()
  opts.cuts = 0
  opts.cutCount = CQ4CutCount()
  If opts.plainCount > 0 Then
    ' the encoder's pools are Integer arrays; hand their addresses over
    opts.plainStarts = CQ4PlainStartsPtr()
    opts.plainEnds = CQ4PlainEndsPtr()
  End If
  If opts.cutCount > 0 Then
    opts.cuts = CQ4CutsPtr()
  End If
  Dim genRc As Integer = EngGenerateEx(opts, prompt, promptLen, AddressOf(ChatTokCb))

  If genRc = ENG_GEN_FAILED Then
    ' the engine's ERR text: coded errors report the message after ": ";
    ' a REQUEST_ERRS prefix is the request's fault (400), else 500
    Dim msg As Pointer = "the engine refused the request"
    If Not IsNull(g_errText) Then
      msg = ChatErrMessage(g_errText)
    End If
    If ChatIsRequestErr(msg) Then
      ChatFail(ByRef a, ByRef out, 400, "invalid_request_error", msg)
    Else
      ChatFail(ByRef a, ByRef out, 500, "server_error", msg)
    End If
    Return
  End If
  If genRc <> ENG_GEN_DONE Then
    ' NOT_READY / BUSY / EOF: the engine is unavailable (EngineDied's wording)
    ChatFail(ByRef a, ByRef out, 503, "server_error", "the engine is unavailable; this request was not sent")
    Return
  End If

  ' --- 5. detokenize the answer ---
  Dim reply As Pointer = ChatDetokIds(a, g_tokIds, g_tokN)
  If IsNull(reply) And (g_tokN > 0) Then
    ' a token outside the vocabulary, or the buffer gave out: the engine's
    ' answer cannot be read (an engine/pack mismatch, not the request's fault)
    ChatFail(ByRef a, ByRef out, 500, "server_error", "the engine's reply could not be decoded")
    Return
  End If
  If IsNull(reply) Then
    reply = ""
  End If

  ' --- 6. parse the reply ---
  Dim thinking As Integer = 1
  If norm.enableThinking = 0 Then
    thinking = 0
  End If
  CQ4ParseReset(thinking, norm.doc, norm.toolsId)
  ' usage reasoning_tokens: the per-id count pass (Python's thinking_n). It
  ' borrows the stream parser and leaves the shared arena torn down, so the
  ' single pass is re-reset before the real parse.
  g_thinkN = ChatCountThink(g_tokIds, g_tokN, thinking, norm)
  CQ4ParseReset(thinking, norm.doc, norm.toolsId)
  rc = CQ4ParseReply(reply)
  If rc <> CQ4_OK Then
    CQ4ParseDestroy()
    ChatFail(ByRef a, ByRef out, 500, "server_error", CQ4Err())
    Return
  End If

  ' --- 7. the response ---
  Dim reasoning As Pointer = CQ4ParseReasoning()
  Dim content As Pointer = CQ4ParseContent()
  If IsNull(reasoning) Then
    reasoning = ""
  End If
  If IsNull(content) Then
    content = ""
  End If
  Dim nCalls As Integer = CQ4ParseCallCount()

  ' finish_reason (api/openai.py): tool_calls when calls completed and the
  ' engine said stop; length on the engine's length; else stop
  Dim finishWord As Pointer = "stop"
  If Not IsNull(g_doneFinish) Then
    finishWord = g_doneFinish
  End If
  Dim finish As Pointer = "stop"
  If (nCalls > 0) And StrEq(finishWord, "stop") Then
    finish = "tool_calls"
  Else
    If StrEq(finishWord, "length") Then
      finish = "length"
    End If
  End If

  If norm.stream = 1 Then
    ChatBuildSse(ByRef a, ByRef out, norm, reasoning, content, nCalls, finish, g_donePromptTokens, g_doneGen, norm.includeUsage)
  Else
    ChatBuildJson(ByRef a, ByRef out, norm, reasoning, content, nCalls, finish, g_donePromptTokens, g_doneGen)
  End If
  CQ4ParseDestroy()
End Sub

' The ERR text as Python's request_err sees it: a coded error
' ("ERR <code> k=N ...: <message>") reports the message after ": ".
Private Function ChatErrMessage(text As Pointer) As Pointer
  ' find ": "
  Dim i As Long = 0
  While text(i) <> 0 Do
    If (text(i) = 58) And (text(i + 1) = 32) Then
      Break
    End If
    i = i + 1
  End While
  If text(i) = 0 Then
    Return text
  End If
  ' coded when the head has more than one word and its first is an ERR code
  ' with integer k=v fields
  Dim headLen As Long = i
  Dim w0End As Long = 0
  While (w0End < headLen) And (text(w0End) <> 32) Do
    w0End = w0End + 1
  End While
  If w0End >= headLen Then
    Return text  ' a single word: not coded
  End If
  Dim isCoded As Integer = 0
  If ChatWordIs(text, 0, w0End, "context_overflow") Then
    isCoded = 1
  End If
  If ChatWordIs(text, 0, w0End, "context_no_room") Then
    isCoded = 1
  End If
  If ChatWordIs(text, 0, w0End, "context_kv_room") Then
    isCoded = 1
  End If
  If isCoded = 0 Then
    Return text
  End If
  ' the rest of the head must be k=N integer fields
  Dim p As Long = w0End + 1
  While p < headLen Do
    While (p < headLen) And (text(p) = 32) Do
      p = p + 1
    End While
    Dim ks As Long = p
    While (p < headLen) And (text(p) <> 32) And (text(p) <> 61) Do
      p = p + 1
    End While
    If (p >= headLen) Or (text(p) <> 61) Then
      Return text
    End If
    p = p + 1
    Dim vs As Long = p
    While (p < headLen) And (text(p) <> 32) Do
      p = p + 1
    End While
    If p <= vs Then
      Return text
    End If
    Dim vi As Long = vs
    While vi < p Do
      Dim c As Integer = Long(text(vi)) And 255
      If Not ((c >= 48) And (c <= 57)) Then
        If (vi = vs) And (c = 45) Then
          ' a leading minus
        Else
          Return text
        End If
      End If
      vi = vi + 1
    End While
  End While
  ' coded: the message is what follows ": "
  Return PtrAdd(text, i + 2)
End Function

Private Function ChatWordIs(text As Pointer, start As Long, endAt As Long, word As Pointer) As Integer
  Dim n As Long = endAt - start
  If Long(StrLen(word)) <> n Then
    Return 0
  End If
  Dim i As Long = 0
  While i < n Do
    If text(start + i) <> word(i) Then
      Return 0
    End If
    i = i + 1
  End While
  Return 1
End Function

' REQUEST_ERRS prefixes (process.py): the request's fault.
Private Function ChatIsRequestErr(msg As Pointer) As Integer
  If ChatMsgStarts(msg, "prompt (") Then
    Return 1
  End If
  If ChatMsgStarts(msg, "bad request:") Then
    Return 1
  End If
  If ChatMsgStarts(msg, "sampling ") Then
    Return 1
  End If
  If ChatMsgStarts(msg, "logit_bias:") Then
    Return 1
  End If
  If ChatMsgStarts(msg, "grammar:") Then
    Return 1
  End If
  If ChatMsgStarts(msg, "ppl:") Then
    Return 1
  End If
  If ChatMsgStarts(msg, "a token id is outside the vocabulary") Then
    Return 1
  End If
  If ChatMsgStarts(msg, "this engine was started without --vision") Then
    Return 1
  End If
  If ChatMsgStarts(msg, "the prompt cannot end in an image") Then
    Return 1
  End If
  Return 0
End Function

Private Function ChatMsgStarts(msg As Pointer, prefix As Pointer) As Integer
  Dim n As Integer = StrLen(prefix)
  Dim i As Integer = 0
  While i < n Do
    If msg(i) <> prefix(i) Then
      Return 0
    End If
    i = i + 1
  End While
  Return 1
End Function

' =============================================================================
' The non-streaming body (openai_collect's shape)
' =============================================================================

' The usage object's JSON text (shared by the finish chunk and the
' usage-only chunk): Python's key order.
Private Function ChatUsageJson(ByRef a As Arena, promptTokens As Long, completionTokens As Long) As Pointer
  Dim w As JsonWriter = JwNew(ByRef a, 512)
  If w.overflow Then
    Return 0
  End If
  JwPutStr(ByRef w, "{\"prompt_tokens\": ")
  JwPutLongRaw(ByRef w, promptTokens)
  JwPutStr(ByRef w, ", \"completion_tokens\": ")
  JwPutLongRaw(ByRef w, completionTokens)
  JwPutStr(ByRef w, ", \"total_tokens\": ")
  JwPutLongRaw(ByRef w, promptTokens + completionTokens)
  JwPutStr(ByRef w, ", \"prompt_tokens_details\": {\"cached_tokens\": 0}, \"completion_tokens_details\": {\"reasoning_tokens\": ")
  JwPutLongRaw(ByRef w, g_thinkN)
  JwPutStr(ByRef w, "}}")
  If w.overflow Then
    Return 0
  End If
  Return JwFinish(ByRef w)
End Function

Private Sub ChatBuildJson(ByRef a As Arena, ByRef out As ChatOut, norm As ReqNorm,
                          reasoning As Pointer, content As Pointer, nCalls As Integer,
                          finish As Pointer, promptTokens As Long, completionTokens As Long)
  Dim cid As Pointer = ChatRandHex(ByRef a, 9)
  ' "chatcmpl-" + 24 hex
  Dim idBuf As Pointer = ArenaAllocBytes(ByRef a, 64)
  If IsNull(idBuf) Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    Return
  End If
  Dim pre As Pointer = "chatcmpl-"
  Dim i As Integer = 0
  While i < 9 Do
    idBuf(i) = pre(i)
    i = i + 1
  End While
  Dim tail As Pointer = ChatRandHex(ByRef a, 24)
  i = 0
  While i < 24 Do
    idBuf(9 + i) = tail(i)
    i = i + 1
  End While
  idBuf(33) = 0
  Dim created As Long = ChatNow()

  ' size headroom: the reply text can grow up to 8x under escaping
  Dim need As Integer = 8192 + Integer(8 * (StrLen(content) + StrLen(reasoning))) + 512 * nCalls
  Dim w As JsonWriter = JwNew(ByRef a, need)
  If w.overflow Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    Return
  End If
  JwPutStr(ByRef w, "{\"id\": ")
  JwPutEscapedBytes(ByRef w, idBuf, 33)
  JwPutStr(ByRef w, ", \"object\": \"chat.completion\", \"created\": ")
  JwPutLongRaw(ByRef w, created)
  JwPutStr(ByRef w, ", \"model\": ")
  JwPutEscapedBytes(ByRef w, g_model, StrLen(g_model))
  JwPutStr(ByRef w, ", \"choices\": [{\"index\": 0, \"message\": {\"role\": \"assistant\", \"content\": ")
  If StrLen(content) > 0 Then
    JwPutEscapedBytes(ByRef w, content, StrLen(content))
  Else
    JwPutStr(ByRef w, "null")
  End If
  If StrLen(reasoning) > 0 Then
    JwPutStr(ByRef w, ", \"reasoning_content\": ")
    JwPutEscapedBytes(ByRef w, reasoning, StrLen(reasoning))
  End If
  If nCalls > 0 Then
    JwPutStr(ByRef w, ", \"tool_calls\": [")
    Dim ci As Integer = 0
    While ci < nCalls Do
      If ci > 0 Then
        JwPutStr(ByRef w, ", ")
      End If
      Dim callId As Pointer = ChatRandHex(ByRef a, 29)
      ' "call_" + 24 hex
      Dim cbuf As Pointer = ArenaAllocBytes(ByRef a, 64)
      Dim cpre As Pointer = "call_"
      Dim k As Integer = 0
      While k < 5 Do
        cbuf(k) = cpre(k)
        k = k + 1
      End While
      k = 0
      While k < 24 Do
        cbuf(5 + k) = callId(k)
        k = k + 1
      End While
      cbuf(29) = 0
      Dim name As Pointer = CQ4ParseCallName(ci)
      If IsNull(name) Then
        name = ""
      End If
      Dim argsJson As Pointer = ChatArgsJson(ByRef a, ci)
      If IsNull(argsJson) Then
        argsJson = "{}"
      End If
      JwPutStr(ByRef w, "{\"id\": ")
      JwPutEscapedBytes(ByRef w, cbuf, 29)
      JwPutStr(ByRef w, ", \"type\": \"function\", \"function\": {\"name\": ")
      JwPutEscapedBytes(ByRef w, name, StrLen(name))
      JwPutStr(ByRef w, ", \"arguments\": ")
      JwPutEscapedBytes(ByRef w, argsJson, StrLen(argsJson))
      JwPutStr(ByRef w, "}}")
      ci = ci + 1
    End While
    JwPutStr(ByRef w, "]")
  End If
  JwPutStr(ByRef w, "}, \"finish_reason\": ")
  JwPutEscapedBytes(ByRef w, finish, StrLen(finish))
  JwPutStr(ByRef w, "}], \"usage\": ")
  Dim usageJson As Pointer = ChatUsageJson(ByRef a, promptTokens, completionTokens)
  If IsNull(usageJson) Then
    JwPutStr(ByRef w, "{}")
  Else
    JwPutStr(ByRef w, usageJson)
  End If
  JwPutStr(ByRef w, "}")
  If w.overflow Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    Return
  End If
  out.status = 200
  out.contentType = "application/json"
  out.body = JwFinish(ByRef w)
  out.bodyLen = Long(StrLen(out.body))
End Sub

' =============================================================================
' The streaming body (openai_chunks' sequence, final-parse emission)
' =============================================================================

' One chunk envelope around a delta: the id/object/created/model prefix +
' the choices array holding the one choice. Returns the writer (the caller
' finishes the choice and the envelope).
Private Sub ChatChunkStart(ByRef w As JsonWriter, idBuf As Pointer, created As Long)
  JwPutStr(ByRef w, "{\"id\": ")
  JwPutEscapedBytes(ByRef w, idBuf, 33)
  JwPutStr(ByRef w, ", \"object\": \"chat.completion.chunk\", \"created\": ")
  JwPutLongRaw(ByRef w, created)
  JwPutStr(ByRef w, ", \"model\": ")
  JwPutEscapedBytes(ByRef w, g_model, StrLen(g_model))
  JwPutStr(ByRef w, ", \"choices\": [{\"index\": 0, \"delta\": ")
End Sub

Private Sub ChatBuildSse(ByRef a As Arena, ByRef out As ChatOut, norm As ReqNorm,
                         reasoning As Pointer, content As Pointer, nCalls As Integer,
                         finish As Pointer, promptTokens As Long, completionTokens As Long,
                         includeUsage As Integer)
  Dim idBuf As Pointer = ArenaAllocBytes(ByRef a, 64)
  If IsNull(idBuf) Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    Return
  End If
  Dim pre As Pointer = "chatcmpl-"
  Dim i As Integer = 0
  While i < 9 Do
    idBuf(i) = pre(i)
    i = i + 1
  End While
  Dim tail As Pointer = ChatRandHex(ByRef a, 24)
  i = 0
  While i < 24 Do
    idBuf(9 + i) = tail(i)
    i = i + 1
  End While
  idBuf(33) = 0
  Dim created As Long = ChatNow()

  ' size headroom: the reply text can grow up to 8x under escaping, and
  ' every chunk re-carries the envelope (~200 bytes)
  Dim need As Integer = 16384 + Integer(8 * (StrLen(content) + StrLen(reasoning))) + 1024 * (nCalls + 4)
  Dim w As JsonWriter = JwNew(ByRef a, need)
  If w.overflow Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    Return
  End If

  ' 1. the opening chunk: the assistant role, an empty content
  JwPutStr(ByRef w, "data: ")
  ChatChunkStart(ByRef w, idBuf, created)
  JwPutStr(ByRef w, "{\"role\": \"assistant\", \"content\": \"\"}")
  JwPutStr(ByRef w, ", \"finish_reason\": null}]}")

  ' 2. the reasoning delta (one chunk: final-parse emission)
  If StrLen(reasoning) > 0 Then
    JwPutStr(ByRef w, "\n\ndata: ")
    ChatChunkStart(ByRef w, idBuf, created)
    JwPutStr(ByRef w, "{\"reasoning_content\": ")
    JwPutEscapedBytes(ByRef w, reasoning, StrLen(reasoning))
    JwPutStr(ByRef w, "}, \"finish_reason\": null}]}")
  End If

  ' 3. the content delta
  If StrLen(content) > 0 Then
    JwPutStr(ByRef w, "\n\ndata: ")
    ChatChunkStart(ByRef w, idBuf, created)
    JwPutStr(ByRef w, "{\"content\": ")
    JwPutEscapedBytes(ByRef w, content, StrLen(content))
    JwPutStr(ByRef w, "}, \"finish_reason\": null}]}")
  End If

  ' 4. one chunk per completed call (whole, not piece by piece: M2)
  Dim ci As Integer = 0
  While ci < nCalls Do
    JwPutStr(ByRef w, "\n\ndata: ")
    ChatChunkStart(ByRef w, idBuf, created)
    Dim callId As Pointer = ChatRandHex(ByRef a, 29)
    Dim cbuf As Pointer = ArenaAllocBytes(ByRef a, 64)
    Dim cpre As Pointer = "call_"
    Dim k As Integer = 0
    While k < 5 Do
      cbuf(k) = cpre(k)
      k = k + 1
    End While
    k = 0
    While k < 24 Do
      cbuf(5 + k) = callId(k)
      k = k + 1
    End While
    cbuf(29) = 0
    Dim name As Pointer = CQ4ParseCallName(ci)
    If IsNull(name) Then
      name = ""
    End If
    Dim argsJson As Pointer = ChatArgsJson(ByRef a, ci)
    If IsNull(argsJson) Then
      argsJson = "{}"
    End If
    JwPutStr(ByRef w, "{\"tool_calls\": [{\"index\": ")
    JwPutLongRaw(ByRef w, Long(ci))
    JwPutStr(ByRef w, ", \"id\": ")
    JwPutEscapedBytes(ByRef w, cbuf, 29)
    JwPutStr(ByRef w, ", \"type\": \"function\", \"function\": {\"name\": ")
    JwPutEscapedBytes(ByRef w, name, StrLen(name))
    JwPutStr(ByRef w, ", \"arguments\": ")
    JwPutEscapedBytes(ByRef w, argsJson, StrLen(argsJson))
    JwPutStr(ByRef w, "}}]}, \"finish_reason\": null}]}")
    ci = ci + 1
  End While

  ' 5. the finish chunk: the empty delta, the reason, the usage
  JwPutStr(ByRef w, "\n\ndata: ")
  ChatChunkStart(ByRef w, idBuf, created)
  JwPutStr(ByRef w, "{}, \"finish_reason\": ")
  JwPutEscapedBytes(ByRef w, finish, StrLen(finish))
  JwPutStr(ByRef w, "}]")
  If includeUsage = 1 Then
    JwPutStr(ByRef w, ", \"usage\": null}")
  Else
    JwPutStr(ByRef w, ", \"usage\": ")
    Dim usageJson As Pointer = ChatUsageJson(ByRef a, promptTokens, completionTokens)
    If IsNull(usageJson) Then
      JwPutStr(ByRef w, "{}")
    Else
      JwPutStr(ByRef w, usageJson)
    End If
    JwPutStr(ByRef w, "}")
  End If

  ' 6. OpenAI's usage-only chunk when the stream asked for it
  If includeUsage = 1 Then
    JwPutStr(ByRef w, "\n\ndata: {\"id\": ")
    JwPutEscapedBytes(ByRef w, idBuf, 33)
    JwPutStr(ByRef w, ", \"object\": \"chat.completion.chunk\", \"created\": ")
    JwPutLongRaw(ByRef w, created)
    JwPutStr(ByRef w, ", \"model\": ")
    JwPutEscapedBytes(ByRef w, g_model, StrLen(g_model))
    JwPutStr(ByRef w, ", \"choices\": [], \"usage\": ")
    Dim usage2 As Pointer = ChatUsageJson(ByRef a, promptTokens, completionTokens)
    If IsNull(usage2) Then
      JwPutStr(ByRef w, "{}")
    Else
      JwPutStr(ByRef w, usage2)
    End If
    JwPutStr(ByRef w, "}")
  End If

  ' 7. the terminator
  JwPutStr(ByRef w, "\n\ndata: [DONE]\n\n")
  If w.overflow Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    Return
  End If
  out.status = 200
  out.contentType = "text/event-stream"
  out.body = JwFinish(ByRef w)
  out.bodyLen = Long(StrLen(out.body))
End Sub

' =============================================================================
' M2d: the incremental streaming driver
' =============================================================================
'
' The SSE stream written as the reply arrives: the engine's T ids ride a ring
' the reader thread fills and the pump drains; each drain detokenizes
' (TkDetokPush — marks for the controls, held split characters), feeds the
' incremental parser (CQ4StreamFeed), and serializes the events into whole
' SSE payloads ("data: <chunk>\n\n") the HTTP layer frames as chunks. The
' payloads are the openai_chunks shapes: the role chunk first (queued by
' ChatStreamBegin), one delta chunk per reasoning/content event, one chunk
' per completed call (whole — the stream_tools=False shape), the finish
' chunk with the usage, the usage-only chunk when the stream asked for it,
' and [DONE].
'
' The gate (g_gate) serializes the request: ChatStreamBegin locks it and
' ChatStreamEnd unlocks; no other chat request runs between. The pump
' callback runs on the waiting thread (EngGenerateExPump's tick); the reply
' callback on the engine reader thread — the ring's SpinLock is the only
' shared state.


Public Function ChatStreamEventCount() As Integer
  Return Integer(g_stEvN)
End Function

Public Sub ChatStreamEvent(i As Integer, ByRef data As Pointer, ByRef dataLen As Long)
  data = 0
  dataLen = 0
  If (i < 0) Or (Long(i) >= g_stEvN) Then
    Return
  End If
  data = PtrRead(PtrAdd(g_stEvPtr, Long(i) * Long(SizeOf(Pointer))), Pointer)
  dataLen = PtrRead(PtrAdd(g_stEvLen, Long(i) * Long(SizeOf(Long))), Long)
End Sub

' --- small payload helpers ---

Private Function ChatScratch(need As Long) As Pointer
  If need <= g_stScratchCap Then
    Return g_stScratch
  End If
  Dim newCap As Long = g_stScratchCap
  If newCap < 4096 Then
    newCap = 4096
  End If
  While newCap < need Do
    newCap = newCap * Long(2)
  End While
  Dim nb As Pointer = Malloc(newCap)
  If IsNull(nb) Then
    Return 0
  End If
  Dim i As Long = 0
  While i < g_stScratchCap Do
    nb(i) = g_stScratch(i)
    i = i + 1
  End While
  If Not IsNull(g_stScratch) Then
    Free(g_stScratch)
  End If
  g_stScratch = nb
  g_stScratchCap = newCap
  Return nb
End Function

Private Function ChatPutStr(dst As Pointer, pos As Long, s As Pointer) As Long
  Dim i As Long = 0
  While s(i) <> 0 Do
    dst(pos + i) = s(i)
    i = i + 1
  End While
  Return pos + i
End Function

Private Function ChatCopy(dst As Pointer, pos As Long, src As Pointer, n As Long) As Long
  Dim i As Long = 0
  While i < n Do
    dst(pos + i) = src(i)
    i = i + 1
  End While
  Return pos + n
End Function

Private Function ChatPutNum(dst As Pointer, pos As Long, v As Long) As Long
  If v <= 0 Then
    dst(pos) = 48
    Return pos + 1
  End If
  Dim rev(24) As Byte
  Dim count As Integer = 0
  Dim w As Long = v
  While w > 0 Do
    rev(count) = Byte(48 + Integer(w Mod 10))
    count = count + 1
    w = w / 10
  End While
  Dim i As Integer = 0
  While i < count Do
    dst(pos + Long(i)) = rev(count - 1 - i)
    i = i + 1
  End While
  Return pos + Long(count)
End Function

' The JSON string-body escape of src into dst at pos (JwPutEscapedBytes'
' mapping minus the quotes: the server's json.dumps(ensure_ascii=False)).
Private Function ChatEscPos(dst As Pointer, pos As Long, src As Pointer, n As Integer) As Long
  Dim i As Integer = 0
  While i < n Do
    Dim c As Integer = Long(src(i)) And 255
    Dim esc As Integer = 0
    Dim e1 As Integer = 0
    If (c = 34) Or (c = 92) Or (c = 8) Or (c = 12) Or (c = 10) Or (c = 13) Or (c = 9) Then
      esc = 1
      If c = 34 Then
        e1 = 34
      End If
      If c = 92 Then
        e1 = 92
      End If
      If c = 8 Then
        e1 = 98
      End If
      If c = 12 Then
        e1 = 102
      End If
      If c = 10 Then
        e1 = 110
      End If
      If c = 13 Then
        e1 = 114
      End If
      If c = 9 Then
        e1 = 116
      End If
    End If
    If esc = 1 Then
      dst(pos) = 92
      dst(pos + 1) = Byte(e1)
      pos = pos + 2
    Else
      If c < 32 Then
        dst(pos) = 92
        dst(pos + 1) = 117
        dst(pos + 2) = 48
        dst(pos + 3) = 48
        dst(pos + 4) = Byte(JsonHexChar(c Shr 4))
        dst(pos + 5) = Byte(JsonHexChar(c))
        pos = pos + 6
      Else
        dst(pos) = src(i)
        pos = pos + 1
      End If
    End If
    i = i + 1
  End While
  Return pos
End Function

' --- payload builders (Malloc'd, the caller drains and frees them) ---

' One delta chunk's whole SSE payload: "data: <envelope>\n\n".
Private Function ChatDeltaPayload(delta As Pointer, ByRef outLen As Long) As Pointer
  Dim dl As Long = Long(StrLen(delta))
  Dim need As Long = 128 + Long(StrLen(g_stIdBuf)) + dl + 512
  Dim s As Pointer = ChatScratch(need)
  If IsNull(s) Then
    outLen = 0
    Return 0
  End If
  Dim pos As Long = 0
  pos = ChatPutStr(s, pos, "data: {\"id\": \"")
  pos = ChatCopy(s, pos, g_stIdBuf, 33)
  pos = ChatPutStr(s, pos, "\", \"object\": \"chat.completion.chunk\", \"created\": ")
  pos = ChatPutNum(s, pos, g_stCreated)
  pos = ChatPutStr(s, pos, ", \"model\": \"")
  pos = ChatCopy(s, pos, g_model, Long(StrLen(g_model)))
  pos = ChatPutStr(s, pos, "\", \"choices\": [{\"index\": 0, \"delta\": ")
  pos = ChatCopy(s, pos, delta, dl)
  pos = ChatPutStr(s, pos, ", \"finish_reason\": null}]}\n\n")
  Dim p As Pointer = Malloc(pos + 1)
  If IsNull(p) Then
    outLen = 0
    Return 0
  End If
  Dim i As Long = 0
  While i < pos Do
    p(i) = s(i)
    i = i + 1
  End While
  p(pos) = 0
  outLen = pos
  Return p
End Function

Private Function ChatReasonDelta(text As Pointer, textLen As Integer, ByRef outLen As Long) As Pointer
  Dim dlen As Integer = JsonEscapedByteLen(text, textLen) + 32
  Dim d As Pointer = Malloc(Long(dlen) + 1)
  If IsNull(d) Then
    outLen = 0
    Return 0
  End If
  Dim pos As Long = 0
  pos = ChatPutStr(d, pos, "{\"reasoning_content\": \"")
  pos = ChatEscPos(d, pos, text, textLen)
  pos = ChatPutStr(d, pos, "\"}")
  d(pos) = 0
  Dim p As Pointer = ChatDeltaPayload(d, ByRef outLen)
  Free(d)
  Return p
End Function

Private Function ChatContentDelta(text As Pointer, textLen As Integer, ByRef outLen As Long) As Pointer
  Dim dlen As Integer = JsonEscapedByteLen(text, textLen) + 16
  Dim d As Pointer = Malloc(Long(dlen) + 1)
  If IsNull(d) Then
    outLen = 0
    Return 0
  End If
  Dim pos As Long = 0
  pos = ChatPutStr(d, pos, "{\"content\": \"")
  pos = ChatEscPos(d, pos, text, textLen)
  pos = ChatPutStr(d, pos, "\"}")
  d(pos) = 0
  Dim p As Pointer = ChatDeltaPayload(d, ByRef outLen)
  Free(d)
  Return p
End Function

' The completed call's delta: the whole call in one chunk (the
' stream_tools=False shape — the joined arguments match the server's).
Private Function ChatToolDelta(ci As Integer, ByRef outLen As Long) As Pointer
  Dim name As Pointer = CQ4ParseCallName(ci)
  If IsNull(name) Then
    name = ""
  End If
  Dim argsJson As Pointer = ChatArgsJson(ByRef g_stArena, ci)
  If IsNull(argsJson) Then
    argsJson = "{}"
  End If
  Dim callId As Pointer = ChatRandHex(ByRef g_stArena, 24)
  If IsNull(callId) Then
    callId = ""
  End If
  Dim dlen As Integer = Integer(JsonEscapedByteLen(name, StrLen(name)) + JsonEscapedByteLen(argsJson, StrLen(argsJson)) + 256 + StrLen(callId))
  Dim d As Pointer = Malloc(Long(dlen) + 1)
  If IsNull(d) Then
    outLen = 0
    Return 0
  End If
  Dim pos As Long = 0
  pos = ChatPutStr(d, pos, "{\"tool_calls\": [{\"index\": ")
  pos = ChatPutNum(d, pos, Long(g_stCallSeq))
  pos = ChatPutStr(d, pos, ", \"id\": \"call_")
  pos = ChatCopy(d, pos, callId, 24)
  pos = ChatPutStr(d, pos, "\", \"type\": \"function\", \"function\": {\"name\": \"")
  pos = ChatEscPos(d, pos, name, StrLen(name))
  ' arguments is a JSON STRING holding the arguments text — OpenAI's shape
  ' (openai.py sends json.dumps(...)). Riding the raw object text instead
  ' failed the client's schema ("Expected string | null | undefined") and
  ' killed every streamed tool-call turn.
  pos = ChatPutStr(d, pos, "\", \"arguments\": \"")
  pos = ChatEscPos(d, pos, argsJson, StrLen(argsJson))
  pos = ChatPutStr(d, pos, "\"}}]}")
  d(pos) = 0
  Dim p As Pointer = ChatDeltaPayload(d, ByRef outLen)
  Free(d)
  Return p
End Function

' The finish chunk: the empty delta, the reason, the usage.
Private Function ChatFinishPayload(finishWord As Pointer, promptTokens As Long, completionTokens As Long, ByRef outLen As Long) As Pointer
  Dim need As Long = 256 + StrLen(finishWord)
  Dim usageJson As Pointer = 0
  If g_stIncludeUsage <> 1 Then
    usageJson = ChatUsageJson(ByRef g_stArena, promptTokens, completionTokens)
    If IsNull(usageJson) Then
      usageJson = "{}"
    End If
    need = need + Long(StrLen(usageJson))
  End If
  Dim s As Pointer = ChatScratch(need)
  If IsNull(s) Then
    outLen = 0
    Return 0
  End If
  Dim pos As Long = 0
  pos = ChatPutStr(s, pos, "data: {\"id\": \"")
  pos = ChatCopy(s, pos, g_stIdBuf, 33)
  pos = ChatPutStr(s, pos, "\", \"object\": \"chat.completion.chunk\", \"created\": ")
  pos = ChatPutNum(s, pos, g_stCreated)
  pos = ChatPutStr(s, pos, ", \"model\": \"")
  pos = ChatCopy(s, pos, g_model, Long(StrLen(g_model)))
  pos = ChatPutStr(s, pos, "\", \"choices\": [{\"index\": 0, \"delta\": {}, \"finish_reason\": \"")
  pos = ChatEscPos(s, pos, finishWord, StrLen(finishWord))
  ' The choice closes here: openai.py puts the usage on the chunk's top
  ' level (null when include_usage rides its own chunk), not inside it
  pos = ChatPutStr(s, pos, "\"}]")
  If g_stIncludeUsage = 1 Then
    pos = ChatPutStr(s, pos, ", \"usage\": null")
  Else
    pos = ChatPutStr(s, pos, ", \"usage\": ")
    pos = ChatCopy(s, pos, usageJson, Long(StrLen(usageJson)))
  End If
  pos = ChatPutStr(s, pos, "}\n\n")
  Dim p As Pointer = Malloc(pos + 1)
  If IsNull(p) Then
    outLen = 0
    Return 0
  End If
  Dim i As Long = 0
  While i < pos Do
    p(i) = s(i)
    i = i + 1
  End While
  p(pos) = 0
  outLen = pos
  Return p
End Function

' The usage-only chunk (include_usage): the counts in a chunk of their own.
Private Function ChatUsageChunkPayload(promptTokens As Long, completionTokens As Long, ByRef outLen As Long) As Pointer
  Dim usageJson As Pointer = ChatUsageJson(ByRef g_stArena, promptTokens, completionTokens)
  If IsNull(usageJson) Then
    usageJson = "{}"
  End If
  Dim need As Long = 128 + Long(StrLen(g_stIdBuf)) + Long(StrLen(usageJson))
  Dim s As Pointer = ChatScratch(need)
  If IsNull(s) Then
    outLen = 0
    Return 0
  End If
  Dim pos As Long = 0
  pos = ChatPutStr(s, pos, "data: {\"id\": \"")
  pos = ChatCopy(s, pos, g_stIdBuf, 33)
  pos = ChatPutStr(s, pos, "\", \"object\": \"chat.completion.chunk\", \"created\": ")
  pos = ChatPutNum(s, pos, g_stCreated)
  pos = ChatPutStr(s, pos, ", \"model\": \"")
  pos = ChatCopy(s, pos, g_model, Long(StrLen(g_model)))
  pos = ChatPutStr(s, pos, "\", \"choices\": [], \"usage\": ")
  pos = ChatCopy(s, pos, usageJson, Long(StrLen(usageJson)))
  pos = ChatPutStr(s, pos, "}\n\n")
  Dim p As Pointer = Malloc(pos + 1)
  If IsNull(p) Then
    outLen = 0
    Return 0
  End If
  Dim i As Long = 0
  While i < pos Do
    p(i) = s(i)
    i = i + 1
  End While
  p(pos) = 0
  outLen = pos
  Return p
End Function

Private Sub ChatEvPush(p As Pointer, n As Long)
  If IsNull(p) Then
    Return
  End If

  If g_stEvN >= g_stEvCap Then
    Dim newCap As Long = g_stEvCap
    If newCap < 64 Then
      newCap = 64
    End If
    While newCap < (g_stEvN + 1) Do
      newCap = newCap * Long(2)
    End While
    Dim np As Pointer = Malloc(newCap * Long(SizeOf(Pointer)))
    Dim nl As Pointer = Malloc(newCap * Long(SizeOf(Long)))
    If IsNull(np) Or IsNull(nl) Then
      If Not IsNull(np) Then
        Free(np)
      End If
      If Not IsNull(nl) Then
        Free(nl)
      End If
      Return
    End If
    Dim i As Long = 0
    While i < g_stEvN Do
      PtrWrite(PtrAdd(np, i * Long(SizeOf(Pointer))), Pointer, PtrRead(PtrAdd(g_stEvPtr, i * Long(SizeOf(Pointer))), Pointer))
      PtrWrite(PtrAdd(nl, i * Long(SizeOf(Long))), Long, PtrRead(PtrAdd(g_stEvLen, i * Long(SizeOf(Long))), Long))
      i = i + 1
    End While
    If Not IsNull(g_stEvPtr) Then
      Free(g_stEvPtr)
    End If
    If Not IsNull(g_stEvLen) Then
      Free(g_stEvLen)
    End If
    g_stEvPtr = np
    g_stEvLen = nl
    g_stEvCap = newCap
  End If
  PtrWrite(PtrAdd(g_stEvPtr, g_stEvN * Long(SizeOf(Pointer))), Pointer, p)
  PtrWrite(PtrAdd(g_stEvLen, g_stEvN * Long(SizeOf(Long))), Long, n)
  g_stEvN = g_stEvN + 1
End Sub

Public Sub ChatStreamDrain()
  Dim i As Long = 0
  While i < g_stEvN Do
    Dim p As Pointer = PtrRead(PtrAdd(g_stEvPtr, i * Long(SizeOf(Pointer))), Pointer)
    If Not IsNull(p) Then
      Free(p)
    End If
    i = i + 1
  End While
  g_stEvN = 0
End Sub

' --- the lifecycle ---

Private Sub ChatStreamFreeBufs()
  If Not IsNull(g_stIds) Then
    Free(g_stIds)
  End If
  If Not IsNull(g_stTextBuf) Then
    Free(g_stTextBuf)
  End If
  If Not IsNull(g_stFeedBuf) Then
    Free(g_stFeedBuf)
  End If
  If Not IsNull(g_thinkRgs) Then
    Free(g_thinkRgs)
  End If
  If Not IsNull(g_stPassIds) Then
    Free(g_stPassIds)
  End If
  If Not IsNull(g_stReplyIds) Then
    Free(g_stReplyIds)
  End If
  If Not IsNull(g_stIdBuf) Then
    Free(g_stIdBuf)
  End If
  ChatStreamDrain()
  g_stIds = 0
  g_stIdsCap = 0
  g_stIdsN = 0
  g_stIdsHead = 0
  g_stTextBuf = 0
  g_stTextLen = 0
  g_stTextCap = 0
  g_stFeedBuf = 0
  g_stFeedLen = 0
  g_stFeedCap = 0
  g_thinkRgs = 0
  g_thinkRgCap = 0
  g_thinkRgN = 0
  g_stPassIds = 0
  g_stPassCap = 0
  g_stPassN = 0
  g_stReplyIds = 0
  g_stReplyCap = 0
  g_stReplyN = 0
  g_stIdBuf = 0
End Sub

' Tear the stream down and release the gate (Begin's counterpart). Safe to
' call after any Begin outcome. The held prompt (M3) goes back to the
' engine: a request that never frees leaks one (the engine evicts past its
' cap).
Public Sub ChatStreamEnd()
  g_stMode = 0
  If g_stHandle > 0 Then
    EngFreePrompt(g_stHandle)
    g_stHandle = 0
  End If
  CQ4StreamDestroy()
  ChatStreamFreeBufs()
  MutexUnlock(ByRef g_gate)
End Sub

' Prepare a streaming request: the gate, the normalize, the encode, the
' engine opts, the parser, the detok, the SSE identity and the role chunk.
' Returns 0 when the caller may open the stream; otherwise `out` carries the
' JSON error body (and the gate is released again).
Public Function ChatStreamBegin(ByRef a As Arena, reqDoc As JsonDoc, reqId As Integer, ByRef out As ChatOut) As Integer
  ChatInit()
  MutexLock(ByRef g_gate)
  out.status = 200
  out.contentType = "application/json"
  out.body = 0
  out.bodyLen = 0
  g_stArena = a

  ' --- reset the per-request engine state (the batch path's) ---
  g_tokN = 0
  g_thinkN = 0
  g_doneGen = 0
  g_donePromptTokens = 0
  If Not IsNull(g_doneFinish) Then
    Free(g_doneFinish)
    g_doneFinish = 0
  End If
  If Not IsNull(g_errText) Then
    Free(g_errText)
    g_errText = 0
  End If

  ' --- the stream state ---
  g_stMode = 1
  g_stIdsCap = 1024
  g_stIds = Malloc(g_stIdsCap * Long(8))
  If IsNull(g_stIds) Then
    g_stIdsCap = 0
  End If
  g_stIdsN = 0
  g_stIdsHead = 0
  g_stTextCap = 65536
  g_stTextBuf = Malloc(g_stTextCap)
  g_stTextLen = 0
  g_stFeedCap = 65536
  g_stFeedBuf = Malloc(g_stFeedCap)
  g_stFeedLen = 0
  g_stEvN = 0
  g_stCallSeq = 0
  If IsNull(g_stIds) Or IsNull(g_stTextBuf) Or IsNull(g_stFeedBuf) Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    ChatStreamEnd()
    Return -1
  End If
  TkDetokReset()

  ' --- the guard state: fresh per request (the knobs survive; main.vb
  ' set them once at startup) ---
  g_grRunId = -1
  g_grRunN = 0
  g_grFences = 0
  g_grCarryN = 0
  g_grFired = 0
  g_grThought = 0
  g_grBudget = 0
  g_grReason(0) = 0
  g_lpCount = 0
  ' --- the M3 wrap state ---
  g_stHandle = 0
  g_stGenN = 0
  g_stPassN = 0
  g_stReplyN = 0
  g_stWrapping = 0
  g_stWrapWasBudget = 0
  g_stWrapsDone = 0
  g_stEndedOnFire = 0
  g_grPassStopped = 0
  g_stPassWasThinking = 0

  ' --- 1. normalize ---
  Dim rc As Integer = ReqNormalize(ByRef a, reqDoc, reqId)
  Dim norm As ReqNorm = ReqResult()
  If norm.errCode = REQ_ERR_RANGE Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    ChatStreamEnd()
    Return -1
  End If
  If rc <> REQ_OK Then
    ChatFail(ByRef a, ByRef out, 400, "invalid_request_error", norm.errMsg)
    ChatStreamEnd()
    Return -1
  End If

  ' --- 2. encode + render spans ---
  rc = CQ4Encode(ByRef a, norm.doc, norm.msgsId, norm.toolsId, norm.addGen,
                 norm.enableThinking, norm.reasoningEffort, norm.preserveThinking)
  If rc <> CQ4_OK Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", CQ4Err())
    ChatStreamEnd()
    Return -1
  End If
  Dim prompt As Pointer = 0
  rc = CQ4RenderSpans(ByRef a, ByRef prompt)
  If rc <> CQ4_OK Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", CQ4Err())
    ChatStreamEnd()
    Return -1
  End If
  g_stPrompt = prompt
  g_stPromptLen = Long(StrLen(prompt))

  ' --- 3. the answer cap (service.py _prepare_text) ---
  Dim maxNew As Long = norm.maxNew
  Dim clip As Integer = 0
  If maxNew <= 0 Then
    Dim ctxL As Long = EngReadyCtx()
    maxNew = ctxL - 8  ' CTX_SLACK
    If maxNew < 1 Then
      maxNew = 1
    End If
    clip = 1
  End If

  ' --- 4. the engine opts ---
  Dim words As Pointer = ChatSamplingWords(ByRef a, reqDoc, reqId)
  g_stOpts.maxNew = maxNew
  g_stOpts.samplingWords = words
  g_stOpts.clip = clip
  g_stOpts.plainStarts = 0
  g_stOpts.plainEnds = 0
  g_stOpts.plainCount = CQ4PlainCount()
  g_stOpts.cuts = 0
  g_stOpts.cutCount = CQ4CutCount()
  If g_stOpts.plainCount > 0 Then
    g_stOpts.plainStarts = CQ4PlainStartsPtr()
    g_stOpts.plainEnds = CQ4PlainEndsPtr()
  End If
  If g_stOpts.cutCount > 0 Then
    g_stOpts.cuts = CQ4CutsPtr()
  End If

  ' --- thinking_temperature phase sampling (python, M4b): the request's
  ' thinking block runs at its own temperature. The base words carry no
  ' think key (the answer phase's); the phase words add think_temp + the
  ' close tag's id (the engine's phase machine samples at think_temp
  ' inside the block and ends the pass on the close tag). A non-number or
  ' a negative reads as absent (python's validation refuses the request;
  ' M4b ignores the key). think_close_seq stays parked: qwen4's close tag
  ' is the single special token the id names.
  g_stPhaseThink = 0
  g_stPhaseWords = 0
  Dim ttId As Integer = JsonGet(ByRef reqDoc, reqId, "thinking_temperature")
  If ttId >= 0 Then
    Dim ttV As Double = 0.0
    Dim ttI As Long = 0
    If ChatNumOf(reqDoc, ttId, ByRef ttV, ByRef ttI) = 1 Then
      If ttV >= 0.0 Then
        Dim ccId As Long = Long(TkControlId(TK_SLOT_THINK_CLOSE))
        If ccId > 0 Then
          g_stPhaseThink = 1
          g_stPhaseWords = ChatAppendWord(ByRef a, g_stOpts.samplingWords, "think_temp", ChatFmtDouble(ByRef a, ttV))
          g_stPhaseWords = ChatAppendWord(ByRef a, g_stPhaseWords, "think_close", ChatLongStr(ByRef a, ccId))
        End If
      End If
    End If
  End If

  ' --- the reply parser + the SSE identity ---
  Dim thinking As Integer = 1
  If norm.enableThinking = 0 Then
    thinking = 0
  End If
  ' --- the thinking budget (GUARDS.md M4; python reasoning_budget +
  ' answer_budget): the request's field, the config default, the room cap ---
  If ChatResolveBudget(reqDoc, reqId, maxNew, thinking) <> 0 Then
    ChatFail(ByRef a, ByRef out, 400, "invalid_request_error", AddressOf(g_grErrBuf(0)))
    ChatStreamEnd()
    Return -1
  End If
  Dim sreset As Integer = CQ4StreamReset(thinking, norm.doc, norm.toolsId)
  If sreset <> CQ4_OK Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", CQ4Err())
    ChatStreamEnd()
    Return -1
  End If
  g_stIncludeUsage = norm.includeUsage
  g_stCreated = ChatNow()
  Dim hex24 As Pointer = ChatRandHex(ByRef a, 24)
  If IsNull(hex24) Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    ChatStreamEnd()
    Return -1
  End If
  g_stIdBuf = Malloc(34)
  If IsNull(g_stIdBuf) Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    ChatStreamEnd()
    Return -1
  End If
  Dim pre9 As Pointer = "chatcmpl-"
  Dim k As Integer = 0
  While k < 9 Do
    g_stIdBuf(k) = pre9(k)
    k = k + 1
  End While
  k = 0
  While k < 24 Do
    g_stIdBuf(9 + k) = hex24(k)
    k = k + 1
  End While
  g_stIdBuf(33) = 0

  ' --- the opening chunk: the assistant role, an empty content ---
  Dim roleDelta As Pointer = "{\"role\": \"assistant\", \"content\": \"\"}"
  Dim rl As Long = 0
  Dim rolePayload As Pointer = ChatDeltaPayload(roleDelta, ByRef rl)
  If IsNull(rolePayload) Then
    ChatFail(ByRef a, ByRef out, 500, "server_error", "out of memory")
    ChatStreamEnd()
    Return -1
  End If
  ChatEvPush(rolePayload, rl)

  g_stMark = CQ4StreamMark()
  Return 0
End Function

' The engine run with the pump: the reply callback is the batch one (its
' stream branch feeds the ring); the caller's pumpCb ticks every 20 ms.
' M3: the prompt registers as a held handle and the passes continue on it
' (PROMPT / GEN #handle+ids — the engine rebuilds the held prompt and takes
' the ids past it as the reply so far). A fired guard with room wraps
' (ChatWrapContinue) and the next pass continues the reply instead of the
' stream ending. Without a handle (registration failed — the engine's log
' carries the reason): the single-shot GENT path, the guards firing as the
' M1 circuit close.
Public Function ChatStreamRun(pumpCb As FuncPtr(arg As Pointer) As Integer, pumpArg As Pointer) As Integer
  Dim n0 As Long = 0
  Dim h As Long = EngRegisterPrompt(g_stOpts, g_stPrompt, g_stPromptLen, ByRef n0)
  If h > 0 Then
    ' The room the context leaves after the prompt settles the answer cap —
    ' for an explicit max_tokens alike (qwen4-fast clamps unconditionally:
    ' serve.py min(max_tokens, max_seq - prompt - margin)). An explicit cap
    ' larger than the room used to reach the engine untouched and come back
    ' context_overflow, ending the stream without a finish_reason (OpenCode
    ' retried forever); the engine's own count n0 is the truth here.
    Dim roomL As Long = EngReadyCtx() - 8 - n0
    If roomL < 1 Then
      h = 0    ' no room at all: the GENT path's own ERR surfaces it
    Else
      If roomL < g_stOpts.maxNew Then
        g_stOpts.maxNew = roomL
      End If
    End If
  End If
  If h <= 0 Then
    g_stHandle = 0
    ' the fallback is no longer silent: the registration's rc and the
    ' engine's last ERR ride an unbuffered note (the big1m lesson — a fast,
    ' dark, clean close is undebuggable from outside)
    Dim noteBuf(320) As Byte
    ChatNoteRc("prompt registration failed rc=", h, ChatStreamErr(), AddressOf(noteBuf(0)))
    ChatLogNote(AddressOf(noteBuf(0)))
    Return EngGenerateExPump(g_stOpts, g_stPrompt, g_stPromptLen, AddressOf(ChatTokCb), pumpCb, pumpArg)
  End If
  g_stHandle = h
  ' the pass loop: each pass generates into the ring; a fire with room
  ' wraps and the next GEN #handle pass continues from the held prompt
  ' plus everything written so far (python: prompt = prompt + seg + extra)
  While True Do
    ' the loop detector watches one generation segment at a time (M5): a new
    ' pass (a wrap's continuation, or the answer after a natural close) starts
    ' a fresh ring, so the previous segment's tokens never count against it
    g_lpCount = 0
    Dim io As EngIdOpts
    io.maxNew = g_stOpts.maxNew - g_stGenN
    If io.maxNew < 1 Then
      io.maxNew = 1
    End If
    ' the phase words: a pass that starts inside the thinking runs at the
    ' request's thinking temperature (python's in_thinking/phase_thinking);
    ' the answer phase takes the base words
    g_stPassWasThinking = 0
    io.samplingWords = g_stOpts.samplingWords
    If (g_stPhaseThink = 1) And (CQ4StreamInReasoning() = 1) Then
      g_stPassWasThinking = 1
      io.samplingWords = g_stPhaseWords
    End If
    io.handle = g_stHandle
    io.moreIds = g_stReplyIds
    io.moreN = g_stReplyN
    io.gprompt = 0
    Dim rc As Integer = EngGenerateIds(io, AddressOf(ChatTokCb), pumpCb, pumpArg)
    If rc <> ENG_GEN_DONE Then
      Return rc
    End If
    If g_stWrapping = 0 Then
      ' python's resumed shape: a phase pass the engine ended on the close
      ' tag (think_close stops it), the parser out of the thinking and
      ' room left — the next pass continues in the answer phase: the seg
      ' rides the cumulative reply, no extra ids, no log
      Dim resumeNow As Integer = 0
      If (g_stPassWasThinking = 1) And (g_stGenN < g_stOpts.maxNew) Then
        If (ChatStreamDrainRing() = 0) And (ChatStreamFeedRanges() = 0) Then
          If CQ4StreamInReasoning() = 0 Then
            resumeNow = 1
          End If
        End If
      End If
      If resumeNow = 1 Then
        ChatReplyAppend(g_stPassIds, g_stPassN)
        g_stPassN = 0
      Else
        Return rc
      End If
    Else
      If ChatWrapContinue() <> 0 Then
        Return rc    ' no room: python's break — the stream ends at "length"
      End If
    End If
  End While
End Function

' Append the ids at src[0..n) to the cumulative reply list (the next GEN
' #handle line's +csv).
Private Sub ChatReplyAppend(src As Pointer, n As Long)
  If (n <= 0) Or IsNull(src) Then
    Return
  End If
  If (g_stReplyN + n) > g_stReplyCap Then
    Dim newRC As Long = g_stReplyCap
    If newRC < 1024 Then
      newRC = 1024
    End If
    While newRC < (g_stReplyN + n) Do
      newRC = newRC * Long(2)
    End While
    Dim nrb As Pointer = Malloc(newRC * Long(8))
    If IsNull(nrb) Then
      Return
    End If
    Dim ri As Long = 0
    While ri < g_stReplyN Do
      PtrWrite(PtrAdd(nrb, ri * Long(8)), Long, PtrRead(PtrAdd(g_stReplyIds, ri * Long(8)), Long))
      ri = ri + 1
    End While
    If Not IsNull(g_stReplyIds) Then
      Free(g_stReplyIds)
    End If
    g_stReplyIds = nrb
    g_stReplyCap = newRC
  End If
  Dim ai As Long = 0
  While ai < n Do
    PtrWrite(PtrAdd(g_stReplyIds, (g_stReplyN + ai) * Long(8)), Long, PtrRead(PtrAdd(src, ai * Long(8)), Long))
    ai = ai + 1
  End While
  g_stReplyN = g_stReplyN + n
End Sub

' The wrap (M3): python's closing() + the extra feed + prompt += seg +
' extra. Builds this fire's extra ids — the budget's wrap-up sentence +
' close when the pack resolves the fixture's guard id and the wrap-up fits
' (python's wrap_up_fits), else the bare close; the looped fire's is always
' the bare close — feeds them through the parser (the client sees the wrap
' as the thinking's tail), rides them plus the pass's seg on the cumulative
' reply, and returns 0 when the next GEN #handle pass may run. -1: no room
' for the answer (python's break — the stream ends at "length", the extra
' ids are not written).
Private Function ChatWrapContinue() As Integer
  g_stWrapping = 0
  Dim wasBudget As Integer = g_stWrapWasBudget
  g_stWrapWasBudget = 0
  Dim closeId As Long = Long(TkControlId(TK_SLOT_THINK_CLOSE))
  Dim extraIds(31) As Long
  Dim extraN As Integer = 0
  If wasBudget = 1 Then
    If (closeId = g_wrapFixGuard) And (g_wrapFixN > 0) Then
      Dim fi As Integer = 0
      While fi < g_wrapFixN Do
        extraIds(extraN) = g_wrapFixIds(fi)
        extraN = extraN + 1
        fi = fi + 1
      End While
    End If
  End If
  ' python: the wrap-up must not cost the answer its room — a cap that
  ' does not hold it closes the thinking plainly
  If extraN > 1 Then
    Dim roomF As Long = g_stOpts.maxNew - g_stGenN - Long(extraN)
    Dim fitsF As Boolean = ChatWrapUpFits(g_stOpts.maxNew)
    If (roomF < 1) Or (Not fitsF) Then
      extraN = 0
    End If
  End If
  extraIds(extraN) = closeId
  extraN = extraN + 1
  If (g_stOpts.maxNew - g_stGenN - Long(extraN)) < 1 Then
    g_stEndedOnFire = 1
    Return -1
  End If
  ' python's log line, once the room check passed (its no-room break
  ' above logs nothing)
  If wasBudget = 1 Then
    Dim lp As Long = 0
    Dim lc1 As Pointer = "thinking budget reached ("
    lp = ChatCopy(AddressOf(g_grReason(0)), lp, lc1, Long(StrLen(lc1)))
    lp = ChatPutNum(AddressOf(g_grReason(0)), lp, g_grThought)
    Dim lc2 As Pointer = " tokens), wrapping up"
    lp = ChatCopy(AddressOf(g_grReason(0)), lp, lc2, Long(StrLen(lc2)))
    g_grReason(lp) = 0
    ChatLogLine(AddressOf(g_grReason(0)))
  Else
    ChatGuardLog(AddressOf(g_stWrapReason(0)))
  End If
  ' the extra's text through the parser: the sentence ids through the
  ' detokenizer, the close as the parser's mark bytes (the M1 shape)
  Dim fbuf(512) As Byte
  Dim flen As Integer = 0
  Dim ei As Integer = 0
  While ei < (extraN - 1) Do
    Dim p2 As Integer = flen
    If TkDetokPush(extraIds(ei), AddressOf(fbuf(0)), ByRef p2, 512) <> 0 Then
      Break
    End If
    flen = p2
    ei = ei + 1
  End While
  If flen > 0 Then
    If CQ4StreamFeed(AddressOf(fbuf(0)), flen, 0) <> CQ4_OK Then
      Return -1
    End If
  End If
  Dim mb As Pointer = TkMarkBytes(TK_SLOT_THINK_CLOSE)
  If Not IsNull(mb) Then
    If CQ4StreamFeed(mb, 4, 0) <> CQ4_OK Then
      Return -1
    End If
  End If
  ' python: prompt = prompt + seg + extra; n takes the extra ids; the next
  ' pass drains normally (the fire's pass is over)
  ChatReplyAppend(g_stPassIds, g_stPassN)
  ChatReplyAppend(AddressOf(extraIds(0)), Long(extraN))
  g_stGenN = g_stGenN + Long(extraN)
  g_stPassN = 0
  g_grPassStopped = 0
  g_stWrapsDone = g_stWrapsDone + 1
  g_stEndedOnFire = 0
  Return 0
End Function

' --- one pump tick ---

' The parser's events as whole SSE payloads in the queue.
Private Function ChatStreamSerialize() As Integer
  Dim ec As Integer = CQ4StreamEventCount()
  Dim i As Integer = 0
  While i < ec Do
    Dim kind As Integer = CQ4StreamEventKind(i)
    Dim dl As Long = 0
    If kind = 0 Then
      Dim rt As Pointer = CQ4StreamEventText(i)
      If IsNull(rt) Then
        rt = ""
      End If
      ChatEvPush(ChatReasonDelta(rt, StrLen(rt), ByRef dl), dl)
    End If
    If kind = 1 Then
      Dim ct As Pointer = CQ4StreamEventText(i)
      If IsNull(ct) Then
        ct = ""
      End If
      ChatEvPush(ChatContentDelta(ct, StrLen(ct), ByRef dl), dl)
    End If
    If kind = 2 Then
      ChatEvPush(ChatToolDelta(CQ4StreamEventCall(i), ByRef dl), dl)
      g_stCallSeq = g_stCallSeq + 1
    End If
    i = i + 1
  End While
  CQ4StreamEventsClear()
  CQ4StreamRewind(g_stMark)
  Return Integer(g_stEvN)
End Function

' Drain the ring, detokenize, feed the parser, serialize: the events to
' write. -1: the reply could not be read (a token outside the vocabulary,
' the buffer gave out, the parser failed) — the caller closes the stream.
Private Function ChatStreamDrainRing() As Integer
  g_thinkRgN = 0
  SpinLockAcquire(ByRef g_stLock)
  Dim head As Long = g_stIdsHead
  Dim total As Long = g_stIdsN
  SpinLockRelease(ByRef g_stLock)
  If total > head Then
    Dim delta As Long = total - head
    ' pre-grow: a token emits at most 2048 token bytes + a held U+FFFD
    Dim need As Long = Long(g_stTextLen) + delta * Long(2100)
    If need > g_stTextCap Then
      Dim newCap As Long = g_stTextCap
      While newCap < need Do
        newCap = newCap * Long(2)
      End While
      If newCap > 268435456 Then
        Return -1
      End If
      Dim nb As Pointer = Malloc(newCap)
      If IsNull(nb) Then
        Return -1
      End If
      Dim j As Long = 0
      While j < g_stTextLen Do
        nb(j) = g_stTextBuf(j)
        j = j + 1
      End While
      Free(g_stTextBuf)
      g_stTextBuf = nb
      g_stTextCap = newCap
    End If
    Dim fneed As Long = Long(g_stFeedLen) + delta * Long(2100)
    If fneed > g_stFeedCap Then
      Dim fnew As Long = g_stFeedCap
      While fnew < fneed Do
        fnew = fnew * Long(2)
      End While
      If fnew > 268435456 Then
        Return -1
      End If
      Dim fb As Pointer = Malloc(fnew)
      If IsNull(fb) Then
        Return -1
      End If
      Dim j2 As Long = 0
      While j2 < g_stFeedLen Do
        fb(j2) = g_stFeedBuf(j2)
        j2 = j2 + 1
      End While
      Free(g_stFeedBuf)
      g_stFeedBuf = fb
      g_stFeedCap = fnew
    End If
    Dim fail As Integer = 0
    Dim pos As Integer = Integer(g_stTextLen)
    Dim tcap As Integer = Integer(g_stTextCap)
    SpinLockAcquire(ByRef g_stLock)
    While (head < total) And (fail = 0) Do
      Dim id As Long = PtrRead(PtrAdd(g_stIds, head * Long(8)), Long)
      head = head + 1
      Dim pos0 As Integer = pos
      If Not TkIsStopId(id) Then
        ' the id's bytes get their own range: the pump feeds per id, so the
        ' reasoning count can be taken between the feeds (Python's order)
        If g_thinkRgN >= g_thinkRgCap Then
          Dim newRg As Integer = g_thinkRgCap
          If newRg < 64 Then
            newRg = 64
          End If
          newRg = newRg * 2
          Dim nrb As Pointer = Malloc(Long(newRg) * 3 * Long(8))
          If IsNull(nrb) Then
            SpinLockRelease(ByRef g_stLock)
            Return -1
          End If
          Dim ri As Long = 0
          While ri < Long(g_thinkRgN) * 3 Do
            PtrWrite(PtrAdd(nrb, ri * Long(8)), Long, PtrRead(PtrAdd(g_thinkRgs, ri * Long(8)), Long))
            ri = ri + 1
          End While
          If Not IsNull(g_thinkRgs) Then
            Free(g_thinkRgs)
          End If
          g_thinkRgs = nrb
          g_thinkRgCap = newRg
        End If
        ' the range rides (start, len, id): the guard's run counter needs
        ' the id beside its bytes (GUARDS.md M1)
        PtrWrite(PtrAdd(g_thinkRgs, Long(g_thinkRgN) * 3 * Long(8)), Long, g_stFeedLen)
        PtrWrite(PtrAdd(g_thinkRgs, (Long(g_thinkRgN) * 3 + 2) * Long(8)), Long, id)
        If TkDetokPush(id, g_stTextBuf, ByRef pos, tcap) <> 0 Then
          fail = 1
        Else
          PtrWrite(PtrAdd(g_thinkRgs, (Long(g_thinkRgN) * 3 + 1) * Long(8)), Long, Long(pos - pos0))
          g_thinkRgN = g_thinkRgN + 1
          If pos > pos0 Then
            Dim k As Integer = pos0
            While k < pos Do
              g_stFeedBuf(Long(g_stFeedLen)) = g_stTextBuf(k)
              g_stFeedLen = g_stFeedLen + 1
              k = k + 1
            End While
          End If
        End If
      End If
    End While
    g_stIdsHead = head
    SpinLockRelease(ByRef g_stLock)
    If fail = 1 Then
      Return -1
    End If
  End If
  Return 0
End Function

' Feeds each id's bytes individually, in order: Python checks the parser's
' state before feeding each token's piece (thinking_n), so the reasoning
' count is taken per id and the feeds happen between the counts. Feeding a
' tick's bytes id by id is the same parser trajectory as one combined feed
' (the cut-invariance contract); the events queue up until serialization.
' The thinking guards ride here too (GUARDS.md M1): python's per-token
' order is the run counter before the feed, the fence scan and the fire
' checks after it, all inside the same id-by-id loop.
Private Function ChatStreamFeedRanges() As Integer
  Dim i As Integer = 0
  While (i < g_thinkRgN) And (g_grPassStopped = 0) Do
    Dim st As Long = PtrRead(PtrAdd(g_thinkRgs, Long(i) * 3 * Long(8)), Long)
    Dim ln As Integer = Integer(PtrRead(PtrAdd(g_thinkRgs, (Long(i) * 3 + 1) * Long(8)), Long))
    Dim rid As Long = PtrRead(PtrAdd(g_thinkRgs, (Long(i) * 3 + 2) * Long(8)), Long)
    ' the content-aware detector watches every id, in both phases (M5)
    ChatLoopPush(rid)
    ' the state before the feed counts the token and its repeated run
    If CQ4StreamInReasoning() = 1 Then
      g_thinkN = g_thinkN + 1
      If rid = g_grRunId Then
        g_grRunN = g_grRunN + 1
      Else
        g_grRunN = 1
      End If
      g_grRunId = rid
    Else
      g_grRunN = 0
    End If
    If CQ4StreamFeed(PtrAdd(g_stFeedBuf, st), ln, 0) <> CQ4_OK Then
      g_thinkRgN = 0
      g_stFeedLen = 0
      Return -1
    End If
    ' after the feed: the fence count (a ``` may straddle pieces) and the
    ' two loop breakers — service.py's think_stagnated + thinking_loop_tokens
    Dim stagnated As Integer = 0
    Dim half As Integer = 0
    If CQ4StreamInReasoning() <> 1 Then
      g_grFences = 0
      g_grCarryN = 0
    Else
      If (g_grMaxBlocks > 0) And (ln > 0) Then
        Dim scanN As Integer = 0
        Dim ci As Integer = 0
        While ci < g_grCarryN Do
          g_grScan(scanN) = g_grCarry(ci)
          scanN = scanN + 1
          ci = ci + 1
        End While
        Dim bi As Integer = 0
        While bi < ln Do
          g_grScan(scanN) = g_stFeedBuf(st + Long(bi))
          scanN = scanN + 1
          bi = bi + 1
        End While
        Dim posF As Integer = 0
        Dim lastF As Integer = -1
        While (posF + 2) < scanN Do
          If (g_grScan(posF) = 96) And (g_grScan(posF + 1) = 96) And (g_grScan(posF + 2) = 96) Then
            g_grFences = g_grFences + 1
            lastF = posF + 2
            posF = posF + 3
          Else
            posF = posF + 1
          End If
        End While
        If lastF >= 0 Then
          ' the remainder after the last fence (the whole scan when no
          ' fence was found) — python recomputes the carry on every scan
          Dim remN As Integer = scanN - lastF - 1
          Dim remStart As Integer = lastF + 1
          If lastF < 0 Then
            remN = scanN
            remStart = 0
          End If
          If (remN > 0) And (g_grScan(scanN - 1) = 96) Then
            g_grCarryN = 2
            If remN < 2 Then
              g_grCarryN = remN
            End If
            Dim k2 As Integer = 0
            While k2 < g_grCarryN Do
              g_grCarry(k2) = g_grScan(remStart + remN - g_grCarryN + k2)
              k2 = k2 + 1
            End While
          Else
            g_grCarryN = 0
          End If
        End If
        half = g_grFences / 2
        If (g_grFences Mod 2) = 0 And (half >= g_grMaxBlocks) Then
          stagnated = 1
        End If
      End If
      ' fire: the run threshold or the fence cap — python's condition, at a
      ' clean point only (no held parser bytes, no pending detok bytes)
      Dim wantFire As Integer = 0
      If (g_grLoopTokens > 0) And (g_grRunN >= g_grLoopTokens) Then
        wantFire = 1
      End If
      If stagnated = 1 Then
        wantFire = 1
      End If
      If (wantFire = 1) And (CQ4StreamHeld() = 0) And (TkDetokPending() = 0) Then
        ' the reason text, then python's log line on stdout
        Dim rp As Long = 0
        If stagnated = 1 Then
          Dim rc1 As Pointer = "completed "
          rp = ChatCopy(AddressOf(g_grReason(0)), rp, rc1, Long(StrLen(rc1)))
          rp = ChatPutNum(AddressOf(g_grReason(0)), rp, Long(half))
          Dim rc2 As Pointer = " code blocks"
          rp = ChatCopy(AddressOf(g_grReason(0)), rp, rc2, Long(StrLen(rc2)))
        Else
          Dim rc3 As Pointer = "repeated one token "
          rp = ChatCopy(AddressOf(g_grReason(0)), rp, rc3, Long(StrLen(rc3)))
          rp = ChatPutNum(AddressOf(g_grReason(0)), rp, g_grRunN)
          Dim rc4 As Pointer = " times"
          rp = ChatCopy(AddressOf(g_grReason(0)), rp, rc4, Long(StrLen(rc4)))
        End If
        g_grReason(rp) = 0
        ChatGuardFire(AddressOf(g_grReason(0)), 0)
        Break
      End If
      ' the budget counter (python's thought): post-feed reasoning tokens —
      ' the cap that breaks a phrase-level spiral the run counter cannot see
      If g_grBudget > 0 Then
        If CQ4StreamInReasoning() = 1 Then
          g_grThought = g_grThought + 1
        End If
        If (g_grThought >= g_grBudget) And (CQ4StreamHeld() = 0) And (TkDetokPending() = 0) Then
          ' the fire builds its own log line (the wrap shape names the
          ' wrap-up; the circuit shape the ending)
          ChatGuardFire(0, 1)
          Break
        End If
      End If
    End If
    ' the content-aware loop detector (GUARDS.md M5): both phases — a repeated
    ' block ends the thinking (the wrap, like the other breakers) or, in the
    ' answer (no thinking left to close), stops the generation. At a clean
    ' point only, like the breakers above.
    If (g_lpBlock > 0) And (g_grPassStopped = 0) Then
      Dim repN As Long = ChatLoopRepeat()
      If (repN >= g_lpMin) And (CQ4StreamHeld() = 0) And (TkDetokPending() = 0) Then
        If CQ4StreamInReasoning() = 1 Then
          Dim lrp As Long = 0
          Dim lp1 As Pointer = "repeated a "
          lrp = ChatCopy(AddressOf(g_grReason(0)), lrp, lp1, Long(StrLen(lp1)))
          lrp = ChatPutNum(AddressOf(g_grReason(0)), lrp, g_lpBlock)
          Dim lp2 As Pointer = "-token block"
          lrp = ChatCopy(AddressOf(g_grReason(0)), lrp, lp2, Long(StrLen(lp2)))
          g_grReason(lrp) = 0
          ChatGuardFire(AddressOf(g_grReason(0)), 0)
          Break
        Else
          ChatAnswerLoopStop()
          Break
        End If
      End If
    End If
    i = i + 1
  End While
  g_thinkRgN = 0
  g_stFeedLen = 0
  Return 0
End Function

Public Function ChatStreamPump() As Integer
  If g_grPassStopped = 0 Then
    If ChatStreamDrainRing() <> 0 Then
      Return -1
    End If
    If ChatStreamFeedRanges() <> 0 Then
      Return -1
    End If
  End If
  Return ChatStreamSerialize()
End Function

' The end of generation: flush the detok, feed with final=1, then the finish
' chunk, the usage-only chunk when asked, and [DONE]. -1: unreadable reply.
' A fired guard has already dropped the ring and written the close tag: the
' reply finishes "length" on what was streamed (python's no-room wrap).
Public Function ChatStreamFinal() As Integer
  ' the last tokens may not have been pumped yet: drain the ring first
  If g_grPassStopped = 0 Then
    If ChatStreamDrainRing() <> 0 Then
      Return -1
    End If
    If ChatStreamFeedRanges() <> 0 Then
      Return -1
    End If
  End If
  Dim oldPos As Integer = Integer(g_stTextLen)
  If (g_stTextLen + 8) > g_stTextCap Then
    Dim newCap As Long = g_stTextCap
    While newCap < (g_stTextLen + 8) Do
      newCap = newCap * Long(2)
    End While
    Dim nb As Pointer = Malloc(newCap)
    If IsNull(nb) Then
      Return -1
    End If
    Dim j As Long = 0
    While j < g_stTextLen Do
      nb(j) = g_stTextBuf(j)
      j = j + 1
    End While
    Free(g_stTextBuf)
    g_stTextBuf = nb
    g_stTextCap = newCap
  End If
  Dim pos As Integer = oldPos
  TkDetokFinal(g_stTextBuf, ByRef pos, Integer(g_stTextCap))
  g_stTextLen = Long(pos)
  If (g_stFeedLen + Long(pos - oldPos)) > g_stFeedCap Then
    Dim fnew As Long = g_stFeedCap
    While fnew < (g_stFeedLen + Long(pos - oldPos)) Do
      fnew = fnew * Long(2)
    End While
    Dim fb As Pointer = Malloc(fnew)
    If IsNull(fb) Then
      Return -1
    End If
    Dim j2 As Long = 0
    While j2 < g_stFeedLen Do
      fb(j2) = g_stFeedBuf(j2)
      j2 = j2 + 1
    End While
    Free(g_stFeedBuf)
    g_stFeedBuf = fb
    g_stFeedCap = fnew
  End If
  Dim k As Integer = oldPos
  While k < pos Do
    g_stFeedBuf(Long(g_stFeedLen)) = g_stTextBuf(k)
    g_stFeedLen = g_stFeedLen + 1
    k = k + 1
  End While
  Dim frc As Integer = CQ4StreamFeed(g_stFeedBuf, Integer(g_stFeedLen), 1)
  g_stFeedLen = 0
  If frc <> CQ4_OK Then
    Return -1
  End If
  ChatStreamSerialize()

  ' finish_reason (api/openai.py): tool_calls when calls completed and the
  ' engine said stop; length on the engine's length; else stop. A stream
  ' that ended on a fire that did not continue (the M1 circuit, or python's
  ' no-room break) reports length: the reply was cut, not completed. A
  ' wrapped fire that continued takes the last pass's finish.
  Dim nCalls As Integer = CQ4ParseCallCount()
  Dim finishWord As Pointer = "stop"
  If g_stEndedOnFire = 1 Then
    finishWord = "length"
  Else
    If Not IsNull(g_doneFinish) Then
      finishWord = g_doneFinish
    End If
  End If
  Dim finish As Pointer = "stop"
  If (nCalls > 0) And StrEq(finishWord, "stop") Then
    finish = "tool_calls"
  Else
    If StrEq(finishWord, "length") Then
      finish = "length"
    End If
  End If
  ' M3: a multi-pass request's completion count is every token of every
  ' pass (python's n); the fallback's single DONE line already carries it
  Dim genTokens As Long = g_doneGen
  If g_stHandle > 0 Then
    genTokens = g_stGenN
  End If
  Dim fl As Long = 0
  ChatEvPush(ChatFinishPayload(finish, g_donePromptTokens, genTokens, ByRef fl), fl)
  If g_stIncludeUsage = 1 Then
    Dim ul As Long = 0
    ChatEvPush(ChatUsageChunkPayload(g_donePromptTokens, genTokens, ByRef ul), ul)
  End If
  Dim dn As Pointer = Malloc(16)
  If IsNull(dn) Then
    Return -1
  End If
  Dim done14 As Pointer = "data: [DONE]\n\n"
  Dim i As Integer = 0
  While i < 14 Do
    dn(i) = done14(i)
    i = i + 1
  End While
  dn(14) = 0
  ChatEvPush(dn, 14)
  Return Integer(g_stEvN)
End Function
