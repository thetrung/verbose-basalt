' verbose-basalt thinking-guard test suite (GUARDS.md M1 + M3).
'
' The loop breakers against the mock engine, end to end through the SSE
' payloads: a repeated-token run and the code-block cap each STOP the
' engine mid-decode and WRAP (M3) — the close is written, the next GEN
' #handle pass continues the reply from the held prompt; the budget wraps
' the same way, and with no room for the answer the stream closes at
' "length" (python's break). The normal reply is untouched; the guards
' off means off. The mock scripts its reply ids with the MOCKTOK marker
' (the continuation pass with MOCKTOK2) and echoes the GEN-id wire with
' MOCK_ECHO_GENT=1 (tests/mock/mock_engine.vb, 64 ids max).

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
  ' the loop detector (M5) is a new cross-cutting knob: baseline it OFF so the
  ' pre-existing tests (which script artificial repetition) are untouched — the
  ' detector's own tests enable it with ChatSetLoopBlock
  ChatSetLoopBlock("0")
  ' the mock echoes the GEN-id wire (M3 assertions read it back)
  SetEnv("MOCK_ECHO_GENT", "1", True)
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
  UnsetEnv("MOCK_ECHO_GENT")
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
  If v <= 0 Then
    Return TCopyAt(dst, pos, "0")
  End If
  Dim digits(12) As Byte
  Dim dn As Integer = 0
  Dim vv As Long = v
  While vv > 0 Do
    digits(dn) = Byte(48 + Long(vv Mod 10))
    dn = dn + 1
    vv = vv / 10
  End While
  Dim k As Integer = dn - 1
  While k >= 0 Do
    dst(pos) = digits(k)
    pos = pos + 1
    k = k - 1
  End While
  Return pos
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

' The M3 request: the first pass scripts MOCKTOK over ids[0..count), the
' continuation pass (GEN #handle+ids) scripts MOCKTOK2 over cids[0..ccount).
Private Function TBuildReqC(ids As Pointer, count As Integer, cids As Pointer, ccount As Integer, extra As Pointer) As Pointer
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
  sp = TCopyAt(AddressOf(g_req(0)), sp, " MOCKTOK2 ")
  Dim ci As Integer = 0
  While ci < ccount Do
    If ci > 0 Then
      g_req(sp) = 44
      sp = sp + 1
    End If
    sp = TIdText(AddressOf(g_req(0)), sp, PtrRead(PtrAdd(cids, Long(ci) * 8), Long))
    ci = ci + 1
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

' The max_tokens variant (the no-room test's small cap).
Private Function TBuildReqM(ids As Pointer, count As Integer, maxTok As Pointer) As Pointer
  Return TBuildReqQ(ids, count, 0, 0, maxTok, 0)
End Function

' The max_tokens variant with a request field after "stream": true.
Private Function TBuildReqMX(ids As Pointer, count As Integer, maxTok As Pointer, extra As Pointer) As Pointer
  Return TBuildReqQ(ids, count, 0, 0, maxTok, extra)
End Function

' The full form: the MOCKTOK script + the MOCKTOK2 continuation script +
' max_tokens + a request field after "stream": true.
Private Function TBuildReqQ(ids As Pointer, count As Integer, cids As Pointer, ccount As Integer, maxTok As Pointer, extra As Pointer) As Pointer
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
  If ccount > 0 Then
    sp = TCopyAt(AddressOf(g_req(0)), sp, " MOCKTOK2 ")
    Dim ci As Integer = 0
    While ci < ccount Do
      If ci > 0 Then
        g_req(sp) = 44
        sp = sp + 1
      End If
      sp = TIdText(AddressOf(g_req(0)), sp, PtrRead(PtrAdd(cids, Long(ci) * 8), Long))
      ci = ci + 1
    End While
  End If
  sp = TCopyAt(AddressOf(g_req(0)), sp, "\"}], \"max_tokens\": ")
  sp = TCopyAt(AddressOf(g_req(0)), sp, maxTok)
  sp = TCopyAt(AddressOf(g_req(0)), sp, ", \"stream\": true")
  If Not IsNull(extra) Then
    sp = TCopyAt(AddressOf(g_req(0)), sp, extra)
  End If
  sp = TCopyAt(AddressOf(g_req(0)), sp, "}")
  g_req(sp) = 0
  Return AddressOf(g_req(0))
End Function

' The completion_tokens figure out of the SSE payloads (-1: absent).
Private Function TCompletionNum(buf As Pointer, len As Long) As Long
  Dim needle As Pointer = "\"completion_tokens\": "
  Dim at As Long = TFindStr(buf, len, needle)
  If at < 0 Then
    Return -1
  End If
  Dim nlen As Long = 0
  While needle(nlen) <> 0 Do
    nlen = nlen + 1
  End While
  Dim p As Long = at + nlen
  Dim v As Long = 0
  While (p < len) And (buf(p) >= 48) And (buf(p) <= 57) Do
    v = v * 10 + Long(buf(p) - 48)
    p = p + 1
  End While
  Return v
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

Test "guards: a repeated-token run wraps and the reply continues"
  Assert TSetup() = 0
  ' 40 "f" tokens, 20 ms apart: without the guard this runs 800 ms; with
  ' the threshold at 6 the thinking ends at the 6th token — and M3 wraps:
  ' the close is written, the continuation pass (MOCKTOK2) answers
  ChatSetThinkingGuard("6", "0")
  ' the marker takes the ids one by one: repeat id 17 forty times
  Dim seq1(64) As Long
  Dim ti As Integer = 0
  While ti < 40 Do
    seq1(ti) = 17
    ti = ti + 1
  End While
  Dim seq1c(4) As Long
  seq1c(0) = 20
  seq1c(1) = 21
  Dim a As Arena = ArenaCreate(4194304)
  Dim sse As Pointer = 0
  Assert TSRunStreamPump(ByRef a, TBuildReqC(AddressOf(seq1(0)), 40, AddressOf(seq1c(0)), 2, 0), ByRef sse) = 0
  Dim sl As Long = Long(StrLen(sse))
  ' the thinking ran and streamed, then the guard cut it: the continuation
  ' answered, so the stream finishes on the engine's "stop" — nowhere near
  ' the full 40 tokens
  Assert TFindStr(sse, sl, "\"reasoning_content\": \"f\"") >= 0
  Assert TFindStr(sse, sl, "\"content\": \"the\"") >= 0
  Assert TFindStr(sse, sl, "\"finish_reason\": \"stop\"") >= 0
  Assert TFindStr(sse, sl, "data: [DONE]") >= 0
  Assert TFindStr(sse, sl, "\"completion_tokens\": 40") < 0
  ' the continuation's wire (the mock's last GEN-id line): GEN #handle
  ' carried this pass's seg ids plus the close id the test pack resolves
  Dim gm As Pointer = EngInfoGet("genid_more")
  Assert Not IsNull(gm)
  Dim gml As Long = 0
  While gm(gml) <> 0 Do
    gml = gml + 1
  End While
  Assert gml > 2
  Assert gm(gml - 1) = 54   ' "6": the test pack's think-close id
  Assert gm(gml - 2) = 44   ' ","
  Assert TFindStr(gm, gml, "17,17") >= 0
  Free(sse)
  ArenaDestroy(ByRef a)
  TEnd()
End Test

Test "guards: the code-block cap wraps and the reply continues"
  Assert TSetup() = 0
  ' loop tokens off (0), blocks capped at 2. One block = ``` js NL x*20 NL
  ' ``` = 25 tokens; two complete blocks = 50 tokens and the fire (4
  ' fences, 4/2 = 2 >= 2); the continuation pass (MOCKTOK2) answers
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
  ' past the fire: the tokens a missing fire would stream (the original
  ' M1 test's tail), so the wrap's evidence is the continuation's answer
  seq2(50) = 24
  seq2(51) = 26
  seq2(52) = 13
  Dim k3 As Integer = 0
  While k3 < 9 Do
    seq2(53 + k3) = 25
    k3 = k3 + 1
  End While
  Dim seq2c(4) As Long
  seq2c(0) = 20
  seq2c(1) = 21
  Dim a2 As Arena = ArenaCreate(4194304)
  Dim sse2 As Pointer = 0
  Assert TSRunStreamPump(ByRef a2, TBuildReqC(AddressOf(seq2(0)), 62, AddressOf(seq2c(0)), 2, 0), ByRef sse2) = 0
  Dim sl2 As Long = Long(StrLen(sse2))
  Assert TFindStr(sse2, sl2, "\"reasoning_content\": \"```") >= 0
  ' the fire wrapped and the continuation answered: the stream stops, not
  ' at the cap and not short of the answer
  Assert TFindStr(sse2, sl2, "\"content\": \"the\"") >= 0
  Assert TFindStr(sse2, sl2, "\"finish_reason\": \"stop\"") >= 0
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
Test "guards: the thinking budget wraps up and the reply continues"
  Assert TSetup() = 0
  ' the config budget at 6: the 6th reasoning token ends it — the breaker
  ' for a phrase-level spiral the run counter cannot see. M3: the wrap
  ' closes the thinking (the test pack does not resolve the fixture's
  ' guard id, so the bare close rides) and the continuation answers
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("6")
  Dim seqB(64) As Long
  Dim tiB As Integer = 0
  While tiB < 40 Do
    seqB(tiB) = 17
    tiB = tiB + 1
  End While
  Dim seqBc(4) As Long
  seqBc(0) = 20
  seqBc(1) = 21
  Dim aB As Arena = ArenaCreate(4194304)
  Dim sseB As Pointer = 0
  Assert TSRunStreamPump(ByRef aB, TBuildReqC(AddressOf(seqB(0)), 40, AddressOf(seqBc(0)), 2, 0), ByRef sseB) = 0
  Dim slB As Long = Long(StrLen(sseB))
  Assert TFindStr(sseB, slB, "\"reasoning_content\": \"f\"") >= 0
  Assert TFindStr(sseB, slB, "\"content\": \"the\"") >= 0
  Assert TFindStr(sseB, slB, "\"finish_reason\": \"stop\"") >= 0
  Assert TFindStr(sseB, slB, "data: [DONE]") >= 0
  Assert TFindStr(sseB, slB, "\"completion_tokens\": 40") < 0
  Free(sseB)
  ArenaDestroy(ByRef aB)
  TEnd()
End Test

Test "guards: the budget with no room for the answer closes at length"
  Assert TSetup() = 0
  ' the config budget at 6 over a cap of 7: the fire leaves no room for
  ' the close + the answer (python's break) — the stream ends "length"
  ' with nothing written
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("6")
  Dim seqE(64) As Long
  Dim tiE As Integer = 0
  While tiE < 40 Do
    seqE(tiE) = 17
    tiE = tiE + 1
  End While
  Dim aE As Arena = ArenaCreate(4194304)
  Dim sseE As Pointer = 0
  Assert TSRunStreamPump(ByRef aE, TBuildReqM(AddressOf(seqE(0)), 40, "7"), ByRef sseE) = 0
  Dim slE As Long = Long(StrLen(sseE))
  Assert TFindStr(sseE, slE, "\"reasoning_content\": \"f\"") >= 0
  Assert TFindStr(sseE, slE, "\"finish_reason\": \"length\"") >= 0
  Assert TFindStr(sseE, slE, "data: [DONE]") >= 0
  ' no answer ever streamed: the only content key is the role chunk's empty one
  Assert TFindStr(sseE, slE, "\"content\": \"the\"") < 0
  Free(sseE)
  ArenaDestroy(ByRef aE)
  TEnd()
End Test

Test "guards: the request's budget field wins"
  Assert TSetup() = 0
  ' config budget 0 (none); the request's thinking.budget_tokens is 5;
  ' the fire wraps and the continuation (MOCKTOK2) answers
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  Dim seqC(64) As Long
  Dim tiC As Integer = 0
  While tiC < 40 Do
    seqC(tiC) = 17
    tiC = tiC + 1
  End While
  Dim seqCc(4) As Long
  seqCc(0) = 20
  seqCc(1) = 21
  Dim aC As Arena = ArenaCreate(4194304)
  Dim sseC As Pointer = 0
  Assert TSRunStreamPump(ByRef aC, TBuildReqC(AddressOf(seqC(0)), 40, AddressOf(seqCc(0)), 2, ", \"thinking\": {\"budget_tokens\": 5}"), ByRef sseC) = 0
  Dim slC As Long = Long(StrLen(sseC))
  Assert TFindStr(sseC, slC, "\"reasoning_content\": \"f\"") >= 0
  Assert TFindStr(sseC, slC, "\"finish_reason\": \"stop\"") >= 0
  Assert TFindStr(sseC, slC, "data: [DONE]") >= 0
  Assert TFindStr(sseC, slC, "\"completion_tokens\": 40") < 0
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

Test "guards: thinking_temperature rides the thinking pass"
  Assert TSetup() = 0
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  ' the request's thinking temperature: pass 1 (which starts inside the
  ' thinking) carries think_temp + the close tag's id on the wire; the pass
  ' ends inside the thinking (no close scripted), so there is no resume
  Dim seqF(8) As Long
  seqF(0) = 20
  seqF(1) = 17
  seqF(2) = 17
  Dim seqFc(4) As Long
  seqFc(0) = 20
  seqFc(1) = 21
  Dim aF As Arena = ArenaCreate(4194304)
  Dim sseF As Pointer = 0
  Assert TSRunStreamPump(ByRef aF, TBuildReqC(AddressOf(seqF(0)), 3, AddressOf(seqFc(0)), 2, ", \"thinking_temperature\": 1.5, \"temperature\": 0.7"), ByRef sseF) = 0
  Dim slF As Long = Long(StrLen(sseF))
  Assert TFindStr(sseF, slF, "\"reasoning_content\": \"the\"") >= 0
  Assert TFindStr(sseF, slF, "\"finish_reason\": \"stop\"") >= 0
  Assert TCompletionNum(sseF, slF) = 3
  ' the wire carried the phase words (the mock echoes the last GEN-id line)
  Dim samF As Pointer = EngInfoGet("genid_sam")
  Assert Not IsNull(samF)
  Dim samLenF As Long = 0
  While samF(samLenF) <> 0 Do
    samLenF = samLenF + 1
  End While
  Assert TFindStr(samF, samLenF, "think_temp=") >= 0
  Assert TFindStr(samF, samLenF, "think_close=6") >= 0
  Assert TFindStr(samF, samLenF, "temperature=0.7") >= 0
  Free(sseF)
  ArenaDestroy(ByRef aF)
  TEnd()
End Test

Test "guards: the phase pass resumes when the thinking closes"
  Assert TSetup() = 0
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  ' pass 1 scripts the close tag (the real engine's phase machine stops the
  ' pass on it; the mock runs the script on): the parser is out of the
  ' thinking at the pass's end and room is left — python's resumed shape:
  ' the next pass continues in the answer phase on the base words
  Dim seqG(8) As Long
  seqG(0) = 20
  seqG(1) = 17
  seqG(2) = 6
  Dim seqGc(4) As Long
  seqGc(0) = 20
  seqGc(1) = 21
  Dim aG As Arena = ArenaCreate(4194304)
  Dim sseG As Pointer = 0
  Assert TSRunStreamPump(ByRef aG, TBuildReqC(AddressOf(seqG(0)), 3, AddressOf(seqGc(0)), 2, ", \"thinking_temperature\": 1.5, \"temperature\": 0.7"), ByRef sseG) = 0
  Dim slG As Long = Long(StrLen(sseG))
  ' the continuation answered: 3 pass-1 tokens + 2 pass-2 tokens
  Assert TFindStr(sseG, slG, "\"content\": \"the\"") >= 0
  Assert TFindStr(sseG, slG, "\"finish_reason\": \"stop\"") >= 0
  Assert TCompletionNum(sseG, slG) = 5
  ' the last GEN-id line is the answer pass: the think keys are gone
  Dim samG As Pointer = EngInfoGet("genid_sam")
  Assert Not IsNull(samG)
  Dim samLenG As Long = 0
  While samG(samLenG) <> 0 Do
    samLenG = samLenG + 1
  End While
  Assert TFindStr(samG, samLenG, "think_temp") < 0
  Assert TFindStr(samG, samLenG, "temperature=0.7") >= 0
  Free(sseG)
  ArenaDestroy(ByRef aG)
  TEnd()
End Test

Test "guards: the answer-room knob moves the budget cap"
  Assert TSetup() = 0
  ChatSetThinkingGuard("0", "0")
  ' a fixed room of 30 over a cap of 40: the reserve is 30, the wrap-up
  ' does not fit (40 - 30 - 16 < 1), so the budget is capped to 40 - 30 =
  ' 10 — the fire lands at the 10th token and the continuation answers
  ChatSetAnswerRoom("30")
  Dim seqH(64) As Long
  Dim tiH As Integer = 0
  While tiH < 40 Do
    seqH(tiH) = 17
    tiH = tiH + 1
  End While
  Dim seqHc(4) As Long
  seqHc(0) = 20
  seqHc(1) = 21
  Dim aH As Arena = ArenaCreate(4194304)
  Dim sseH As Pointer = 0
  Assert TSRunStreamPump(ByRef aH, TBuildReqQ(AddressOf(seqH(0)), 40, AddressOf(seqHc(0)), 2, "40", ", \"thinking\": {\"budget_tokens\": 20}"), ByRef sseH) = 0
  Dim slH As Long = Long(StrLen(sseH))
  Assert TFindStr(sseH, slH, "\"finish_reason\": \"stop\"") >= 0
  Dim cH As Long = TCompletionNum(sseH, slH)
  Assert cH >= 12
  Free(sseH)
  ' auto (the default): the reserve is 20 and the wrap-up fits, so the
  ' budget is capped to 40 - 20 - 16 = 4 — the fire lands much earlier
  ChatSetAnswerRoom("auto")
  Dim sseH2 As Pointer = 0
  Assert TSRunStreamPump(ByRef aH, TBuildReqQ(AddressOf(seqH(0)), 40, AddressOf(seqHc(0)), 2, "40", ", \"thinking\": {\"budget_tokens\": 20}"), ByRef sseH2) = 0
  Dim slH2 As Long = Long(StrLen(sseH2))
  Dim cH2 As Long = TCompletionNum(sseH2, slH2)
  Assert cH2 <= 10
  Assert cH > cH2
  Free(sseH2)
  ArenaDestroy(ByRef aH)
  TEnd()
End Test
Test "guards: a repeated block in the thinking wraps and the reply continues"
  Assert TSetup() = 0
  ' the run/codeblock guards and the budget off; the loop detector on with a
  ' 4-id block. The script is the block [f,a,5,the] eight times over (32 ids):
  ' the detector fires once the block has been seen three times (the 12th id)
  ' — the thinking wraps and the continuation pass (MOCKTOK2) answers
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  ChatSetLoopBlock("4")
  Dim seqL(64) As Long
  Dim liL As Integer = 0
  Dim repL As Integer = 0
  While repL < 8 Do
    seqL(liL) = 17
    seqL(liL + 1) = 18
    seqL(liL + 2) = 19
    seqL(liL + 3) = 20
    liL = liL + 4
    repL = repL + 1
  End While
  Dim seqLc(4) As Long
  seqLc(0) = 20
  seqLc(1) = 21
  Dim aL As Arena = ArenaCreate(4194304)
  Dim sseL As Pointer = 0
  Assert TSRunStreamPump(ByRef aL, TBuildReqC(AddressOf(seqL(0)), 32, AddressOf(seqLc(0)), 2, 0), ByRef sseL) = 0
  Dim slL As Long = Long(StrLen(sseL))
  ' the thinking streamed, then the detector cut it: the continuation answered,
  ' so the stream finishes on the engine's "stop" — nowhere near the full 32
  Assert TFindStr(sseL, slL, "\"reasoning_content\": \"f\"") >= 0
  Assert TFindStr(sseL, slL, "\"content\": \"the\"") >= 0
  Assert TFindStr(sseL, slL, "\"finish_reason\": \"stop\"") >= 0
  Assert TFindStr(sseL, slL, "data: [DONE]") >= 0
  Dim cL As Long = TCompletionNum(sseL, slL)
  Assert cL >= 1
  Assert cL < 32
  Free(sseL)
  ArenaDestroy(ByRef aL)
  TEnd()
End Test
Test "guards: a repeated block in the answer stops the stream at length"
  Assert TSetup() = 0
  ' the detector on with a 4-id block; the script closes the thinking first
  ' ("the" then </think>), then repeats the block eight times: the detector
  ' fires in the answer phase — a clean stop, no wrap, the stream ends at
  ' "length" on what was streamed
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  ChatSetLoopBlock("4")
  Dim seqA(64) As Long
  seqA(0) = 20
  seqA(1) = 6
  Dim aiA As Integer = 0
  Dim repA As Integer = 0
  While repA < 8 Do
    seqA(2 + aiA) = 17
    seqA(2 + aiA + 1) = 18
    seqA(2 + aiA + 2) = 19
    seqA(2 + aiA + 3) = 20
    aiA = aiA + 4
    repA = repA + 1
  End While
  Dim aA As Arena = ArenaCreate(4194304)
  Dim sseA As Pointer = 0
  Assert TSRunStreamPump(ByRef aA, TBuildReq(AddressOf(seqA(0)), 34), ByRef sseA) = 0
  Dim slA As Long = Long(StrLen(sseA))
  ' the thinking ran ("the"), the answer started, then the detector cut it:
  ' the stream ends at "length" (the clean stop), not "stop"
  Assert TFindStr(sseA, slA, "\"reasoning_content\": \"the\"") >= 0
  Assert TFindStr(sseA, slA, "\"content\": \"f\"") >= 0
  Assert TFindStr(sseA, slA, "\"finish_reason\": \"length\"") >= 0
  Assert TFindStr(sseA, slA, "data: [DONE]") >= 0
  Dim cA As Long = TCompletionNum(sseA, slA)
  Assert cA >= 1
  Assert cA < 34
  Free(sseA)
  ArenaDestroy(ByRef aA)
  TEnd()
End Test
Test "guards: the loop detector off means a repeated block is not cut"
  Assert TSetup() = 0
  ' the same 32-id repeating block with the detector off (and the other guards
  ' off): nothing cuts it — the full script streams and the engine finishes
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  ChatSetLoopBlock("0")
  Dim seqO(64) As Long
  Dim liO As Integer = 0
  Dim repO As Integer = 0
  While repO < 8 Do
    seqO(liO) = 17
    seqO(liO + 1) = 18
    seqO(liO + 2) = 19
    seqO(liO + 3) = 20
    liO = liO + 4
    repO = repO + 1
  End While
  Dim aO As Arena = ArenaCreate(4194304)
  Dim sseO As Pointer = 0
  Assert TSRunStreamPump(ByRef aO, TBuildReq(AddressOf(seqO(0)), 32), ByRef sseO) = 0
  Dim slO As Long = Long(StrLen(sseO))
  Assert TFindStr(sseO, slO, "\"finish_reason\": \"stop\"") >= 0
  Dim cO As Long = TCompletionNum(sseO, slO)
  Assert cO = 32
  Free(sseO)
  ArenaDestroy(ByRef aO)
  TEnd()
End Test
Test "guards: the loop detector leaves a non-repeating reply alone"
  Assert TSetup() = 0
  ' the detector on with a 4-id block, but the reply never repeats a block:
  ' twelve distinct ids stream whole and the engine finishes
  ChatSetThinkingGuard("0", "0")
  ChatSetThinkingBudget("0")
  ChatSetLoopBlock("4")
  Dim seqN(64) As Long
  seqN(0) = 0
  seqN(1) = 1
  seqN(2) = 2
  seqN(3) = 3
  seqN(4) = 4
  seqN(5) = 17
  seqN(6) = 18
  seqN(7) = 19
  seqN(8) = 20
  seqN(9) = 21
  seqN(10) = 25
  seqN(11) = 26
  Dim aN As Arena = ArenaCreate(4194304)
  Dim sseN As Pointer = 0
  Assert TSRunStreamPump(ByRef aN, TBuildReq(AddressOf(seqN(0)), 12), ByRef sseN) = 0
  Dim slN As Long = Long(StrLen(sseN))
  Assert TFindStr(sseN, slN, "\"finish_reason\": \"stop\"") >= 0
  Dim cN As Long = TCompletionNum(sseN, slN)
  Assert cN = 12
  Free(sseN)
  ArenaDestroy(ByRef aN)
  TEnd()
End Test