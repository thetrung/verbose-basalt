' verbose-basalt chat pipeline test suite (P0.5 M2).
'
' Drives src/chat.vb end to end against the mock engine: a synthetic
' tokenizer pack maps ids to the reply fragments, and a "MOCKTOK i,i,i"
' marker in the request's user message scripts the engine's reply tokens.
' Covers the non-streaming JSON body, the SSE chunk sequence, tool-call
' replies, the 400/500 error shapes, the sampling/clip wire facts (the mock
' echoes its parsed GENT), and one HTTP e2e through verbose-http.

Include "chat.vb"
Include "http.vb"
Include "../../verbose-lang/tests/harness.vb"


Private Static g_packPath As Pointer = "/tmp/vb_chat_test.basalt"
Private Static g_mockPath As Pointer = "tests/mock/mock_engine"
Private Static g_logPath As Pointer = "/tmp/vb_basalt_chat_mock.log"

' The synthetic vocab: single characters, the four control tokens, the stop
' tokens, and the pieces a tool call is written from.
Private Static g_chatVocab As Pointer = "{\"t\": 0, \"h\": 1, \"e\": 2, \"l\": 3, \"o\": 4, \"<think>\": 5, \"</think>\": 6, \"<tool_call>\": 7, \"</tool_call>\": 8, \"<|im_end|>\": 9, \"<|endoftext|>\": 10, \"<function=\": 11, \">\": 12, \"Ċ\": 13, \"<parameter=\": 14, \"</parameter>\": 15, \"</function>\": 16, \"f\": 17, \"a\": 18, \"5\": 19, \"the\": 20, \"hello\": 21}"
Private Static g_chatTj As Pointer = "{\"model\": \"gpt2\", \"pre\": \"qwen4\", \"vocab_size\": 22}"

' --- pack building (same shape as test_tokenizer.vb's) ---

Private Sub TPutU32(buf As Pointer, pos As Integer, v As Long)
  buf(pos) = Byte(v And Long(255))
  buf(pos + 1) = Byte((v Shr Long(8)) And Long(255))
  buf(pos + 2) = Byte((v Shr Long(16)) And Long(255))
  buf(pos + 3) = Byte((v Shr Long(24)) And Long(255))
End Sub

Private Sub TPutU64(buf As Pointer, pos As Integer, v As Long)
  Dim i As Integer = 0
  While i < 8 Do
    buf(pos + i) = Byte((v Shr Long(i * 8)) And Long(255))
    i = i + 1
  End While
End Sub

Private Sub TPutName(buf As Pointer, pos As Integer, name As Pointer)
  Dim i As Integer = 0
  While i < 64 Do
    buf(pos + i) = 0
    i = i + 1
  End While
  i = 0
  While (name(i) <> 0) And (i < 64) Do
    buf(pos + i) = name(i)
    i = i + 1
  End While
End Sub

Private Sub TWriteAt(fp As Pointer, offset As Long, data As Pointer, n As Long)
  Fseek(fp, offset, 0)
  Fwrite(data, 1, n, fp)
End Sub

Private Sub TBuildChatPack()
  Dim fp As Pointer = Fopen(g_packPath, "wb")
  Dim vjLen As Long = Long(StrLen(g_chatVocab))
  Dim tjLen As Long = Long(StrLen(g_chatTj))
  Dim fileBytes As Long = 1024 + tjLen
  Dim hdr(64) As Byte
  hdr(0) = 66
  hdr(1) = 65
  hdr(2) = 83
  hdr(3) = 65
  hdr(4) = 76
  hdr(5) = 84
  hdr(6) = 77
  hdr(7) = 70
  TPutU32(AddressOf(hdr(0)), 8, 2)
  TPutU32(AddressOf(hdr(0)), 12, 2)
  TPutU64(AddressOf(hdr(0)), 16, fileBytes)
  TWriteAt(fp, 0, AddressOf(hdr(0)), 64)
  Dim e0(128) As Byte
  TPutName(AddressOf(e0(0)), 0, "tokenizer/vocab.json")
  TPutU64(AddressOf(e0(0)), 64, 512)
  TPutU64(AddressOf(e0(0)), 72, vjLen)
  TWriteAt(fp, 64, AddressOf(e0(0)), 128)
  Dim e1(128) As Byte
  TPutName(AddressOf(e1(0)), 0, "tokenizer/tokenizer.json")
  TPutU64(AddressOf(e1(0)), 64, 1024)
  TPutU64(AddressOf(e1(0)), 72, tjLen)
  TWriteAt(fp, 192, AddressOf(e1(0)), 128)
  TWriteAt(fp, 512, g_chatVocab, vjLen)
  TWriteAt(fp, 1024, g_chatTj, tjLen)
  Fclose(fp)
End Sub

' --- environment ---

' Pack + tokenizer + engine up. 0 = ready.
Private Function TSetup() As Integer
  TBuildChatPack()
  If PkOpen(g_packPath) <> PK_OK Then
    Return -1
  End If
  If TkLoadFromPack() <> TK_OK Then
    Return -1
  End If
  ChatInit()
  Dim argv(2) As Pointer
  argv(0) = g_mockPath
  argv(1) = 0
  If EngStart(g_mockPath, 0, AddressOf(argv(0)), g_logPath, 5000) <> ENG_OK Then
    Return -1
  End If
  Return 0
End Function

Private Sub TEnd()
  EngQuit()
End Sub

' --- request helpers ---

Private Function TRunChat(ByRef a As Arena, reqJson As Pointer, ByRef out As ChatOut) As Integer
  Dim doc As JsonDoc = JsonParse(ByRef a, reqJson)
  If Not doc.ok Then
    Return -99
  End If
  ChatCompletions(ByRef a, doc, doc.root, ByRef out)
  Return 0
End Function

' needle in buf[0..len): offset or -1.
Private Function TFindStr(buf As Pointer, len As Long, needle As Pointer) As Long
  If IsNull(buf) Or IsNull(needle) Then
    Return -1
  End If
  Dim nl As Long = 0
  While needle(nl) <> 0 Do
    nl = nl + 1
  End While
  If nl > len Then
    Return -1
  End If
  Dim i As Long = 0
  While (i + nl) <= len Do
    Dim hit As Boolean = True
    Dim j As Long = 0
    While j < nl Do
      If buf(i + j) <> needle(j) Then
        hit = False
        Break
      End If
      j = j + 1
    End While
    If hit Then
      Return i
    End If
    i = i + 1
  End While
  Return -1
End Function

' =============================================================================


' Every data event is valid JSON — the chunk structure, not just substrings.
Private Function TVerifyChunks(ByRef a As Arena, sse As Pointer, sseLen As Long) As Integer
  If IsNull(sse) Then
    Return -1
  End If
  Dim at As Long = 0
  Dim count As Integer = 0
  While True Do
    Dim rel As Long = TFindStr(PtrAdd(sse, at), sseLen - at, "data: ")
    If rel < 0 Then
      Return count
    End If
    at = at + rel + 6
    Dim le As Long = at
    While (le < sseLen) And (sse(le) <> 10) Do
      le = le + 1
    End While
    Dim plen As Long = le - at
    If (plen > 0) And (sse(at) = 123) Then
      ' a JSON chunk: it must parse
      Dim pb As Pointer = ArenaAllocBytes(ByRef a, plen + 1)
      If IsNull(pb) Then
        Return -1
      End If
      Dim j As Long = 0
      While j < plen Do
        pb(j) = sse(at + j)
        j = j + 1
      End While
      pb(plen) = 0
      Dim d As JsonDoc = JsonParse(ByRef a, pb)
      If Not d.ok Then
        Return -1
      End If
      count = count + 1
    End If
    at = le + 1
  End While
End Function

Test "chat: non-streaming reasoning + content"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim out As ChatOut
  ' the(20) </think>(6) hello(21) — the prompt's generation suffix already opened the block
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10}", ByRef out) = 0
  Assert out.status = 200
  Assert StrEq(out.contentType, "application/json")
  Dim doc2 As JsonDoc = JsonParse(ByRef a, out.body)
  Assert doc2.ok
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, doc2.root, "object"), ""), "chat.completion")
  Dim choices As Integer = JsonGet(ByRef doc2, doc2.root, "choices")
  Assert JsonKindOf(ByRef doc2, choices) = 6
  Assert JsonLen(ByRef doc2, choices) = 1
  Dim choice0 As Integer = JsonAt(ByRef doc2, choices, 0)
  Dim msg As Integer = JsonGet(ByRef doc2, choice0, "message")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, msg, "role"), ""), "assistant")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, msg, "reasoning_content"), ""), "the")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, msg, "content"), ""), "hello")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, choice0, "finish_reason"), ""), "stop")
  Dim usage As Integer = JsonGet(ByRef doc2, doc2.root, "usage")
  Assert JsonKindOf(ByRef doc2, usage) = 7
  Assert JsonAsLong(ByRef doc2, JsonGet(ByRef doc2, usage, "completion_tokens"), 0) = 3
  Dim ptok As Long = JsonAsLong(ByRef doc2, JsonGet(ByRef doc2, usage, "prompt_tokens"), 0)
  Assert ptok > 0
  Assert JsonAsLong(ByRef doc2, JsonGet(ByRef doc2, usage, "total_tokens"), 0) = ptok + Long(3)
  ' the chat id and the model name
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, doc2.root, "model"), ""), "qwen4")
  Dim cid As Pointer = JsonAsString(ByRef doc2, JsonGet(ByRef doc2, doc2.root, "id"), "")
  Assert TFindStr(cid, StrLen(cid), "chatcmpl-") = 0
  Assert StrLen(cid) = 33
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "chat: streaming SSE chunk sequence"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim out As ChatOut
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10, \"stream\": true}", ByRef out) = 0
  Assert out.status = 200
  Assert StrEq(out.contentType, "text/event-stream")
  Dim bl As Long = out.bodyLen
  ' the opening chunk: the role, an empty content
  Assert TFindStr(out.body, bl, "data: ") >= 0
  Assert TFindStr(out.body, bl, "\"object\": \"chat.completion.chunk\"") >= 0
  Assert TFindStr(out.body, bl, "\"role\": \"assistant\", \"content\": \"\"") >= 0
  ' the reasoning and content deltas
  Assert TFindStr(out.body, bl, "\"reasoning_content\": \"the\"") >= 0
  Assert TFindStr(out.body, bl, "\"content\": \"hello\"") >= 0
  ' the finish chunk with the usage on the chunk's top level
  Assert TFindStr(out.body, bl, "\"finish_reason\": \"stop\"}], \"usage\": {") >= 0
  Assert TFindStr(out.body, bl, "\"completion_tokens\": 3") >= 0
  ' the terminator
  Assert TFindStr(out.body, bl, "data: [DONE]") >= 0
  ' every data line is framed
  Assert TFindStr(out.body, bl, "\n\ndata: ") >= 0
  ' and every chunk parses as JSON
  Assert TVerifyChunks(ByRef a, out.body, bl) = 4
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "chat: streaming with include_usage ends in the usage-only chunk"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim out As ChatOut
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10, \"stream\": true, \"stream_options\": {\"include_usage\": true}}", ByRef out) = 0
  Assert out.status = 200
  Dim bl As Long = out.bodyLen
  ' the finish chunk carries usage: null; the usage-only chunk follows
  Assert TFindStr(out.body, bl, "\"finish_reason\": \"stop\"}]") >= 0
  Assert TFindStr(out.body, bl, "], \"usage\": null") >= 0
  Assert TFindStr(out.body, bl, "\"choices\": [], \"usage\": {") >= 0
  Assert TFindStr(out.body, bl, "data: [DONE]") >= 0
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "chat: tool call reply"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(8388608)
  Dim out As ChatOut
  ' <tool_call> \n <function= f > \n <parameter= a > \n 5 \n </parameter> \n </function> \n </tool_call>
  Dim req As Pointer = "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 7,13,11,17,12,13,14,18,12,13,19,13,15,13,16,13,8\"}], \"tools\": [{\"type\": \"function\", \"function\": {\"name\": \"f\", \"parameters\": {\"type\": \"object\", \"properties\": {\"a\": {\"type\": \"integer\"}}}}}], \"max_tokens\": 32}"
  Assert TRunChat(ByRef a, req, ByRef out) = 0
  Assert out.status = 200
  Dim doc2 As JsonDoc = JsonParse(ByRef a, out.body)
  Assert doc2.ok
  Dim choices As Integer = JsonGet(ByRef doc2, doc2.root, "choices")
  Dim choice0 As Integer = JsonAt(ByRef doc2, choices, 0)
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, choice0, "finish_reason"), ""), "tool_calls")
  Dim msg As Integer = JsonGet(ByRef doc2, choice0, "message")
  ' no content for a pure tool reply
  Assert JsonIsNull(ByRef doc2, JsonGet(ByRef doc2, msg, "content"))
  Dim tcs As Integer = JsonGet(ByRef doc2, msg, "tool_calls")
  Assert JsonKindOf(ByRef doc2, tcs) = 6
  Assert JsonLen(ByRef doc2, tcs) = 1
  Dim c0 As Integer = JsonAt(ByRef doc2, tcs, 0)
  Dim callId As Pointer = JsonAsString(ByRef doc2, JsonGet(ByRef doc2, c0, "id"), "")
  Assert TFindStr(callId, StrLen(callId), "call_") = 0
  Assert StrLen(callId) = 29
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, c0, "type"), ""), "function")
  Dim fn As Integer = JsonGet(ByRef doc2, c0, "function")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, fn, "name"), ""), "f")
  ' the arguments: the declared integer decodes, re-serialized python-style
  Dim args As Pointer = JsonAsString(ByRef doc2, JsonGet(ByRef doc2, fn, "arguments"), "")
  Assert StrEq(args, "{\"a\": 5}")
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "chat: 400 on invalid requests"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(2097152)
  Dim out As ChatOut
  Assert TRunChat(ByRef a, "{\"messages\": 5}", ByRef out) = 0
  Assert out.status = 400
  Assert StrEq(out.contentType, "application/json")
  Dim doc2 As JsonDoc = JsonParse(ByRef a, out.body)
  Assert doc2.ok
  Dim err As Integer = JsonGet(ByRef doc2, doc2.root, "error")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, err, "type"), ""), "invalid_request_error")
  Assert StrLen(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, err, "message"), "")) > 0
  ' a bad role too
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"wizard\", \"content\": \"x\"}]}", ByRef out) = 0
  Assert out.status = 400
  ' n other than 1
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"n\": 2}", ByRef out) = 0
  Assert out.status = 400
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "chat: engine ERR reads as 500 (mock overflow)"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(2097152)
  Dim out As ChatOut
  ' max_tokens 2000 > the mock's 1000 threshold: ERR context_overflow
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 2000}", ByRef out) = 0
  Assert out.status = 500
  Dim doc2 As JsonDoc = JsonParse(ByRef a, out.body)
  Assert doc2.ok
  Dim err As Integer = JsonGet(ByRef doc2, doc2.root, "error")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, err, "type"), ""), "server_error")
  ' the coded ERR reports the message after ": "
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, err, "message"), ""), "mock overflow")
  ' the engine stays usable after an ERR
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10}", ByRef out) = 0
  Assert out.status = 200
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "chat: sampling words and the clip word on the wire"
  Assert SetEnv("MOCK_ECHO_GENT", "1", True)
  Assert SetEnv("MOCK_OVERFLOW_ABOVE", "1000000", True)
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim out As ChatOut
  ' three sampling keys reach the GENT line
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10, \"temperature\": 0.7, \"top_p\": 0.9, \"seed\": 7}", ByRef out) = 0
  Assert out.status = 200
  Assert strcmp(EngInfoGet("gent_maxnew"), "10") = 0
  Assert strcmp(EngInfoGet("gent_clip"), "0") = 0
  Assert strcmp(EngInfoGet("gent_sam"), "3") = 0
  ' penalties: repetition 1.2 sends penalty_repeat + the default window
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10, \"repetition_penalty\": 1.2}", ByRef out) = 0
  Assert out.status = 200
  Assert strcmp(EngInfoGet("gent_sam"), "2") = 0
  ' unset max_tokens: the rest of the context, clipped
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}]}", ByRef out) = 0
  Assert out.status = 200
  Assert strcmp(EngInfoGet("gent_maxnew"), "4088") = 0
  Assert strcmp(EngInfoGet("gent_clip"), "1") = 0
  ArenaDestroy(ByRef a)
  TEnd()
  Assert UnsetEnv("MOCK_ECHO_GENT")
  Assert UnsetEnv("MOCK_OVERFLOW_ABOVE")
End Test

Test "chat: server sampling defaults merge (P0.6)"
  Assert SetEnv("MOCK_ECHO_GENT", "1", True)
  Assert SetEnv("MOCK_OVERFLOW_ABOVE", "1000000", True)
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim out As ChatOut
  ' a clean slate: a request that names no sampling rides no words
  ChatClearSampDefaults()
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10}", ByRef out) = 0
  Assert out.status = 200
  Assert strcmp(EngInfoGet("gent_samw"), "") = 0
  ' the config's defaults: repetition 1.01 + the 512-token window
  ChatSetSampDefault(6, 1.01)
  ChatSetSampDefault(7, 512.0)
  ' a request that names none takes the defaults
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10}", ByRef out) = 0
  Assert out.status = 200
  Assert strcmp(EngInfoGet("gent_samw"), "penalty_repeat=1.01,penalty_last_n=512") = 0
  ' the request's own repetition wins over the default's
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10, \"repetition_penalty\": 1.5}", ByRef out) = 0
  Assert out.status = 200
  Assert strcmp(EngInfoGet("gent_samw"), "penalty_repeat=1.5,penalty_last_n=512") = 0
  ' a greedy request (temperature 0) drops the defaults' penalties
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10, \"temperature\": 0}", ByRef out) = 0
  Assert out.status = 200
  Assert strcmp(EngInfoGet("gent_samw"), "") = 0
  ' a greedy request keeps its own penalty, on the default window
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10, \"temperature\": 0, \"repetition_penalty\": 1.2}", ByRef out) = 0
  Assert out.status = 200
  Assert strcmp(EngInfoGet("gent_samw"), "penalty_repeat=1.2,penalty_last_n=64") = 0
  ArenaDestroy(ByRef a)
  TEnd()
  ChatClearSampDefaults()
  Assert UnsetEnv("MOCK_ECHO_GENT")
  Assert UnsetEnv("MOCK_OVERFLOW_ABOVE")
End Test

' =============================================================================
' HTTP e2e through verbose-http
' =============================================================================

Private Function ChatHttpHandler(req As HttpRequest, ByRef conn As HttpConn) As Integer
  If strcmp(req.Path, "/v1/chat/completions") = 0 Then
    Dim a As Arena = ArenaCreate(4194304)
    Dim out As ChatOut
    ' the body aliases the read buffer: copy it, NUL-terminated
    Dim bodyCopy As Pointer = ArenaAllocBytes(ByRef a, req.BodyLen + 1)
    Dim bi As Long = 0
    While bi < req.BodyLen Do
      bodyCopy(bi) = req.Body(bi)
      bi = bi + 1
    End While
    bodyCopy(req.BodyLen) = 0
    Dim doc As JsonDoc = JsonParse(ByRef a, bodyCopy)
    If Not doc.ok Then
      conn.Status = 400
      HttpRespHeader(ByRef conn, "Content-Type", "application/json")
      HttpRespHeader(ByRef conn, "Content-Length", 52)
      HttpRespBody(ByRef conn, "{\"error\": {\"type\": \"invalid_request_error\", \"message\": \"send a JSON object\"}}", 52)
      HttpRespFinish(ByRef conn)
      ArenaDestroy(ByRef a)
      Return 0
    End If
    ChatCompletions(ByRef a, doc, doc.root, ByRef out)
    conn.Status = out.status
    HttpRespHeader(ByRef conn, "Content-Type", out.contentType)
    HttpRespContentLength(ByRef conn, out.bodyLen)
    HttpRespBody(ByRef conn, out.body, out.bodyLen)
    HttpRespFinish(ByRef conn)
    ArenaDestroy(ByRef a)
    Return 0
  End If
  conn.Status = 404
  HttpRespHeader(ByRef conn, "Content-Type", "application/json")
  HttpRespHeader(ByRef conn, "Content-Length", 26)
  HttpRespBody(ByRef conn, "{\"error\": {\"message\": \"not found\"}}", 26)
  HttpRespFinish(ByRef conn)
  Return 0
End Function

Private Function TStartChatServer() As Boolean
  HttpServerStop()
  Dim opts As HttpServerOptions
  opts.Host = "127.0.0.1"
  opts.Port = 0
  opts.Handler = AddressOf(ChatHttpHandler)
  opts.MaxBody = 4194304
  opts.ReadTimeoutMs = 30000
  Return HttpServerStart(ByRef opts)
End Function

Private Function TClientConnect(port As Integer) As Integer
  Dim sa(16) As Byte
  If Not SockBuildAddr4(AddressOf(sa(0)), port, "127.0.0.1") Then
    Return -1
  End If
  Dim fd As Integer = socket(HTTP_AF_INET, HTTP_SOCK_STREAM, HTTP_IPPROTO_TCP)
  If fd < 0 Then
    Return -1
  End If
  If connect(fd, AddressOf(sa(0)), 16) <> 0 Then
    close(fd)
    Return -1
  End If
  Return fd
End Function

Private Function TClientSend(fd As Integer, s As Pointer) As Boolean
  Dim n As Long = 0
  While s(n) <> 0 Do
    n = n + 1
  End While
  Return SockSendAll(fd, s, n)
End Function

' Read the response: headers to \r\n\r\n, then Content-Length bytes.
Private Function TReadHttp(fd As Integer, buf As Pointer, cap As Long) As Long
  Dim got As Long = 0
  ' headers
  While got < cap Do
    Dim r As Long = SockRecvSome(fd, PtrAdd(buf, got), 1)
    If r <= 0 Then
      Break
    End If
    got = got + r
    ' stop after \r\n\r\n
    If (got >= 4) And (buf(got - 4) = 13) And (buf(got - 3) = 10) And (buf(got - 2) = 13) And (buf(got - 1) = 10) Then
      Break
    End If
  End While
  If got <= 0 Then
    Return got
  End If
  ' find Content-Length in the headers
  Dim cl As Long = -1
  Dim i As Long = 0
  Dim pat As Pointer = "Content-Length: "
  While (i + 16) < got Do
    Dim hit As Boolean = True
    Dim j As Long = 0
    While j < 16 Do
      If buf(i + j) <> pat(j) Then
        hit = False
        Break
      End If
      j = j + 1
    End While
    If hit Then
      i = i + 16
      cl = 0
      While (i < got) And (buf(i) >= 48) And (buf(i) <= 57) Do
        cl = cl * Long(10) + Long(buf(i) - 48)
        i = i + 1
      End While
      Break
    End If
    i = i + 1
  End While
  If cl < 0 Then
    Return got
  End If
  ' the body
  While got < (Long(4) + cl) And got < cap Do
    Dim r2 As Long = SockRecvSome(fd, PtrAdd(buf, got), cap - got)
    If r2 <= 0 Then
      Break
    End If
    got = got + r2
  End While
  Return got
End Function

Test "chat: HTTP e2e — POST /v1/chat/completions"
  Assert TSetup() = 0
  Assert TStartChatServer()
  Dim port As Integer = HttpServerActualPort()
  Assert port > 0
  Dim fd As Integer = TClientConnect(port)
  Assert fd >= 0
  Dim body As Pointer = "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10}"
  Dim reqLine As Pointer = "POST /v1/chat/completions HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: "
  Dim bl As Long = Long(StrLen(body))
  ' build the request: line + body length + CRLFCRLF + body
  Dim preLen As Long = Long(StrLen(reqLine))
  Dim numBuf(24) As Byte
  Dim numLen As Long = 0
  Dim v As Long = bl
  If v = 0 Then
    numBuf(0) = 48
    numLen = 1
  Else
    While v > 0 Do
      numBuf(numLen) = Byte(48 + Integer(v Mod Long(10)))
      numLen = numLen + 1
      v = v / Long(10)
    End While
  End If
  ' reverse the digits
  Dim i As Integer = 0
  Dim half As Long = numLen / Long(2)
  While Long(i) < half Do
    Dim t As Byte = numBuf(i)
    numBuf(i) = numBuf(numLen - Long(1) - Long(i))
    numBuf(numLen - Long(1) - Long(i)) = t
    i = i + 1
  End While
  Dim total As Long = preLen + numLen + Long(6) + bl
  Dim raw As Pointer = Malloc(total + 1)
  Assert Not IsNull(raw)
  Dim pos As Long = 0
  While pos < preLen Do
    raw(pos) = reqLine(pos)
    pos = pos + 1
  End While
  Dim k As Integer = 0
  While Long(k) < numLen Do
    raw(pos) = numBuf(k)
    pos = pos + 1
    k = k + 1
  End While
  raw(pos) = 13
  raw(pos + 1) = 10
  raw(pos + 2) = 13
  raw(pos + 3) = 10
  pos = pos + 4
  k = 0
  While Long(k) < bl Do
    raw(pos) = body(k)
    pos = pos + 1
    k = k + 1
  End While
  raw(total) = 0
  Assert TClientSend(fd, raw)
  Dim buf(16384) As Byte
  Dim got As Long = TReadHttp(fd, AddressOf(buf(0)), 16384)
  close(fd)
  Free(raw)
  Assert got > 40
  Assert TFindStr(buf, got, "HTTP/1.1 200 OK") >= 0
  Assert TFindStr(buf, got, "Content-Type: application/json") >= 0
  Assert TFindStr(buf, got, "\"content\": \"hello\"") >= 0
  Assert TFindStr(buf, got, "\"reasoning_content\": \"the\"") >= 0
  HttpServerStop()
  TEnd()
End Test

Test "chat: usage counts the reasoning tokens"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim out As ChatOut
  ' the(20) </think>(6) hello(21): the(20) and the close mark are fed while
  ' the parser is reasoning (Python's thinking_n checks the state first)
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10}", ByRef out) = 0
  Assert out.status = 200
  Dim doc2 As JsonDoc = JsonParse(ByRef a, out.body)
  Assert doc2.ok
  Dim usage As Integer = JsonGet(ByRef doc2, doc2.root, "usage")
  Dim ctd As Integer = JsonGet(ByRef doc2, usage, "completion_tokens_details")
  Assert JsonAsLong(ByRef doc2, JsonGet(ByRef doc2, ctd, "reasoning_tokens"), -1) = 2
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "chat: the stop token emits no text"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim out As ChatOut
  ' the(20) </think>(6) hello(21) <|im_end|>(9): the engine stops on the stop
  ' token and nothing of it leaks into the reply (Python breaks before the
  ' detokenizer)
  Assert TRunChat(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21,9\"}], \"max_tokens\": 10}", ByRef out) = 0
  Assert out.status = 200
  Dim doc2 As JsonDoc = JsonParse(ByRef a, out.body)
  Assert doc2.ok
  Dim choice0 As Integer = JsonAt(ByRef doc2, JsonGet(ByRef doc2, doc2.root, "choices"), 0)
  Dim msg As Integer = JsonGet(ByRef doc2, choice0, "message")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, msg, "reasoning_content"), ""), "the")
  Assert StrEq(JsonAsString(ByRef doc2, JsonGet(ByRef doc2, msg, "content"), ""), "hello")
  Assert TFindStr(out.body, out.bodyLen, "<|im_end|>") < 0
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "chat: big tool-call arguments in the history survive"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim out As ChatOut
  ' A ~12 KiB tool-call argument on an assistant history message: JsonParse
  ' pre-allocates its node pool (~36x the string) into the args temp arena.
  ' The old fixed 256 KiB arena OOM-EXITED the whole server on exactly this
  ' request shape — every real conversation carries multi-KiB arguments and
  ' every request re-parses them.
  Dim pad(12002) As Byte
  Dim pi As Integer = 0
  While pi < 12000 Do
    pad(pi) = 49
    pi = pi + 1
  End While
  pad(12000) = 0
  Dim reqBuf(12600) As Byte
  snprintf(reqBuf, 12600, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}, {\"role\": \"assistant\", \"content\": \"\", \"tool_calls\": [{\"id\": \"c1\", \"type\": \"function\", \"function\": {\"name\": \"f\", \"arguments\": \"{\\\"pad\\\": \\\"%s\\\"}\"}}]}], \"max_tokens\": 10}", AddressOf(pad(0)))
  Assert TRunChat(ByRef a, AddressOf(reqBuf(0)), ByRef out) = 0
  Assert out.status = 200
  Assert TFindStr(out.body, out.bodyLen, "\"content\": \"hello\"") >= 0
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Private Sub TCopy(buf As Pointer, ByRef pos As Long, lit As Pointer)
  Dim i As Integer = 0
  Dim n As Integer = Integer(StrLen(lit))
  While i < n Do
    buf(pos) = lit(i)
    pos = pos + 1
    i = i + 1
  End While
End Sub

Private Function TBuildBigRequest(n As Integer) As Pointer
  ' n messages: n-1 filler user turns, the last one carrying the MOCKTOK
  ' script, so the mock answers deterministically
  Dim buf As Pointer = Malloc(20000)
  If IsNull(buf) Then
    Return 0
  End If
  Dim pos As Long = 0
  TCopy(buf, ByRef pos, "{\"messages\": [")
  Dim k As Integer = 0
  While k < (n - 1) Do
    TCopy(buf, ByRef pos, "{\"role\": \"user\", \"content\": \"m\"}, ")
    k = k + 1
  End While
  TCopy(buf, ByRef pos, "{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10}")
  buf(pos) = 0
  Return buf
End Function

Test "chat: conversations past the old 256-message cap are served"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(8388608)
  Dim out As ChatOut
  ' 300 messages: the old REQ_MAX_MSGS/CQ4_MAX_MSGS (256) refused this with
  ' "too many messages" — a real long-running agent session crossed the cap
  ' mid-edit and the server answered 400 while python (no cap) kept serving.
  Dim req As Pointer = TBuildBigRequest(300)
  If IsNull(req) Then
    ArenaDestroy(ByRef a)
    Assert False, "req alloc"
  End If
  Assert TRunChat(ByRef a, req, ByRef out) = 0
  Assert out.status = 200
  Assert TFindStr(out.body, out.bodyLen, "\"content\": \"hello\"") >= 0
  Free(req)
  ArenaDestroy(ByRef a)
  TEnd()
End Test
