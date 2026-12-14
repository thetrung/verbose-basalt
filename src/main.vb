' verbose-basalt src/main.vb — P0.6: the CLI and the serve wiring.
'
'   verbose-basalt serve --config FILE [--engine BIN]
'   verbose-basalt --version | --help
'
' serve (server.py + startup.py's shape, MVP scope):
'   1. the config (CfgLoad v2); the FIRST model is served (the multi-model
'      router is P3), its alias names the responses;
'   2. the tokenizer loads from the model pack;
'   3. the engine argv comes from CfgBuildArgv + the unwired MODEL_OPTIONS
'      words (CfgServerOption*); flag validation through the binary's own
'      --list-flags (CfgEngineFlags/CfgValidateModel);
'   4. the engine starts (crash -> respawn, capped at 3; the silence
'      watchdog keeps its 300 s default), its stderr pumped into
'      $HOME/.cache/verbose-basalt/engine.log;
'   5. verbose-http listens on server.host/server.port and routes:
'        GET  /health            (api/health too)
'        GET  /v1/models         (/models too)
'        POST /v1/chat/completions
'      anything else is a 404 in the handler's not-found shape.
'
' Divergences (documented):
' - No auth: the live config carries no api key (config.py refuses key
'   keys in a file); security.py's api-key/own-page/CORS layer lands with
'   the P1 UI parity work.
' - No signal handling yet: SIGTERM kills the process; the engine's stdin
'   pipe closes with it and the engine exits on EOF. The graceful
'   drain (EngQuit after the last request) is P1.
' - SSE streams incrementally (M2d): deltas as the parser decides them, a
'   keep-alive comment every 5 idle seconds, the engine stopped (STOP) when
'   the client leaves. A completed tool call rides one whole chunk (the
'   stream_tools=False shape); timings are not emitted (P1).
' - /health while the engine is not READY reads 503 "loading" (the startup
'   registry's shape, without the progress figures).

Include "config.vb"
Include "engine.vb"
Include "chat.vb"
Include "http.vb"
Include "strings.vb"
Include "env.vb"      ' GetEnv — explicit (chat.vb pulls it too; diamond-safe)
Include "time.vb"     ' TimeNow — explicit (engine/chat pull it too)

' No raw libc FFI left in main: env via std/env.vb, the serve clock via
' std/time.vb's TimeNow; fd-level work lives in engine.vb/chat.vb (std/io.vb).

Private Static g_serveAlias As Pointer = 0
Private Static g_serveCreated As Long = 0

' the serve CLI's guard knobs (GUARDS.md M4b: python's command line beats
' the config file — parse_settings words file-then-cli): null keeps the
' config's word (or the default when neither names it)
Private Static g_cliLoopText As Pointer = 0
Private Static g_cliBlocksText As Pointer = 0
Private Static g_cliBudgetText As Pointer = 0
Private Static g_cliRoomText As Pointer = 0
Private Static g_cliLoopBlockText As Pointer = 0
Private Static g_cliForceCall As Integer = 0

' --- the streaming request's pump side (the gate holds one chat request) ---
Private Static g_pumpFd As Integer = -1
Private Static g_pumpGone As Integer = 0        ' 1: peer gone, 2: reply unreadable
Private Static g_pumpBeatMs As Long = 0         ' the keep-alive comment's clock
Private Static g_pumpScratch As Pointer = 0
Private Static g_pumpScratchCap As Long = 0

' =============================================================================
' Routes
' =============================================================================

' One JSON response: status + content type + length + body + finish.
Private Sub ServeJson(ByRef conn As HttpConn, status As Integer, body As Pointer)
  conn.Status = status
  HttpRespHeader(ByRef conn, "Content-Type", "application/json")
  HttpRespContentLength(ByRef conn, Long(StrLen(body)))
  HttpRespBody(ByRef conn, body, Long(StrLen(body)))
  HttpRespFinish(ByRef conn)
End Sub

Private Function ServeNotFound(ByRef conn As HttpConn) As Integer
  ServeJson(ByRef conn, 404, "{\"error\": {\"message\": \"not found\"}}")
  Return 0
End Function

' GET /health — the engine READY's shape (service.py's health body, MVP set).
Private Function ServeHealth(ByRef conn As HttpConn) As Integer
  Dim a As Arena = ArenaCreate(65536)
  Dim w As JsonWriter = JwNew(ByRef a, 4096)
  If w.overflow Then
    ArenaDestroy(ByRef a)
    ServeJson(ByRef conn, 500, "{\"error\": {\"type\": \"server_error\", \"message\": \"out of memory\"}}")
    Return 0
  End If
  If EngIsReady() Then
    conn.Status = 200
    JwPutStr(ByRef w, "{\"status\": \"ok\", \"max_context\": ")
    JwPutLongRaw(ByRef w, EngReadyCtx())
  Else
    conn.Status = 503
    HttpRespHeader(ByRef conn, "Retry-After", "5")
    JwPutStr(ByRef w, "{\"status\": \"loading\", \"max_context\": ")
    JwPutLongRaw(ByRef w, Long(0))
  End If
  JwPutStr(ByRef w, ", \"model\": ")
  JwPutEscapedBytes(ByRef w, g_serveAlias, StrLen(g_serveAlias))
  JwPutStr(ByRef w, ", \"images\": false, \"api_key\": false, ")
  If EngIsReady() Then
    JwPutStr(ByRef w, "\"loaded\": true, \"loading\": false")
  Else
    JwPutStr(ByRef w, "\"loaded\": false, \"loading\": true")
  End If
  JwPutStr(ByRef w, ", \"service\": \"basalt\", \"percent\": null, \"swap\": null}")
  If w.overflow Then
    ArenaDestroy(ByRef a)
    ServeJson(ByRef conn, 500, "{\"error\": {\"type\": \"server_error\", \"message\": \"out of memory\"}}")
    Return 0
  End If
  Dim body As Pointer = JwFinish(ByRef w)
  HttpRespHeader(ByRef conn, "Content-Type", "application/json")
  HttpRespContentLength(ByRef conn, Long(StrLen(body)))
  HttpRespBody(ByRef conn, body, Long(StrLen(body)))
  HttpRespFinish(ByRef conn)
  ArenaDestroy(ByRef a)
  Return 0
End Function

' GET /v1/models — service.model_entry's row for the served model.
Private Function ServeModels(ByRef conn As HttpConn) As Integer
  Dim a As Arena = ArenaCreate(65536)
  Dim w As JsonWriter = JwNew(ByRef a, 4096)
  If w.overflow Then
    ArenaDestroy(ByRef a)
    ServeJson(ByRef conn, 500, "{\"error\": {\"type\": \"server_error\", \"message\": \"out of memory\"}}")
    Return 0
  End If
  ' the row (written once, then duplicated into data + models)
  Dim row As Pointer = 0
  ' -- build the row into its own writer --
  Dim rw As JsonWriter = JwNew(ByRef a, 2048)
  JwPutStr(ByRef rw, "{\"id\": ")
  JwPutEscapedBytes(ByRef rw, g_serveAlias, StrLen(g_serveAlias))
  JwPutStr(ByRef rw, ", \"object\": \"model\", \"created\": ")
  JwPutLongRaw(ByRef rw, g_serveCreated)
  JwPutStr(ByRef rw, ", \"owned_by\": \"basalt\", \"source\": \"preset\", \"status\": {\"value\": ")
  If EngIsReady() Then
    JwPutStr(ByRef rw, "\"loaded\"")
  Else
    JwPutStr(ByRef rw, "\"unloaded\"")
  End If
  JwPutStr(ByRef rw, "}, \"asleep\": false, \"meta\": {\"n_ctx\": ")
  JwPutLongRaw(ByRef rw, EngReadyCtx())
  JwPutStr(ByRef rw, "}, \"architecture\": {\"input_modalities\": [\"text\"], \"output_modalities\": [\"text\"]}, \"reasoning\": {\"supported_efforts\": [\"max\", \"xhigh\", \"high\", \"medium\", \"low\", \"none\"]}")
  If EngIsReady() Then
    JwPutStr(ByRef rw, ", \"context_length\": ")
    JwPutLongRaw(ByRef rw, EngReadyCtx())
  End If
  JwPutStr(ByRef rw, "}")
  If rw.overflow Then
    ArenaDestroy(ByRef a)
    ServeJson(ByRef conn, 500, "{\"error\": {\"type\": \"server_error\", \"message\": \"out of memory\"}}")
    Return 0
  End If
  row = JwFinish(ByRef rw)
  ' the list
  JwPutStr(ByRef w, "{\"object\": \"list\", \"data\": [")
  JwPutStr(ByRef w, row)
  JwPutStr(ByRef w, "], \"models\": [")
  JwPutStr(ByRef w, row)
  JwPutStr(ByRef w, "]}")
  If w.overflow Then
    ArenaDestroy(ByRef a)
    ServeJson(ByRef conn, 500, "{\"error\": {\"type\": \"server_error\", \"message\": \"out of memory\"}}")
    Return 0
  End If
  Dim body As Pointer = JwFinish(ByRef w)
  ServeJson(ByRef conn, 200, body)
  ArenaDestroy(ByRef a)   ' after the write: the body is arena-owned
  Return 0
End Function

' =============================================================================
' The streaming chat route (M2d): the pump side
' =============================================================================

' One chunked frame in a single send: "<hexlen>\r\n" + data + "\r\n".
' 1 written, 0 the peer is gone (or the buffer gave out).
Private Function ServeChunkRaw(fd As Integer, data As Pointer, dataLen As Long) As Integer
  Dim need As Long = 24 + dataLen + 2
  If need > g_pumpScratchCap Then
    Dim newCap As Long = g_pumpScratchCap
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
    If Not IsNull(g_pumpScratch) Then
      Free(g_pumpScratch)
    End If
    g_pumpScratch = nb
    g_pumpScratchCap = newCap
  End If
  Dim s As Pointer = g_pumpScratch
  ' the length in hex (lowercase; chunk sizes are case-insensitive)
  Dim pos As Long = 0
  If dataLen <= 0 Then
    s(pos) = 48
    pos = pos + 1
  Else
    Dim rev(24) As Byte
    Dim count As Integer = 0
    Dim w As Long = dataLen
    While w > 0 Do
      Dim d As Integer = Integer(w Mod 16)
      If d < 10 Then
        rev(count) = Byte(48 + d)
      Else
        rev(count) = Byte(87 + d)
      End If
      count = count + 1
      w = w / 16
    End While
    Dim i As Integer = 0
    While i < count Do
      s(pos + Long(i)) = rev(count - 1 - i)
      i = i + 1
    End While
    pos = pos + Long(count)
  End If
  s(pos) = 13
  s(pos + 1) = 10
  pos = pos + 2
  Dim k As Long = 0
  While k < dataLen Do
    s(pos + k) = data(k)
    k = k + 1
  End While
  pos = pos + dataLen
  s(pos) = 13
  s(pos + 1) = 10
  pos = pos + 2
  If SockSendAll(fd, s, pos) Then
    Return 1
  End If
  Return 0
End Function

' Is the client gone? POLLHUP/ERR/NVAL, or POLLIN with the socket at EOF
' (a peek that reads 0). Pending client data is not a goodbye; EAGAIN is
' not either.
Private Function ServePeerGone(fd As Integer) As Integer
  Dim pf(8) As Byte
  pf(0) = Byte(fd And 255)
  pf(1) = Byte((fd Shr 8) And 255)
  pf(2) = Byte((fd Shr 16) And 255)
  pf(3) = Byte((fd Shr 24) And 255)
  pf(4) = 1  ' POLLIN
  pf(5) = 0
  pf(6) = 0
  pf(7) = 0
  Dim r As Integer = poll(AddressOf(pf(0)), 1, 0)
  If r <= 0 Then
    Return 0
  End If
  Dim rev As Integer = PtrRead(PtrAdd(AddressOf(pf(0)), 6), Integer)
  If (rev And 8) <> 0 Then
    Return 1  ' POLLERR
  End If
  If (rev And 16) <> 0 Then
    Return 1  ' POLLHUP
  End If
  If (rev And 32) <> 0 Then
    Return 1  ' POLLNVAL
  End If
  If (rev And 1) <> 0 Then
    Dim b(4) As Byte
    Dim n As Long = recv(fd, AddressOf(b(0)), 1, 66)  ' MSG_PEEK|MSG_DONTWAIT
    If n = 0 Then
      Return 1
    End If
  End If
  Return 0
End Function

' The pump tick (EngGenerateExPump's callback, on the waiting thread): the
' peer check, the stop on goodbye, the drain-feed-serialize, the writes as
' chunk frames, and the keep-alive comment when idle.
Private Function ServePumpCb(arg As Pointer) As Integer
  If g_pumpGone <> 0 Then
    Return 0
  End If
  If ServePeerGone(g_pumpFd) = 1 Then
    g_pumpGone = 1
    EngStopRequest()
    Return 0
  End If
  Dim n As Integer = ChatStreamPump()
  If n < 0 Then
    g_pumpGone = 2
    EngStopRequest()
    Return 0
  End If
  Dim i As Integer = 0
  While (i < n) And (g_pumpGone = 0) Do
    Dim dp As Pointer = 0
    Dim dl As Long = 0
    ChatStreamEvent(i, ByRef dp, ByRef dl)
    If (Not IsNull(dp)) And (dl > 0) Then
      If ServeChunkRaw(g_pumpFd, dp, dl) = 0 Then
        g_pumpGone = 1
        EngStopRequest()
      End If
    End If
    i = i + 1
  End While
  ChatStreamDrain()
  If g_pumpGone = 0 Then
    Dim nowMs As Long = SockNowMs()
    If (nowMs - g_pumpBeatMs) > 5000 Then
      g_pumpBeatMs = nowMs
      ServeChunkRaw(g_pumpFd, ": keep-alive\n\n", 14)
    End If
  End If
  Return 0
End Function

' The queued payloads out through the connection's own framing (before the
' pump starts and after it ends — the handler thread holds the conn).
Private Sub ServeWriteEvents(ByRef conn As HttpConn)
  Dim n As Integer = ChatStreamEventCount()
  Dim i As Integer = 0
  While i < n Do
    Dim dp As Pointer = 0
    Dim dl As Long = 0
    ChatStreamEvent(i, ByRef dp, ByRef dl)
    If (Not IsNull(dp)) And (dl > 0) Then
      HttpRespBody(ByRef conn, dp, dl)
    End If
    i = i + 1
  End While
  If n > 0 Then
    HttpConnPush(ByRef conn)
  End If
  ChatStreamDrain()
End Sub

' The streaming route's body: prepare, open the stream, run the engine with
' the pump, finish. Errors before the stream opens are JSON; after it, the
' stream simply ends (Python's does too when the engine dies mid-reply).
Private Function ServeChatStream(ByRef conn As HttpConn, ByRef a As Arena, doc As JsonDoc) As Integer
  Dim outS As ChatOut
  Dim rc As Integer = ChatStreamBegin(ByRef a, doc, doc.root, ByRef outS)
  If rc <> 0 Then
    ServeJson(ByRef conn, outS.status, outS.body)
    Return 0
  End If
  If (Not EngIsReady()) Or EngIsBusy() Then
    ChatStreamEnd()
    ServeJson(ByRef conn, 503, "{\"error\": {\"type\": \"server_error\", \"message\": \"the engine is unavailable; this request was not sent\"}}")
    Return 0
  End If
  conn.Status = 200
  HttpRespHeader(ByRef conn, "Content-Type", "text/event-stream")
  HttpRespHeader(ByRef conn, "Cache-Control", "no-cache")
  HttpRespHeader(ByRef conn, "X-Accel-Buffering", "no")
  HttpRespStream(ByRef conn)
  g_pumpFd = conn.Fd
  g_pumpGone = 0
  g_pumpBeatMs = SockNowMs()
  ServeWriteEvents(ByRef conn)
  Dim genRc As Integer = ChatStreamRun(AddressOf(ServePumpCb), 0)
  If genRc = ENG_GEN_DONE Then
    If ChatStreamFinal() >= 0 Then
      ServeWriteEvents(ByRef conn)
    End If
  Else
    ' a request that did not reach DONE ends its stream otherwise dark; the
    ' rc and the engine's ERR text ride an unbuffered note
    Dim noteBuf(320) As Byte
    ChatNoteRc("request ended rc=", genRc, ChatStreamErr(), AddressOf(noteBuf(0)))
    ChatLogNote(AddressOf(noteBuf(0)))
  End If
  ChatStreamDrain()
  HttpRespFinish(ByRef conn)
  ChatStreamEnd()
  Return 0
End Function

' POST /v1/chat/completions — the body through the pipeline, the answer out.
Private Function ServeChat(ByRef conn As HttpConn, req As HttpRequest) As Integer
  ' The arena is sized by the body: the JSON parse pre-allocates its node
  ' pool up front (n/2 nodes x ~72 bytes, about 36x the body), the body is
  ' copied in, and the template encode copies the message texts again. A
  ' fixed arena turns every big conversation into an arena OOM — which the
  ' runtime exits on, taking the server down with it. MaxBody (16 MiB)
  ' bounds the worst case at ~776 MiB.
  Dim a As Arena = ArenaCreate(Long(req.BodyLen) * 48 + 8388608)
  ' the body aliases the connection's read buffer, NUL-termination unknown:
  ' copy it into the arena, terminated
  Dim bodyCopy As Pointer = ArenaAllocBytes(ByRef a, req.BodyLen + 1)
  If IsNull(bodyCopy) Then
    ArenaDestroy(ByRef a)
    ServeJson(ByRef conn, 500, "{\"error\": {\"type\": \"server_error\", \"message\": \"out of memory\"}}")
    Return 0
  End If
  Dim bi As Long = 0
  While bi < req.BodyLen Do
    bodyCopy(bi) = req.Body(bi)
    bi = bi + 1
  End While
  bodyCopy(req.BodyLen) = 0
  Dim doc As JsonDoc = JsonParse(ByRef a, bodyCopy)
  If Not doc.ok Then
    ArenaDestroy(ByRef a)
    ServeJson(ByRef conn, 400, "{\"error\": {\"type\": \"invalid_request_error\", \"message\": \"the request body is not valid JSON\"}}")
    Return 0
  End If
  If ReqWantsStream(doc, doc.root) = 1 Then
    ServeChatStream(ByRef conn, ByRef a, doc)
    ArenaDestroy(ByRef a)
    Return 0
  End If
  Dim out As ChatOut
  ChatCompletions(ByRef a, doc, doc.root, ByRef out)
  If StrEq(out.contentType, "text/event-stream") Then
    ' the pre-framed SSE stream rides a chunked response (the framing is
    ' transparent to the client)
    conn.Status = 200
    HttpRespHeader(ByRef conn, "Content-Type", "text/event-stream")
    HttpRespHeader(ByRef conn, "Cache-Control", "no-cache")
    HttpRespHeader(ByRef conn, "X-Accel-Buffering", "no")
    HttpRespStream(ByRef conn)
    HttpRespBody(ByRef conn, out.body, out.bodyLen)
    HttpRespFinish(ByRef conn)
  Else
    ServeJson(ByRef conn, out.status, out.body)
  End If
  ArenaDestroy(ByRef a)
  Return 0
End Function

Private Function ServeHandler(req As HttpRequest, ByRef conn As HttpConn) As Integer
  If StrEq(req.Path, "/health") Or StrEq(req.Path, "/api/health") Then
    Return ServeHealth(ByRef conn)
  End If
  If StrEq(req.Path, "/v1/models") Or StrEq(req.Path, "/models") Then
    Return ServeModels(ByRef conn)
  End If
  If StrEq(req.Path, "/v1/chat/completions") Then
    If StrEq(req.Method, "POST") Then
      Return ServeChat(ByRef conn, req)
    End If
    ServeJson(ByRef conn, 405, "{\"error\": {\"message\": \"method not allowed\"}}")
    Return 0
  End If
  Return ServeNotFound(ByRef conn)
End Function

' =============================================================================
' serve
' =============================================================================

Private Function ServeMain(configPath As Pointer, engineBin As Pointer) As Integer
  ' The serve journal: every note below also lands in
  ' ~/.cache/verbose-basalt/serve.log (timestamped, append-only).
  VbJournalInit()
  ' --- 1. the config ---
  Dim crc As Integer = CfgLoad(configPath)
  If crc <> CFG_OK Then
    Printf("verbose-basalt: %s\n", CfgErr())
    Return 1
  End If
  If CfgModelCount() < 1 Then
    Printf("verbose-basalt: the config names no model\n")
    Return 1
  End If
  ' MVP: the first model (the multi-model router is P3)
  Dim alias As Pointer = CfgModelAlias(0)
  If IsNull(alias) Then
    Printf("verbose-basalt: the model entry needs an alias\n")
    Return 1
  End If
  Dim modelPath As Pointer = CfgModelPath(0)

  ' --- 2. the tokenizer ---
  If PkOpen(modelPath) <> PK_OK Then
    Printf("verbose-basalt: cannot open the model pack %s\n", modelPath)
    Return 1
  End If
  If TkLoadFromPack() <> TK_OK Then
    Printf("verbose-basalt: cannot load the tokenizer from %s\n", modelPath)
    Return 1
  End If

  ' --- 3. the engine binary + argv ---
  Dim bin As Pointer = engineBin
  If IsNull(bin) Then
    bin = "bin/basalt"
  End If
  Dim flags(256) As Pointer
  Dim flagCount As Integer = 0
  Dim frc As Integer = CfgEngineFlags(bin, flags, 256, ByRef flagCount)
  Dim haveKnown As Integer = 0
  If frc = CFG_FLAGS_OK Then
    haveKnown = 1
  Else
    If frc = CFG_FLAGS_BAD Then
      Printf("verbose-basalt: %s lists no flags; rebuild the engine\n", bin)
      Return 1
    End If
  End If
  ' CFG_FLAGS_UNRUNNABLE: the binary cannot run — validation skipped (Python parity)

  If CfgValidateModel(0, flags, flagCount, haveKnown) <> CFG_OK Then
    Printf("verbose-basalt: %s\n", CfgErr())
    Return 1
  End If
  Dim argvBuf(80) As Pointer
  Dim argvCount As Integer = 0
  If CfgBuildArgv(0, bin, flags, flagCount, haveKnown, 80, argvBuf, ByRef argvCount) <> 0 Then
    Printf("verbose-basalt: %s\n", CfgErr())
    Return 1
  End If
  ' the server-option words (MODEL_OPTIONS the engine does not take) stay
  ' server-side: python's split is argparse's — a word the server parses is
  ' its own, only the engine's flags ride its argv (and an engine refuses
  ' an unknown flag: arguments.cpp treats one as an ERROR)
  argvBuf(argvCount) = 0

  ' --- 4. the engine log: $HOME/.cache/verbose-basalt/engine.log ---
  Dim logPath As Pointer = 0
  Dim home As Pointer = GetEnv("HOME")
  If Not IsNull(home) Then
    logPath = home & "/.cache/verbose-basalt/engine.log"
  End If

  ' --- 5. the engine up (crash -> respawn, capped) ---
  EngSetRestartPolicy(1, 3)
  Dim erc As Integer = EngStart(bin, 0, AddressOf(argvBuf(0)), logPath, 900000)
  If erc <> ENG_OK Then
    Printf("verbose-basalt: the engine did not start (rc=%d)\n", erc)
    Return 1
  End If

  ' --- 6. serve ---
  ChatSetModel(alias)
  ChatInit()
  ' the thinking-guard knobs: the config's model entry first, then the
  ' command line (python: file words then cli words — the command line
  ' wins); a null text keeps the default (GUARDS.md M4b)
  Dim grLoopText As Pointer = 0
  Dim grBlocksText As Pointer = 0
  Dim grBudgetText As Pointer = 0
  Dim grRoomText As Pointer = 0
  Dim grLoopBlockText As Pointer = 0
  Dim swc As Integer = CfgServerOptionCount()
  Dim swi As Integer = 0
  While swi < swc Do
    Dim sw As Pointer = CfgServerOptionWord(swi)
    If (swi + 1) < swc Then
      If StrEq(sw, "--thinking-loop-tokens") Then
        grLoopText = CfgServerOptionWord(swi + 1)
      End If
      If StrEq(sw, "--thinking-max-codeblocks") Then
        grBlocksText = CfgServerOptionWord(swi + 1)
      End If
      If StrEq(sw, "--reasoning-budget-tokens") Then
        grBudgetText = CfgServerOptionWord(swi + 1)
      End If
      If StrEq(sw, "--answer-room") Then
        grRoomText = CfgServerOptionWord(swi + 1)
      End If
      If StrEq(sw, "--thinking-loop-block") Then
        grLoopBlockText = CfgServerOptionWord(swi + 1)
      End If
    End If
    swi = swi + 1
  End While
  If Not IsNull(g_cliLoopText) Then
    grLoopText = g_cliLoopText
  End If
  If Not IsNull(g_cliBlocksText) Then
    grBlocksText = g_cliBlocksText
  End If
  If Not IsNull(g_cliBudgetText) Then
    grBudgetText = g_cliBudgetText
  End If
  If Not IsNull(g_cliRoomText) Then
    grRoomText = g_cliRoomText
  End If
  If Not IsNull(g_cliLoopBlockText) Then
    grLoopBlockText = g_cliLoopBlockText
  End If
  ChatSetThinkingGuard(grLoopText, grBlocksText)
  ChatSetThinkingBudget(grBudgetText)
  ChatSetAnswerRoom(grRoomText)
  ChatSetLoopBlock(grLoopBlockText)
  ' the server's sampling defaults (P0.6): the config's model entry, pushed
  ' into chat.vb for the per-request merge (python service.py with_defaults)
  Dim sampK As Integer = 0
  While sampK < 9 Do
    If CfgSampDefaultSet(sampK) = 1 Then
      ChatSetSampDefault(sampK, CfgSampDefaultVal(sampK))
    End If
    sampK = sampK + 1
  End While
  g_serveCreated = TimeNow()
  g_serveAlias = alias

  Dim opts As HttpServerOptions
  opts.Host = CfgHost()
  opts.Port = CfgPort()
  opts.Handler = AddressOf(ServeHandler)
  opts.MaxBody = 16777216
  opts.ReadTimeoutMs = 120000
  If Not HttpServerStart(ByRef opts) Then
    Printf("verbose-basalt: cannot listen on %s:%d\n", CfgHost(), CfgPort())
    EngQuit()
    Return 1
  End If
  Printf("verbose-basalt: serving %s on http://%s:%d\n", alias, CfgHost(), CfgPort())
  HttpServerRun()
  HttpServerStop()
  EngQuit()
  Return 0
End Function

' =============================================================================
' the CLI
' =============================================================================

' A whole number >= 0 (python's budget_count / answer_room argparse types).
Private Function MainCountOk(text As Pointer) As Boolean
  If IsNull(text) Then
    Return False
  End If
  Dim n As Long = 0
  Dim sawDigit As Integer = 0
  While text(n) <> 0 Do
    Dim c As Integer = Long(text(n)) And 255
    If (c < 48) Or (c > 57) Then
      Return False
    End If
    sawDigit = 1
    n = n + 1
  End While
  Return sawDigit = 1
End Function

Private Sub PrintUsage()
  Printf("verbose-basalt — native Basalt serve replacement\n")
  Printf("Usage: verbose-basalt serve --config FILE [--engine BIN] [knobs]\n")
  Printf("       verbose-basalt --version | --help\n")
  Printf("\nBIN defaults to bin/basalt (the engine binary, relative to the\n")
  Printf("working directory). The config is basalt_config.json v2.\n")
  Printf("\nThinking-guard knobs (the command line beats the config's model\n")
  Printf("entry; python's server options):\n")
  Printf("  --thinking-loop-tokens N     one token repeated this often ends the thinking (0: never)\n")
  Printf("  --thinking-max-codeblocks N  N fenced blocks in the thinking end it (0: off)\n")
  Printf("  --thinking-loop-block N      a block of N ids repeated 3x ends the reply — thinking\n")
  Printf("                               wraps, the answer stops (0: off; default 16)\n")
  Printf("  --reasoning-budget-tokens N  the thinking's default budget (0: none)\n")
  Printf("  --answer-room auto|N         tokens kept for the answer (auto: a quarter, min 512,\n")
  Printf("                               at most half; 0: none)\n")
  Printf("  --force-call-on-reopen       accepted; no effect — qwen4 does not think in blocks\n")
End Sub

Public Function main(argc As Integer, argv() As Pointer) As Integer
  If argc < 2 Then
    PrintUsage()
    Return 1
  End If
  Dim cmd As Pointer = argv(1)
  If StrEq(cmd, "--version") Or StrEq(cmd, "-v") Then
    Printf("verbose-basalt 0.1.0 (VerBose-Lang)\n")
    Return 0
  End If
  If StrEq(cmd, "--help") Or StrEq(cmd, "-h") Then
    PrintUsage()
    Return 0
  End If
  If Not StrEq(cmd, "serve") Then
    Printf("verbose-basalt: unknown command '%s'\n", cmd)
    PrintUsage()
    Return 2
  End If
  ' serve --config FILE [--engine BIN] [guard knobs]
  Dim configPath As Pointer = 0
  Dim engineBin As Pointer = 0
  Dim i As Integer = 2
  While i < argc Do
    If StrEq(argv(i), "--config") Then
      i = i + 1
      If i >= argc Then
        Printf("verbose-basalt: --config needs a file\n")
        Return 2
      End If
      configPath = argv(i)
    Else
      If StrEq(argv(i), "--engine") Then
        i = i + 1
        If i >= argc Then
          Printf("verbose-basalt: --engine needs a path\n")
          Return 2
        End If
        engineBin = argv(i)
      Else
        If (StrEq(argv(i), "--thinking-loop-tokens")) Or (StrEq(argv(i), "--thinking-max-codeblocks")) Or (StrEq(argv(i), "--reasoning-budget-tokens")) Or (StrEq(argv(i), "--thinking-loop-block")) Then
          i = i + 1
          If i >= argc Then
            Printf("verbose-basalt: %s needs a whole number >= 0\n", argv(i - 1))
            Return 2
          End If
          If Not MainCountOk(argv(i)) Then
            Printf("verbose-basalt: %s: expected a whole number >= 0, not '%s'\n", argv(i - 1), argv(i))
            Return 2
          End If
          If StrEq(argv(i - 1), "--thinking-loop-tokens") Then
            g_cliLoopText = argv(i)
          End If
          If StrEq(argv(i - 1), "--thinking-max-codeblocks") Then
            g_cliBlocksText = argv(i)
          End If
          If StrEq(argv(i - 1), "--reasoning-budget-tokens") Then
            g_cliBudgetText = argv(i)
          End If
          If StrEq(argv(i - 1), "--thinking-loop-block") Then
            g_cliLoopBlockText = argv(i)
          End If
        Else
          If StrEq(argv(i), "--answer-room") Then
            i = i + 1
            If i >= argc Then
              Printf("verbose-basalt: --answer-room needs auto or a whole number >= 0\n")
              Return 2
            End If
            If Not StrEq(argv(i), "auto") Then
              If Not MainCountOk(argv(i)) Then
                Printf("verbose-basalt: --answer-room: expected auto or a whole number >= 0, not '%s'\n", argv(i))
                Return 2
              End If
            End If
            g_cliRoomText = argv(i)
          Else
            If StrEq(argv(i), "--force-call-on-reopen") Then
              ' python accepts it for every model; qwen4 does not think in
              ' blocks, so the mechanism never fires here (GUARDS.md M4b)
              g_cliForceCall = 1
            Else
              Printf("verbose-basalt: unknown serve option '%s'\n", argv(i))
              Return 2
            End If
          End If
        End If
      End If
    End If
    i = i + 1
  End While
  If IsNull(configPath) Then
    Printf("verbose-basalt: serve needs --config FILE\n")
    Return 2
  End If
  Return ServeMain(configPath, engineBin)
End Function
