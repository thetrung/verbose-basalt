' verbose-basalt streaming test suite (M2d).
'
' The incremental reply parser against the single pass (the cut-invariance
' contract: any cut of the reply, fed chunk by chunk and finished, yields
' the same reasoning/content/calls), the streaming pipeline end to end
' against the mock engine (the SSE payloads the HTTP layer would frame),
' a character split across two tokens, and the engine's STOP ending a
' decode early.

Include "chat.vb"
Include "../../verbose-lang/tests/harness.vb"

Private Static g_packPath As Pointer = "/tmp/vb_stream_test.basalt"
Private Static g_mockPath As Pointer = "tests/mock/mock_engine"
Private Static g_logPath As Pointer = "/tmp/vb_basalt_stream_mock.log"

' The vocab: test_chat's, plus the two tokens a split character is written
' from ("â" = byte 0xE2 and "Ĥ¬" = bytes 0x82 0xAC: together the euro sign).
Private Static g_svocab As Pointer = "{\"t\": 0, \"h\": 1, \"e\": 2, \"l\": 3, \"o\": 4, \"<think>\": 5, \"</think>\": 6, \"<tool_call>\": 7, \"</tool_call>\": 8, \"<|im_end|>\": 9, \"<|endoftext|>\": 10, \"<function=\": 11, \">\": 12, \"Ċ\": 13, \"<parameter=\": 14, \"</parameter>\": 15, \"</function>\": 16, \"f\": 17, \"a\": 18, \"5\": 19, \"the\": 20, \"hello\": 21, \"â\": 22, \"Ĥ¬\": 23}"
Private Static g_stj As Pointer = "{\"model\": \"gpt2\", \"pre\": \"qwen4\", \"vocab_size\": 24}"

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
  While name(i) <> 0 Do
    buf(pos + i) = name(i)
    i = i + 1
  End While
End Sub

Private Sub TWriteAt(fp As Pointer, offset As Long, data As Pointer, n As Long)
  Fseek(fp, offset, 0)
  Fwrite(data, 1, n, fp)
End Sub

Private Sub TBuildPack()
  Dim fp As Pointer = Fopen(g_packPath, "wb")
  Dim vjLen As Long = Long(StrLen(g_svocab))
  Dim tjLen As Long = Long(StrLen(g_stj))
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
  TWriteAt(fp, 512, g_svocab, vjLen)
  TWriteAt(fp, 1024, g_stj, tjLen)
  Fclose(fp)
End Sub

Private Function TSetup() As Integer
  TBuildPack()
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

' =============================================================================
' The cut-invariance harness: the stream parser vs the single pass
' =============================================================================

Private Static g_tReason As Pointer = 0     ' the collected reasoning text
Private Static g_tReasonLen As Integer = 0
Private Static g_tContent As Pointer = 0
Private Static g_tContentLen As Integer = 0
Private Static g_tCalls As Pointer = 0      ' the collected call summary
Private Static g_tCallsLen As Integer = 0

Private Sub TResetCollectors()
  If IsNull(g_tReason) Then
    g_tReason = Malloc(65536)
  End If
  If IsNull(g_tContent) Then
    g_tContent = Malloc(65536)
  End If
  If IsNull(g_tCalls) Then
    g_tCalls = Malloc(65536)
  End If
  g_tReasonLen = 0
  g_tContentLen = 0
  g_tCallsLen = 0
End Sub

Private Sub TTermCollectors()
  If Not IsNull(g_tReason) Then
    g_tReason(g_tReasonLen) = 0
  End If
  If Not IsNull(g_tContent) Then
    g_tContent(g_tContentLen) = 0
  End If
  If Not IsNull(g_tCalls) Then
    g_tCalls(g_tCallsLen) = 0
  End If
End Sub

Private Sub TPutAt(ByRef buf As Pointer, ByRef blen As Integer, src As Pointer, n As Integer)
  If n <= 0 Then
    Return
  End If
  If (blen + n) > 60000 Then
    Return
  End If
  Dim k As Integer = 0
  While k < n Do
    buf(blen + k) = src(k)
    k = k + 1
  End While
  blen = blen + n
End Sub

' One call's summary: name | key=kind ; ... (the pool's accessors; a kind-5
' value carries its text).
Private Sub TSumCall(ci As Integer)
  Dim nm As Pointer = CQ4ParseCallName(ci)
  If IsNull(nm) Then
    nm = ""
  End If
  TPutAt(ByRef g_tCalls, ByRef g_tCallsLen, nm, StrLen(nm))
  TPutAt(ByRef g_tCalls, ByRef g_tCallsLen, "|", 1)
  Dim na As Integer = CQ4ParseCallArgCount(ci)
  Dim j As Integer = 0
  While j < na Do
    Dim key As Pointer = CQ4ParseCallArgKey(ci, j)
    If IsNull(key) Then
      key = ""
    End If
    TPutAt(ByRef g_tCalls, ByRef g_tCallsLen, key, StrLen(key))
    TPutAt(ByRef g_tCalls, ByRef g_tCallsLen, "=", 1)
    Dim kind As Integer = CQ4ParseCallArgKind(ci, j)
    Dim kb(4) As Byte
    kb(0) = Byte(48 + Integer(kind))
    TPutAt(ByRef g_tCalls, ByRef g_tCallsLen, AddressOf(kb(0)), 1)
    If kind = 5 Then
      Dim st As Pointer = CQ4ParseCallArgStr(ci, j)
      If IsNull(st) Then
        st = ""
      End If
      TPutAt(ByRef g_tCalls, ByRef g_tCallsLen, st, StrLen(st))
    End If
    TPutAt(ByRef g_tCalls, ByRef g_tCallsLen, ";", 1)
    j = j + 1
  End While
End Sub

' The stream run: reset, feed the text in cutSize chunks (collecting the
' events after each), finish. The results land in the g_t* collectors.
Private Function TStreamRun(text As Pointer, textLen As Integer, thinking As Integer, cutSize As Integer) As Integer
  TResetCollectors()
  If IsNull(g_tReason) Or IsNull(g_tContent) Or IsNull(g_tCalls) Then
    Return -1
  End If
  Dim noTools As JsonDoc
  If CQ4StreamReset(thinking, noTools, -1) <> CQ4_OK Then
    Return -1
  End If
  Dim rc As Integer = 0
  Dim off As Integer = 0
  While (off < textLen) And (rc = 0) Do
    Dim cs As Integer = cutSize
    If (off + cs) > textLen Then
      cs = textLen - off
    End If
    rc = CQ4StreamFeed(PtrAdd(text, off), cs, 0)
    If rc = CQ4_OK Then
      rc = TDrainEvents()
    End If
    off = off + cs
  End While
  If rc = CQ4_OK Then
    rc = CQ4StreamFeed(0, 0, 1)
    If rc = CQ4_OK Then
      rc = TDrainEvents()
    End If
  End If
  TTermCollectors()
  Return rc
End Function

' The queued parser events into the collectors.
Private Function TDrainEvents() As Integer
  Dim ec As Integer = CQ4StreamEventCount()
  Dim i As Integer = 0
  While i < ec Do
    Dim kind As Integer = CQ4StreamEventKind(i)
    If kind = 0 Then
      Dim t As Pointer = CQ4StreamEventText(i)
      If IsNull(t) Then
        t = ""
      End If
      TPutAt(ByRef g_tReason, ByRef g_tReasonLen, t, StrLen(t))
    End If
    If kind = 1 Then
      Dim t2 As Pointer = CQ4StreamEventText(i)
      If IsNull(t2) Then
        t2 = ""
      End If
      TPutAt(ByRef g_tContent, ByRef g_tContentLen, t2, StrLen(t2))
    End If
    If kind = 2 Then
      TSumCall(CQ4StreamEventCall(i))
    End If
    i = i + 1
  End While
  CQ4StreamEventsClear()
  Return CQ4_OK
End Function

' The single pass over the same text into the same collectors.
Private Function TSingleRun(text As Pointer, textLen As Integer, thinking As Integer) As Integer
  TResetCollectors()
  Dim noTools As JsonDoc
  CQ4ParseReset(thinking, noTools, -1)
  Dim rc As Integer = CQ4ParseReply(text)
  If rc <> CQ4_OK Then
    TTermCollectors()
    Return rc
  End If
  Dim r As Pointer = CQ4ParseReasoning()
  If IsNull(r) Then
    r = ""
  End If
  TPutAt(ByRef g_tReason, ByRef g_tReasonLen, r, StrLen(r))
  Dim c As Pointer = CQ4ParseContent()
  If IsNull(c) Then
    c = ""
  End If
  TPutAt(ByRef g_tContent, ByRef g_tContentLen, c, StrLen(c))
  Dim ci As Integer = 0
  While ci < CQ4ParseCallCount() Do
    TSumCall(ci)
    ci = ci + 1
  End While
  TTermCollectors()
  Return CQ4_OK
End Function

' --- reply-text building ---

Private Function TStrLen(p As Pointer) As Integer
  Dim n As Integer = 0
  If Not IsNull(p) Then
    While p(n) <> 0 Do
      n = n + 1
    End While
  End If
  Return n
End Function

Private Sub TPutMark(buf As Pointer, ByRef pos As Integer, last As Integer)
  buf(pos) = 243
  buf(pos + 1) = 176
  buf(pos + 2) = 184
  buf(pos + 3) = Byte(last)
  pos = pos + 4
End Sub

Private Sub TPutS(buf As Pointer, ByRef pos As Integer, s As Pointer)
  Dim i As Integer = 0
  While s(i) <> 0 Do
    buf(pos + i) = s(i)
    i = i + 1
  End While
  pos = pos + i
End Sub

' =============================================================================

Test "stream: cut invariance — reasoning, content, a call"
  Dim cuts(6) As Integer = (1, 2, 3, 5, 7, 64)
  Dim ci As Integer = 0
  While ci < 6 Do
    Dim cut As Integer = cuts(ci)
    Dim text(4096) As Byte
    Dim pos As Integer = 0
    ' a. reasoning -> think close -> content
    pos = 0
    TPutS(AddressOf(text(0)), ByRef pos, "The sky is blue.")
    TPutMark(AddressOf(text(0)), ByRef pos, 130)
    TPutS(AddressOf(text(0)), ByRef pos, "It is blue.")
    text(pos) = 0
    Assert TStreamRun(AddressOf(text(0)), pos, 1, cut) = 0
    Assert StrEq(g_tReason, "The sky is blue.")
    Assert StrEq(g_tContent, "It is blue.")
    Assert g_tCallsLen = 0
    Assert TSingleRun(AddressOf(text(0)), pos, 1) = 0
    Assert StrEq(g_tReason, "The sky is blue.")
    Assert StrEq(g_tContent, "It is blue.")
    ' b. content -> a call -> content (the think close first: thinking=1
    '    starts in the reasoning)
    pos = 0
    TPutMark(AddressOf(text(0)), ByRef pos, 130)
    TPutS(AddressOf(text(0)), ByRef pos, "Sure.")
    TPutMark(AddressOf(text(0)), ByRef pos, 136)
    TPutS(AddressOf(text(0)), ByRef pos, "\n<function=f>\n<parameter=a>\n5\n</parameter>\n</function>")
    TPutMark(AddressOf(text(0)), ByRef pos, 135)
    TPutS(AddressOf(text(0)), ByRef pos, " done.")
    text(pos) = 0
    Assert TStreamRun(AddressOf(text(0)), pos, 1, cut) = 0
    Assert StrEq(g_tReason, "")
    Assert StrEq(g_tContent, "Sure. done.")
    Assert StrEq(g_tCalls, "f|a=3;")
    Assert TSingleRun(AddressOf(text(0)), pos, 1) = 0
    Assert StrEq(g_tReason, "")
    Assert StrEq(g_tContent, "Sure. done.")
    Assert StrEq(g_tCalls, "f|a=3;")
    ' c. a call inside the thinking ends it
    pos = 0
    TPutS(AddressOf(text(0)), ByRef pos, "let me \n")
    TPutMark(AddressOf(text(0)), ByRef pos, 136)
    TPutS(AddressOf(text(0)), ByRef pos, "<function=f>\n<parameter=a>\n5\n</parameter>\n</function>")
    TPutMark(AddressOf(text(0)), ByRef pos, 135)
    TPutS(AddressOf(text(0)), ByRef pos, " more thinking")
    TPutMark(AddressOf(text(0)), ByRef pos, 130)
    TPutS(AddressOf(text(0)), ByRef pos, "\nanswer")
    text(pos) = 0
    Assert TStreamRun(AddressOf(text(0)), pos, 1, cut) = 0
    Assert StrEq(g_tReason, "let me \n more thinking")
    Assert StrEq(g_tContent, "\nanswer")
    Assert StrEq(g_tCalls, "f|a=3;")
    Assert TSingleRun(AddressOf(text(0)), pos, 1) = 0
    Assert StrEq(g_tReason, "let me \n more thinking")
    Assert StrEq(g_tContent, "\nanswer")
    Assert StrEq(g_tCalls, "f|a=3;")
    ci = ci + 1
  End While
End Test

Test "stream: cut invariance — the holds and the failures"
  Dim cuts2(3) As Integer = (1, 5, 64)
  Dim ci2 As Integer = 0
  While ci2 < 3 Do
    Dim cut As Integer = cuts2(ci2)
    Dim text(4096) As Byte
    Dim pos As Integer = 0
    ' d. an opener at a line start whose name never arrives (the hold):
    '    at the finish it is text the model writes about
    pos = 0
    TPutS(AddressOf(text(0)), ByRef pos, "x\n")
    TPutMark(AddressOf(text(0)), ByRef pos, 136)
    TPutS(AddressOf(text(0)), ByRef pos, "\n<func")
    text(pos) = 0
    Assert TStreamRun(AddressOf(text(0)), pos, 1, cut) = 0
    Assert StrEq(g_tReason, "x\n<tool_call>\n<func")
    Assert StrEq(g_tContent, "")
    Assert TSingleRun(AddressOf(text(0)), pos, 1) = 0
    Assert StrEq(g_tReason, "x\n<tool_call>\n<func")
    Assert StrEq(g_tContent, "")
    ' e. a call that does not parse is text (the think close first: the
    '    content-state opener always opens the call)
    pos = 0
    TPutMark(AddressOf(text(0)), ByRef pos, 130)
    TPutS(AddressOf(text(0)), ByRef pos, "x")
    TPutMark(AddressOf(text(0)), ByRef pos, 136)
    TPutS(AddressOf(text(0)), ByRef pos, "garbage")
    TPutMark(AddressOf(text(0)), ByRef pos, 135)
    TPutS(AddressOf(text(0)), ByRef pos, "y")
    text(pos) = 0
    Assert TStreamRun(AddressOf(text(0)), pos, 1, cut) = 0
    Assert StrEq(g_tReason, "")
    Assert StrEq(g_tContent, "x<tool_call>garbage</tool_call>y")
    Assert TSingleRun(AddressOf(text(0)), pos, 1) = 0
    Assert StrEq(g_tReason, "")
    Assert StrEq(g_tContent, "x<tool_call>garbage</tool_call>y")
    ' f. an unterminated call becomes content at the finish
    pos = 0
    TPutMark(AddressOf(text(0)), ByRef pos, 130)
    TPutS(AddressOf(text(0)), ByRef pos, "z")
    TPutMark(AddressOf(text(0)), ByRef pos, 136)
    TPutS(AddressOf(text(0)), ByRef pos, "<function=f\n<parameter=a\n1")
    text(pos) = 0
    Assert TStreamRun(AddressOf(text(0)), pos, 1, cut) = 0
    Assert StrEq(g_tReason, "")
    Assert StrEq(g_tContent, "z<tool_call><function=f\n<parameter=a\n1")
    Assert TSingleRun(AddressOf(text(0)), pos, 1) = 0
    Assert StrEq(g_tReason, "")
    Assert StrEq(g_tContent, "z<tool_call><function=f\n<parameter=a\n1")
    ' g. an opener mid-line in the thinking is text
    pos = 0
    TPutS(AddressOf(text(0)), ByRef pos, "he said ")
    TPutMark(AddressOf(text(0)), ByRef pos, 136)
    TPutS(AddressOf(text(0)), ByRef pos, " hi there")
    text(pos) = 0
    Assert TStreamRun(AddressOf(text(0)), pos, 1, cut) = 0
    Assert StrEq(g_tReason, "he said <tool_call> hi there")
    Assert StrEq(g_tContent, "")
    Assert TSingleRun(AddressOf(text(0)), pos, 1) = 0
    Assert StrEq(g_tReason, "he said <tool_call> hi there")
    Assert StrEq(g_tContent, "")
    ci2 = ci2 + 1
  End While
End Test

Test "stream: thinking off — content straight away"
  Dim text(4096) As Byte
  Dim pos As Integer = 0
  pos = 0
  TPutS(AddressOf(text(0)), ByRef pos, "Sure.")
  TPutMark(AddressOf(text(0)), ByRef pos, 136)
  TPutS(AddressOf(text(0)), ByRef pos, "\n<function=f>\n<parameter=a>\n5\n</parameter>\n</function>")
  TPutMark(AddressOf(text(0)), ByRef pos, 135)
  TPutS(AddressOf(text(0)), ByRef pos, " done.")
  text(pos) = 0
  Assert TStreamRun(AddressOf(text(0)), pos, 0, 3) = 0
  Assert StrEq(g_tReason, "")
  Assert StrEq(g_tContent, "Sure. done.")
  Assert StrEq(g_tCalls, "f|a=3;")
  Assert TSingleRun(AddressOf(text(0)), pos, 0) = 0
  Assert StrEq(g_tReason, "")
  Assert StrEq(g_tContent, "Sure. done.")
  Assert StrEq(g_tCalls, "f|a=3;")
End Test

' =============================================================================
' The pipeline against the mock engine
' =============================================================================

' One streaming request through the driver: the events out, concatenated.
' The caller frees the buffer. 0 = the run completed.
Private Function TSRunStream(ByRef a As Arena, reqJson As Pointer, ByRef sseBuf As Pointer) As Integer
  Dim doc As JsonDoc = JsonParse(ByRef a, reqJson)
  If Not doc.ok Then
    Return -99
  End If
  Dim out As ChatOut
  If ChatStreamBegin(ByRef a, doc, doc.root, ByRef out) <> 0 Then
    Return -1  ' Begin cleaned up and released the gate
  End If
  If Not EngIsReady() Then
    ChatStreamEnd()
    Return -2
  End If
  Dim genRc As Integer = ChatStreamRun(0, 0)
  If genRc <> ENG_GEN_DONE Then
    ChatStreamEnd()
    Return -3
  End If
  If ChatStreamFinal() < 0 Then
    ChatStreamDrain()
    ChatStreamEnd()
    Return -4
  End If
  ' the queued payloads, concatenated
  Dim n As Integer = ChatStreamEventCount()
  Dim total As Long = 0
  Dim i As Integer = 0
  While i < n Do
    Dim dp As Pointer = 0
    Dim dl As Long = 0
    ChatStreamEvent(i, ByRef dp, ByRef dl)
    total = total + dl
    i = i + 1
  End While
  sseBuf = Malloc(total + 1)
  If IsNull(sseBuf) Then
    ChatStreamDrain()
    ChatStreamEnd()
    Return -5
  End If
  Dim at As Long = 0
  i = 0
  While i < n Do
    Dim dp2 As Pointer = 0
    Dim dl2 As Long = 0
    ChatStreamEvent(i, ByRef dp2, ByRef dl2)
    Dim k As Long = 0
    While k < dl2 Do
      sseBuf(at + k) = dp2(k)
      k = k + 1
    End While
    at = at + dl2
    i = i + 1
  End While
  sseBuf(at) = 0
  ChatStreamDrain()
  ChatStreamEnd()
  Return 0
End Function

Test "stream: pipeline — the SSE payloads end to end"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim sse As Pointer = 0
  Assert TSRunStream(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10, \"stream\": true}", ByRef sse) = 0
  Dim sl As Long = Long(StrLen(sse))
  ' the role chunk first
  Assert TFindStr(sse, sl, "\"role\": \"assistant\", \"content\": \"\"") >= 0
  ' the deltas
  Assert TFindStr(sse, sl, "\"reasoning_content\": \"the\"") >= 0
  Assert TFindStr(sse, sl, "\"content\": \"hello\"") >= 0
  ' the finish chunk: the usage on the chunk's top level
  ' (openai.py's shape), then the terminator
  Assert TFindStr(sse, sl, "\"finish_reason\": \"stop\"}], \"usage\": {") >= 0
  Assert TFindStr(sse, sl, "\"completion_tokens\": 3") >= 0
  Assert TFindStr(sse, sl, "data: [DONE]") >= 0
  ' every payload is a framed data event, and every chunk parses
  Assert TFindStr(sse, sl, "data: {\"id\": \"chatcmpl-") >= 0
  Assert TVerifyChunks(ByRef a, sse, sl) = 4
  Free(sse)
  ' the batch answer agrees
  Dim out As ChatOut
  Dim doc As JsonDoc = JsonParse(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10}")
  ChatCompletions(ByRef a, doc, doc.root, ByRef out)
  Assert out.status = 200
  Assert TFindStr(out.body, out.bodyLen, "\"reasoning_content\": \"the\"") >= 0
  Assert TFindStr(out.body, out.bodyLen, "\"content\": \"hello\"") >= 0
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "stream: pipeline — a tool call finishes as tool_calls"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim sse As Pointer = 0
  ' <tool_call> Ċ <function= f > Ċ <parameter= a > Ċ 5 Ċ </parameter > Ċ </function > Ċ </tool_call>
  Assert TSRunStream(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 7,13,11,17,12,13,14,18,12,13,19,13,15,13,16,13,8\"}], \"max_tokens\": 32, \"stream\": true}", ByRef sse) = 0
  Dim sl2 As Long = Long(StrLen(sse))
  Assert TFindStr(sse, sl2, "\"tool_calls\": [{\"index\": 0, \"id\": \"call_") >= 0
  Assert TFindStr(sse, sl2, "\"name\": \"f\"") >= 0
  ' arguments is a JSON STRING (OpenAI's shape — openai.py json.dumps):
  ' the raw object text failed the client schema and killed streamed calls
  Assert TFindStr(sse, sl2, "\"arguments\": \"{\\\"a\\\": 5}\"") >= 0
  Assert TFindStr(sse, sl2, "\"finish_reason\": \"tool_calls\"") >= 0
  Free(sse)
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "stream: pipeline — include_usage ends in the usage-only chunk"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim sse As Pointer = 0
  Assert TSRunStream(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 21\"}], \"max_tokens\": 10, \"enable_thinking\": false, \"stream\": true, \"stream_options\": {\"include_usage\": true}}", ByRef sse) = 0
  Dim sl3 As Long = Long(StrLen(sse))
  Assert TFindStr(sse, sl3, "\"content\": \"hello\"") >= 0
  ' the finish chunk carries no usage; the usage-only chunk does
  Assert TFindStr(sse, sl3, "\"finish_reason\": \"stop\"}], \"usage\": null") >= 0
  Assert TFindStr(sse, sl3, "\"choices\": [], \"usage\": {\"prompt_tokens\":") >= 0
  Free(sse)
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "stream: pipeline — a character split across two tokens"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim sse As Pointer = 0
  ' â (byte 0xE2) then Ĥ¬ (bytes 0x82 0xAC): the euro sign, held whole
  Assert TSRunStream(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 22,23\"}], \"max_tokens\": 10, \"enable_thinking\": false, \"stream\": true}", ByRef sse) = 0
  Dim sl4 As Long = Long(StrLen(sse))
  Assert TFindStr(sse, sl4, "\"content\": \"€\"") >= 0
  Free(sse)
  ArenaDestroy(ByRef a)
  TEnd()
End Test

' =============================================================================
' STOP: the engine ends a decode early
' =============================================================================

Private Static g_stopTicks As Integer = 0
Private Static g_stopToks As Integer = 0

Private Function TStopPump(arg As Pointer) As Integer
  g_stopTicks = g_stopTicks + 1
  If g_stopTicks = 3 Then
    EngStopRequest()
  End If
  Return 0
End Function

Private Function TStopTokCb(kind As Integer, data As Pointer, dataLen As Long) As Integer
  If kind = 1 Then
    g_stopToks = g_stopToks + 1
  End If
  Return 0
End Function

Test "stream: STOP ends the decode early"
  Assert TSetup() = 0
  ' 200 tokens of id 20, 20 ms apart: without a STOP this runs 4 s
  Dim sbuf(1200) As Byte
  Dim sp As Integer = 0
  Dim pre As Pointer = "MOCKTOK "
  Dim pi As Integer = 0
  While pi < 8 Do
    sbuf(sp + pi) = pre(pi)
    pi = pi + 1
  End While
  sp = 8
  Dim si As Integer = 0
  While si < 200 Do
    If si > 0 Then
      sbuf(sp) = 44
      sp = sp + 1
    End If
    sbuf(sp) = 50
    sbuf(sp + 1) = 48
    sp = sp + 2
    si = si + 1
  End While
  g_stopTicks = 0
  g_stopToks = 0
  Dim opts As EngGenOpts
  opts.maxNew = 200
  opts.samplingWords = 0
  opts.clip = 0
  opts.plainStarts = 0
  opts.plainEnds = 0
  opts.plainCount = 0
  opts.cuts = 0
  opts.cutCount = 0
  Dim rc As Integer = EngGenerateExPump(opts, AddressOf(sbuf(0)), Long(sp), AddressOf(TStopTokCb), AddressOf(TStopPump), 0)
  Assert rc = ENG_GEN_DONE
  ' the pump stopped the decode at its third tick (~60 ms of a 4 s reply)
  Assert g_stopToks >= 1
  Assert g_stopToks < 60
  TEnd()
End Test

Test "stream: usage counts the reasoning tokens"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim sse As Pointer = 0
  Assert TSRunStream(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10, \"stream\": true}", ByRef sse) = 0
  Dim sl As Long = Long(StrLen(sse))
  ' the(20) and the close mark(6) are fed while the parser is reasoning —
  ' Python's thinking_n checks the state before each feed, so both count
  Assert TFindStr(sse, sl, "\"reasoning_tokens\": 2") >= 0
  Free(sse)
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "stream: the stop token emits no text"
  Assert TSetup() = 0
  Dim a As Arena = ArenaCreate(4194304)
  Dim sse As Pointer = 0
  Assert TSRunStream(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21,9\"}], \"max_tokens\": 10, \"stream\": true}", ByRef sse) = 0
  Dim sl As Long = Long(StrLen(sse))
  Assert TFindStr(sse, sl, "\"content\": \"hello\"") >= 0
  Assert TFindStr(sse, sl, "<|im_end|>") < 0
  Free(sse)
  ArenaDestroy(ByRef a)
  TEnd()
End Test
