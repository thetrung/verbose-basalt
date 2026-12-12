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
' - Server sampling defaults and the config MODEL_OPTIONS merge are P0.6;
'   M2 reads the request only.
' - finish_reason: "tool_calls" when the reply completed at least one call
'   and the engine said "stop"; "length" on the engine's "length"; else
'   "stop" (api/openai.py finish_reason).
' - usage: prompt/completion tokens from the engine's DONE line;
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

Declare Function time(t As Pointer) As Long
' open/read/close come from engine.vb's declares (real libc names, no shims).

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

' Start the request gate. Call once at startup, before any request thread.
Public Sub ChatInit()
  If g_inited = 0 Then
    MutexInit(ByRef g_gate)
    g_inited = 1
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
  Dim fd As Integer = open("/dev/urandom", 0, 0)
  Dim have As Long = 0
  If fd >= 0 Then
    Dim want As Long = Long((n + 1) / 2)
    If want > 16 Then
      want = 16
    End If
    have = read(fd, AddressOf(raw(0)), want)
    close(fd)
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

' The unix timestamp as a Long.
Private Function ChatNow() As Long
  Dim tv(16) As Byte
  Return time(AddressOf(tv(0)))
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

' The request's sampling words: " temperature=0.7 top_p=0.9 ..." (each with
' a leading space, Python's order) or 0 when the request names none.
' Values are sent as given (the engine validates its own flags).
Private Function ChatSamplingWords(ByRef a As Arena, reqDoc As JsonDoc, reqId As Integer) As Pointer
  Dim words As Pointer = 0
  Dim v As Double = 0.0
  Dim i As Long = 0

  ' temperature: only when > 0 (0 is greedy, as an absent one)
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "temperature"), ByRef v, ByRef i) = 1 Then
    If v > 0.0 Then
      words = ChatAppendWord(ByRef a, words, "temperature", ChatFmtDouble(ByRef a, v))
    End If
  End If
  ' top_p
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "top_p"), ByRef v, ByRef i) = 1 Then
    words = ChatAppendWord(ByRef a, words, "top_p", ChatFmtDouble(ByRef a, v))
  End If
  ' top_k: a whole number
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "top_k"), ByRef v, ByRef i) = 1 Then
    If Double(i) = v Then
      words = ChatAppendWord(ByRef a, words, "top_k", ChatLongStr(ByRef a, i))
    End If
  End If
  ' min_p
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "min_p"), ByRef v, ByRef i) = 1 Then
    words = ChatAppendWord(ByRef a, words, "min_p", ChatFmtDouble(ByRef a, v))
  End If
  ' the penalties: repetition != 1, frequency != 0, presence != 0
  Dim rpOn As Integer = 0
  Dim pfOn As Integer = 0
  Dim ppOn As Integer = 0
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "repetition_penalty"), ByRef v, ByRef i) = 1 Then
    If v <> 1.0 Then
      rpOn = 1
      words = ChatAppendWord(ByRef a, words, "penalty_repeat", ChatFmtDouble(ByRef a, v))
    End If
  End If
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "frequency_penalty"), ByRef v, ByRef i) = 1 Then
    If v <> 0.0 Then
      pfOn = 1
      words = ChatAppendWord(ByRef a, words, "penalty_freq", ChatFmtDouble(ByRef a, v))
    End If
  End If
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "presence_penalty"), ByRef v, ByRef i) = 1 Then
    If v <> 0.0 Then
      ppOn = 1
      words = ChatAppendWord(ByRef a, words, "penalty_present", ChatFmtDouble(ByRef a, v))
    End If
  End If
  ' the penalty window: the request's, else llama.cpp's default (64)
  If (rpOn = 1) Or (pfOn = 1) Or (ppOn = 1) Then
    If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "penalty_last_n"), ByRef v, ByRef i) = 1 Then
      words = ChatAppendWord(ByRef a, words, "penalty_last_n", ChatLongStr(ByRef a, i))
    Else
      words = ChatAppendWord(ByRef a, words, "penalty_last_n", "64")
    End If
  End If
  ' seed: a whole number
  If ChatNumOf(reqDoc, JsonGet(ByRef reqDoc, reqId, "seed"), ByRef v, ByRef i) = 1 Then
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
      ' grow the id buffer (pre-grow: no failure mid-append)
      If g_tokN >= g_tokCap Then
        Dim newCap As Long = g_tokCap
        If newCap < 1024 Then
          newCap = 1024
        End If
        newCap = newCap * Long(2)
        Dim nb As Pointer = Malloc(newCap * Long(8))
        If IsNull(nb) Then
          Return 0
        End If
        If g_tokN > 0 Then
          Dim gi As Long = 0
          While gi < g_tokN Do
            PtrWrite(PtrAdd(nb, gi * Long(8)), Long, PtrRead(PtrAdd(g_tokIds, gi * Long(8)), Long))
            gi = gi + 1
          End While
        End If
        If Not IsNull(g_tokIds) Then
          Free(g_tokIds)
        End If
        g_tokIds = nb
        g_tokCap = newCap
      End If
      PtrWrite(PtrAdd(g_tokIds, g_tokN * Long(8)), Long, id)
      g_tokN = g_tokN + 1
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
  JwPutStr(ByRef w, ", \"prompt_tokens_details\": {\"cached_tokens\": 0}, \"completion_tokens_details\": {\"reasoning_tokens\": 0}}")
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
