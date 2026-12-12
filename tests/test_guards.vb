' verbose-basalt thinking-guard test suite (GUARDS.md M1).
'
' The loop breakers against the mock engine, end to end through the SSE
' payloads: a repeated-token run and the code-block cap each STOP the
' engine mid-decode, drop the unread tokens, write the think-close, and
' finish the stream "length"; the normal reply is untouched; the guards
' off means off. The mock scripts its reply ids with the MOCKTOK marker
' (tests/mock/mock_engine.vb, 64 ids max).

Include "chat.vb"
Include "../../verbose-lang/tests/harness.vb"

Private Static g_packPath As Pointer = "/tmp/vb_guards_test.basalt"
Private Static g_mockPath As Pointer = "tests/mock/mock_engine"
Private Static g_logPath As Pointer = "/tmp/vb_basalt_guards_mock.log"

' The vocab: test_stream's, plus the fence-test tokens ("```", "x", "js").
Private Static g_svocab As Pointer = "{\"t\": 0, \"h\": 1, \"e\": 2, \"l\": 3, \"o\": 4, \"<think>\": 5, \"</think>\": 6, \"<tool_call>\": 7, \"</tool_call>\": 8, \"<|im_end|>\": 9, \"<|endoftext|>\": 10, \"<function=\": 11, \">\": 12, \"Ċ\": 13, \"<parameter=\": 14, \"</parameter}\": 15, \"</function}\": 16, \"f\": 17, \"a\": 18, \"5\": 19, \"the\": 20, \"hello\": 21, \"â\": 22, \"Ĥ¬\": 23, \"```\": 24, \"x\": 25, \"js\": 26}"
Private Static g_stj As Pointer = "{\"model\": \"gpt2\", \"pre\": \"qwen4\", \"vocab_size\": 27}"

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
  fseek(fp, offset, 0)
  fwrite(data, 1, n, fp)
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
  fclose(fp)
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

' Copy s at dst[pos]; return the new pos.
Private Function TCopyAt(dst As Pointer, pos As Integer, s As Pointer) As Integer
  Dim i As Integer = 0
  While s(i) <> 0 Do
    dst(pos + i) = s(i)
    i = i + 1
  End While
  Return pos + i
End Function

' Append the decimal digits of a non-negative Integer at dst[pos].

' --- the scripted request: the MOCKTOK marker over the given ids, wrapped
' in the chat body the stream route takes. ---

' Write one id as decimal digits at dst[pos].
Private Function TIdText(dst As Pointer, pos As Integer, v As Long) As Integer
  If v = 13 Then
    Return TCopyAt(dst, pos, "13")
  End If
  If v = 17 Then
    Return TCopyAt(dst, pos, "17")
  End If
  If v = 24 Then
    Return TCopyAt(dst, pos, "24")
  End If
  If v = 25 Then
    Return TCopyAt(dst, pos, "25")
  End If
  If v = 26 Then
    Return TCopyAt(dst, pos, "26")
  End If
  Return TCopyAt(dst, pos, "0")
End Function

Private Static g_req(600) As Byte

' The request JSON over ids[0..count): {"messages": [{"role": "user",
' "content": "MOCKTOK i,i,..."}], "max_tokens": 100, "stream": true}.
' extra (nullable) rides after "stream": true — a request field the test
' needs (the budget tests use thinking.budget_tokens).
Private Function TBuildReqX(ids As Pointer, count As Integer, extra As Pointer) As Pointer
  Dim sp As Integer = 0
  sp = TCopyAt(AddressOf(g_req(0)), sp, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK ")
  Dim i As Integer = 0
  While i < count Do
    If i > 0 Then
      g_req(sp) = 44
      sp = sp + 1
    End If
    sp = TIdText(AddressOf(g_req(0)), sp, PtrRead(PtrAdd(ids, Long(i) * 8), Long))
    i = i + 1
  End While
  sp = TCopyAt(AddressOf(g_req(0)), sp, "\"}], \"max_tokens\": 100, \"stream\": true")
  If Not IsNull(extra) Then
    sp = TCopyAt(AddressOf(g_req(0)), sp, extra)
  End If
  g_req(sp) = 125
  sp = sp + 1
  g_req(sp) = 0
  Return AddressOf(g_req(0))
End Function

Private Function TBuildReq(ids As Pointer, count As Integer) As Pointer
  Return TBuildReqX(ids, count, 0)
End Function

' --- the driven stream: the pump ticks ChatStreamPump (as the HTTP layer's
' ServePumpCb does), so a guard can STOP the engine mid-decode ---

Private Function TGuardPump(arg As Pointer) As Integer
  Return ChatStreamPump()
End Function

Private Function TSRunStreamPump(ByRef a As Arena, reqJson As Pointer, ByRef sseBuf As Pointer) As Integer
  Dim doc As JsonDoc = JsonParse(ByRef a, reqJson)
  If Not doc.ok Then
    Return -99
  End If
  Dim out As ChatOut
  If ChatStreamBegin(ByRef a, doc, doc.root, ByRef out) <> 0 Then
    Return -1
  End If
  If Not EngIsReady() Then
    ChatStreamEnd()
    Return -2
  End If
  Dim genRc As Integer = ChatStreamRun(AddressOf(TGuardPump), 0)
  If genRc <> ENG_GEN_DONE Then
    ChatStreamEnd()
    Return -3
  End If
  If ChatStreamFinal() < 0 Then
    ChatStreamDrain()
    ChatStreamEnd()
    Return -4
  End If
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

' =============================================================================
' the tests
' =============================================================================

Test "guards: the mark bytes and the pending API"
  Assert TSetup() = 0
  ' slot 1 (think close) is the mark F3 B0 B8 82; slots 4..5 carry none.
  ' The Byte reads sign-extend: mask like the repo does (Long(x) And 255).
  Dim mb As Pointer = TkMarkBytes(TK_SLOT_THINK_CLOSE)
  Assert Not IsNull(mb)
  Dim b0 As Integer = Long(mb(0)) And 255
  Dim b1 As Integer = Long(mb(1)) And 255
  Dim b2 As Integer = Long(mb(2)) And 255
  Dim b3 As Integer = Long(mb(3)) And 255
  Assert b0 = 243
  Assert b1 = 176
  Assert b2 = 184
  Assert b3 = 130
  Assert IsNull(TkMarkBytes(TK_SLOT_IM_END))
  Assert IsNull(TkMarkBytes(9))
  ' a fresh detokenizer holds nothing
  TkDetokReset()
  Assert TkDetokPending() = 0
  TEnd()
End Test

Test "guards: a repeated-token run ends the thinking"
  Assert TSetup() = 0
  ' 40 "f" tokens, 20 ms apart: without the guard this runs 800 ms; with
  ' the threshold at 6 the thinking ends at the 6th token
  ChatSetThinkingGuard("6", "0")
  ' the marker takes the ids one by one: repeat id 17 forty times
  Dim seq1(64) As Long
  Dim ti As Integer = 0
  While ti < 40 Do
    seq1(ti) = 17
    ti = ti + 1
  End While
  Dim a As Arena = ArenaCreate(4194304)
  Dim sse As Pointer = 0
  Assert TSRunStreamPump(ByRef a, TBuildReq(AddressOf(seq1(0)), 40), ByRef sse) = 0
  Dim sl As Long = Long(StrLen(sse))
  ' the thinking ran and streamed, then the guard cut it: "length", not the
  ' engine's "stop", and nowhere near the full 40 tokens
  Assert TFindStr(sse, sl, "\"reasoning_content\": \"f\"") >= 0
  Assert TFindStr(sse, sl, "\"finish_reason\": \"length\"") >= 0
  Assert TFindStr(sse, sl, "data: [DONE]") >= 0
  Assert TFindStr(sse, sl, "\"completion_tokens\": 40") < 0
  Free(sse)
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "guards: the code-block cap ends the thinking"
  Assert TSetup() = 0
  ' loop tokens off (0), blocks capped at 2. One block = ``` js NL x*20 NL
  ' ``` = 25 tokens; two complete blocks = 50 tokens and the fire (4
  ' fences, 4/2 = 2 >= 2); 12 more tokens are scripted so a missing fire
  ' shows as a full 62-token reply.
  ChatSetThinkingGuard("0", "2")
  Dim seq2(80) As Long
  Dim bi As Integer = 0
  While bi < 25 Do
    If bi = 0 Then
      seq2(bi) = 24
    Else
      If bi = 1 Then
        seq2(bi) = 26
      Else
        If bi = 2 Then
          seq2(bi) = 13
        Else
          If bi = 23 Then
            seq2(bi) = 13
          Else
            If bi = 24 Then
              seq2(bi) = 24
            Else
              seq2(bi) = 25
            End If
          End If
        End If
      End If
    End If
    bi = bi + 1
  End While
  Dim k2 As Integer = 0
  While k2 < 50 Do
    seq2(25 + k2) = seq2(k2)
    k2 = k2 + 1
  End While
  seq2(50) = 24
  seq2(51) = 26
  seq2(52) = 13
  Dim k3 As Integer = 0
  While k3 < 9 Do
    seq2(53 + k3) = 25
    k3 = k3 + 1
  End While
  Dim a2 As Arena = ArenaCreate(4194304)
  Dim sse2 As Pointer = 0
  Assert TSRunStreamPump(ByRef a2, TBuildReq(AddressOf(seq2(0)), 62), ByRef sse2) = 0
  Dim sl2 As Long = Long(StrLen(sse2))
  Assert TFindStr(sse2, sl2, "\"reasoning_content\": \"```") >= 0
  Assert TFindStr(sse2, sl2, "\"finish_reason\": \"length\"") >= 0
  Assert TFindStr(sse2, sl2, "data: [DONE]") >= 0
  Assert TFindStr(sse2, sl2, "\"completion_tokens\": 62") < 0
  Free(sse2)
  ArenaDestroy(ByRef a2)
  TEnd()
End Test

Test "guards: a normal reply is untouched"
  Assert TSetup() = 0
  ChatSetThinkingGuard("256", "0")
  Dim a3 As Arena = ArenaCreate(4194304)
  Dim sse3 As Pointer = 0
  ' the(20) </think>(6) hello(21): the full reply, the engine's finish
  Assert TSRunStreamPump(ByRef a3, "{\"messages\": [{\"role\": \"user\", \"content\": \"MOCKTOK 20,6,21\"}], \"max_tokens\": 10, \"stream\": true}", ByRef sse3) = 0
  Dim sl3 As Long = Long(StrLen(sse3))
  Assert TFindStr(sse3, sl3, "\"reasoning_content\": \"the\"") >= 0
  Assert TFindStr(sse3, sl3, "\"content\": \"hello\"") >= 0
  Assert TFindStr(sse3, sl3, "\"finish_reason\": \"stop\"") >= 0
  Assert TFindStr(sse3, sl3, "\"completion_tokens\": 3") >= 0
  Free(sse3)
  ArenaDestroy(ByRef a3)
  TEnd()
End Test

Test "guards: off means off"
  Assert TSetup() = 0
  ' 40 identical tokens with both guards off: the run is never cut
  ChatSetThinkingGuard("0", "0")
  Dim seq4(64) As Long
  Dim ti4 As Integer = 0
  While ti4 < 40 Do
    seq4(ti4) = 17
    ti4 = ti4 + 1
  End While
  Dim a4 As Arena = ArenaCreate(4194304)
  Dim sse4 As Pointer = 0
  Assert TSRunStreamPump(ByRef a4, TBuildReq(AddressOf(seq4(0)), 40), ByRef sse4) = 0
  Dim sl4 As Long = Long(StrLen(sse4))
  Assert TFindStr(sse4, sl4, "\"finish_reason\": \"stop\"") >= 0
  Assert TFindStr(sse4, sl4, "\"completion_tokens\": 40") >= 0
  Free(sse4)
  ArenaDestroy(ByRef a4)
  TEnd()
End Test
Test "guards: the thinking budget ends the thinking"
  Assert TSetup() = 0
  ' the config budget at 6: the 6th reasoning token ends it — the breaker
  ' for a phrase-level spiral the run counter cannot see
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("6")
  Dim seqB(64) As Long
  Dim tiB As Integer = 0
  While tiB < 40 Do
    seqB(tiB) = 17
    tiB = tiB + 1
  End While
  Dim aB As Arena = ArenaCreate(4194304)
  Dim sseB As Pointer = 0
  Assert TSRunStreamPump(ByRef aB, TBuildReq(AddressOf(seqB(0)), 40), ByRef sseB) = 0
  Dim slB As Long = Long(StrLen(sseB))
  Assert TFindStr(sseB, slB, "\"reasoning_content\": \"f\"") >= 0
  Assert TFindStr(sseB, slB, "\"finish_reason\": \"length\"") >= 0
  Assert TFindStr(sseB, slB, "data: [DONE]") >= 0
  Assert TFindStr(sseB, slB, "\"completion_tokens\": 40") < 0
  Free(sseB)
  ArenaDestroy(ByRef aB)
  TEnd()
End Test

Test "guards: the request's budget field wins"
  Assert TSetup() = 0
  ' config budget 0 (none); the request's thinking.budget_tokens is 5
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  Dim seqC(64) As Long
  Dim tiC As Integer = 0
  While tiC < 40 Do
    seqC(tiC) = 17
    tiC = tiC + 1
  End While
  Dim aC As Arena = ArenaCreate(4194304)
  Dim sseC As Pointer = 0
  Assert TSRunStreamPump(ByRef aC, TBuildReqX(AddressOf(seqC(0)), 40, ", \"thinking\": {\"budget_tokens\": 5}"), ByRef sseC) = 0
  Dim slC As Long = Long(StrLen(sseC))
  Assert TFindStr(sseC, slC, "\"finish_reason\": \"length\"") >= 0
  Assert TFindStr(sseC, slC, "data: [DONE]") >= 0
  Free(sseC)
  ArenaDestroy(ByRef aC)
  TEnd()
End Test

Test "guards: budget zero is no cap"
  Assert TSetup() = 0
  ' both breakers and the budget off: the 40-token run completes whole
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  Dim seqD(64) As Long
  Dim tiD As Integer = 0
  While tiD < 40 Do
    seqD(tiD) = 17
    tiD = tiD + 1
  End While
  Dim aD As Arena = ArenaCreate(4194304)
  Dim sseD As Pointer = 0
  Assert TSRunStreamPump(ByRef aD, TBuildReq(AddressOf(seqD(0)), 40), ByRef sseD) = 0
  Dim slD As Long = Long(StrLen(sseD))
  Assert TFindStr(sseD, slD, "\"finish_reason\": \"stop\"") >= 0
  Assert TFindStr(sseD, slD, "\"completion_tokens\": 40") >= 0
  Free(sseD)
  ArenaDestroy(ByRef aD)
  TEnd()
End Test
