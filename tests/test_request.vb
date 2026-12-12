' verbose-basalt request normalization test suite (P0.5 M1).
'
' Chain parity: every render case of the fork's golden file is normalized
' (ReqNormalize) and driven through CQ4Encode, compared segment for
' segment — the full request -> prompt path against the reference's
' golden segments (serve/tests/test_qwen4_encoder.py's contract, with
' openai_to_messages in the middle). Guarded by IoFileExists.
'
' Hermetic tests: roles (developer/late-system), content forms (string/
' dict/parts/media), tool_calls + tools normalization, the thinking
' kwargs chain (effort spellings, budgets, template kwargs, off
' collapse), and the body checks (n/stream/stream_options/
' return_progress/max_tokens/messages shapes).

Include "openai_req.vb"
Include "qwen4_chat.vb"
Include "io.vb"
Include "../../verbose-lang/tests/harness.vb"

Private Static g_fixture As Pointer = "/home/thetrung/Documents/Forks/basalt/serve/tests/fixtures/qwen4_golden.json"

' --- helpers ---

' Parse + normalize one request literal; the result is in ReqResult().
' The arena is reset first: production owns one arena per request, and the
' suite reuses one arena across calls (each call's doc pool is ~0.6 MB).
Private Function TNormRun(ByRef a As Arena, reqJson As Pointer) As Integer
  ArenaReset(ByRef a)
  Dim doc As JsonDoc = JsonParse(ByRef a, reqJson)
  If Not doc.ok Then
    Return -99
  End If
  Return ReqNormalize(ByRef a, doc, doc.root)
End Function

Private Function TRole(doc As JsonDoc, msgsId As Integer, i As Integer) As Pointer
  Dim m As Integer = JsonAt(ByRef doc, msgsId, i)
  If m < 0 Then
    Return ""
  End If
  Return JsonAsString(ByRef doc, JsonGet(ByRef doc, m, "role"), "")
End Function

Private Function TContentKind(doc As JsonDoc, msgsId As Integer, i As Integer) As Integer
  Dim m As Integer = JsonAt(ByRef doc, msgsId, i)
  If m < 0 Then
    Return -1
  End If
  Return JsonKindOf(ByRef doc, JsonGet(ByRef doc, m, "content"))
End Function

Private Function TContentStr(doc As JsonDoc, msgsId As Integer, i As Integer) As Pointer
  Dim m As Integer = JsonAt(ByRef doc, msgsId, i)
  If m < 0 Then
    Return ""
  End If
  Return JsonAsString(ByRef doc, JsonGet(ByRef doc, m, "content"), "")
End Function

Private Function TMsgCount(doc As JsonDoc, msgsId As Integer) As Integer
  If msgsId < 0 Then
    Return -1
  End If
  Return JsonLen(ByRef doc, msgsId)
End Function

Private Function TMsgHas(doc As JsonDoc, msgsId As Integer, i As Integer, key As Pointer) As Integer
  Dim m As Integer = JsonAt(ByRef doc, msgsId, i)
  If m < 0 Then
    Return 0
  End If
  If JsonGet(ByRef doc, m, key) >= 0 Then
    Return 1
  End If
  Return 0
End Function

' =============================================================================
' chain parity against the golden fixture
' =============================================================================

Test "request: normalization drives fixture render parity"
  If Not IoFileExists(g_fixture) Then
    Assert 1 = 1
    Return
  End If
  Dim fa As Arena = ArenaCreate(33554432)
  Dim bufRes As IoBuf = IoReadFile(ByRef fa, g_fixture)
  Assert bufRes.ok
  Dim fdoc As JsonDoc = JsonParse(ByRef fa, bufRes.data)
  Assert fdoc.ok
  Dim renderArr As Integer = JsonGet(ByRef fdoc, fdoc.root, "render")
  Assert JsonKindOf(ByRef fdoc, renderArr) = 6
  Dim nCases As Integer = JsonLen(ByRef fdoc, renderArr)
  Assert nCases = 43
  Dim ci As Integer = 0
  While ci < nCases Do
    Dim caseId As Integer = JsonAt(ByRef fdoc, renderArr, ci)
    Dim reqId As Integer = JsonGet(ByRef fdoc, caseId, "request")
    Dim gen As Integer = 0
    If JsonAsBool(ByRef fdoc, JsonGet(ByRef fdoc, caseId, "generation_prompt"), False) Then
      gen = 1
    End If
    ' a fresh arena per case: the normalized DOM dies with it
    Dim a As Arena = ArenaCreate(8388608)
    Dim rc As Integer = ReqNormalize(ByRef a, fdoc, reqId)
    Assert rc = REQ_OK
    Dim norm As ReqNorm = ReqResult()
    Assert norm.errCode = REQ_OK
    Assert norm.msgsId >= 0
    Dim rc2 As Integer = CQ4Encode(ByRef a, norm.doc, norm.msgsId, norm.toolsId, gen, norm.enableThinking, norm.reasoningEffort, norm.preserveThinking)
    Assert rc2 = CQ4_OK
    Dim segArr As Integer = JsonGet(ByRef fdoc, caseId, "segments")
    Dim wantCount As Integer = JsonLen(ByRef fdoc, segArr)
    Assert CQ4SegCount() = wantCount
    Dim si As Integer = 0
    While si < wantCount Do
      Dim pairId As Integer = JsonAt(ByRef fdoc, segArr, si)
      Dim wantText As Pointer = JsonAsString(ByRef fdoc, JsonAt(ByRef fdoc, pairId, 0), "")
      Assert StrEq(CQ4SegText(si), wantText)
      Dim wantAllow As Integer = 0
      If JsonAsBool(ByRef fdoc, JsonAt(ByRef fdoc, pairId, 1), False) Then
        wantAllow = 1
      End If
      Assert CQ4SegAllow(si) = wantAllow
      si = si + 1
    End While
    ArenaDestroy(ByRef a)
    ci = ci + 1
  End While
  ArenaDestroy(ByRef fa)
End Test

' =============================================================================
' roles and content
' =============================================================================

Test "request: roles and content normalization"
  Dim a As Arena = ArenaCreate(2097152)
  ' developer -> system; a system after the first -> user in place
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"developer\", \"content\": \"d\"}, {\"role\": \"system\", \"content\": \"s1\"}, {\"role\": \"system\", \"content\": \"s2\"}, {\"role\": \"user\", \"content\": \"u\"}]}") = REQ_OK
  Dim norm As ReqNorm = ReqResult()
  Assert TMsgCount(norm.doc, norm.msgsId) = 4
  Assert StrEq(TRole(norm.doc, norm.msgsId, 0), "system")
  Assert StrEq(TRole(norm.doc, norm.msgsId, 1), "user")
  Assert StrEq(TRole(norm.doc, norm.msgsId, 2), "user")
  Assert StrEq(TRole(norm.doc, norm.msgsId, 3), "user")
  ' content forms: string stays; dict -> its text; parts list; media items
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}]}") = REQ_OK
  norm = ReqResult()
  Assert TContentKind(norm.doc, norm.msgsId, 0) = 5
  Assert StrEq(TContentStr(norm.doc, norm.msgsId, 0), "x")
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": {\"type\": \"text\", \"text\": \"y\"}}]}") = REQ_OK
  norm = ReqResult()
  Assert TContentKind(norm.doc, norm.msgsId, 0) = 5
  Assert StrEq(TContentStr(norm.doc, norm.msgsId, 0), "y")
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": [{\"type\": \"text\", \"text\": \"a\"}, {\"type\": \"input_text\", \"text\": \"b\"}, {\"type\": \"text\", \"text\": \"\"}]}]}") = REQ_OK
  norm = ReqResult()
  Assert TContentKind(norm.doc, norm.msgsId, 0) = 6
  ' media list: items with type image/text; the encoder reads the spans
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": [{\"type\": \"image_url\", \"image_url\": {\"url\": \"d\"}}, {\"type\": \"text\", \"text\": \"t\"}]}]}") = REQ_OK
  norm = ReqResult()
  Dim contentId As Integer = JsonGet(ByRef norm.doc, JsonAt(ByRef norm.doc, norm.msgsId, 0), "content")
  Assert JsonKindOf(ByRef norm.doc, contentId) = 6
  Assert JsonLen(ByRef norm.doc, contentId) = 2
  ' bad shapes are 400s
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": 5}]}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": [{\"type\": \"text\", \"text\": 5}]}]}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"wizard\", \"content\": \"x\"}]}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"content\": \"x\"}]}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\"}]}") = REQ_OK
  norm = ReqResult()
  ' missing content -> ""
  Assert TContentKind(norm.doc, norm.msgsId, 0) = 5
  Assert StrEq(TContentStr(norm.doc, norm.msgsId, 0), "")
  ' reasoning_content: a string; empty dropped
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\", \"reasoning_content\": 5}]}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"assistant\", \"content\": \"x\", \"reasoning_content\": \"\"}]}") = REQ_OK
  norm = ReqResult()
  Assert TMsgHas(norm.doc, norm.msgsId, 0, "reasoning_content") = 0
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"assistant\", \"content\": \"x\", \"reasoning_content\": \"r\"}]}") = REQ_OK
  norm = ReqResult()
  Assert TMsgHas(norm.doc, norm.msgsId, 0, "reasoning_content") = 1
  ArenaDestroy(ByRef a)
End Test

' =============================================================================
' tool_calls and tools
' =============================================================================

Test "request: tool_calls and tools normalization"
  Dim a As Arena = ArenaCreate(2097152)
  ' a string argument is parsed; the id stays; the function object wins
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"assistant\", \"content\": \"\", \"tool_calls\": [{\"id\": \"c1\", \"type\": \"function\", \"function\": {\"name\": \"f\", \"arguments\": \"{\\\"k\\\": 1}\"}}]}]}") = REQ_OK
  Dim norm As ReqNorm = ReqResult()
  Dim m0 As Integer = JsonAt(ByRef norm.doc, norm.msgsId, 0)
  Dim tcs As Integer = JsonGet(ByRef norm.doc, m0, "tool_calls")
  Assert JsonKindOf(ByRef norm.doc, tcs) = 6
  Assert JsonLen(ByRef norm.doc, tcs) = 1
  Dim c0 As Integer = JsonAt(ByRef norm.doc, tcs, 0)
  Assert StrEq(JsonAsString(ByRef norm.doc, JsonGet(ByRef norm.doc, c0, "id"), ""), "c1")
  Dim fn As Integer = JsonGet(ByRef norm.doc, c0, "function")
  Assert StrEq(JsonAsString(ByRef norm.doc, JsonGet(ByRef norm.doc, fn, "name"), ""), "f")
  Dim args As Integer = JsonGet(ByRef norm.doc, fn, "arguments")
  Assert JsonKindOf(ByRef norm.doc, args) = 7
  Assert JsonAsLong(ByRef norm.doc, JsonGet(ByRef norm.doc, args, "k"), 0) = 1
  ' an unparsable argument string is history as written: {"arguments": raw}
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"assistant\", \"content\": \"\", \"tool_calls\": [{\"function\": {\"name\": \"f\", \"arguments\": \"not json\"}}]}]}") = REQ_OK
  norm = ReqResult()
  m0 = JsonAt(ByRef norm.doc, norm.msgsId, 0)
  tcs = JsonGet(ByRef norm.doc, m0, "tool_calls")
  c0 = JsonAt(ByRef norm.doc, tcs, 0)
  fn = JsonGet(ByRef norm.doc, c0, "function")
  args = JsonGet(ByRef norm.doc, fn, "arguments")
  Assert JsonKindOf(ByRef norm.doc, args) = 7
  Assert StrEq(JsonAsString(ByRef norm.doc, JsonGet(ByRef norm.doc, args, "arguments"), ""), "not json")
  ' missing arguments -> {}; a non-dict is wrapped
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"assistant\", \"content\": \"\", \"tool_calls\": [{\"function\": {\"name\": \"f\"}}]}]}") = REQ_OK
  norm = ReqResult()
  m0 = JsonAt(ByRef norm.doc, norm.msgsId, 0)
  tcs = JsonGet(ByRef norm.doc, m0, "tool_calls")
  c0 = JsonAt(ByRef norm.doc, tcs, 0)
  fn = JsonGet(ByRef norm.doc, c0, "function")
  args = JsonGet(ByRef norm.doc, fn, "arguments")
  Assert JsonKindOf(ByRef norm.doc, args) = 7
  Assert JsonLen(ByRef norm.doc, args) = 0
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"assistant\", \"content\": \"\", \"tool_calls\": [{\"function\": {\"name\": \"f\", \"arguments\": 5}}]}]}") = REQ_OK
  norm = ReqResult()
  m0 = JsonAt(ByRef norm.doc, norm.msgsId, 0)
  tcs = JsonGet(ByRef norm.doc, m0, "tool_calls")
  c0 = JsonAt(ByRef norm.doc, tcs, 0)
  fn = JsonGet(ByRef norm.doc, c0, "function")
  args = JsonGet(ByRef norm.doc, fn, "arguments")
  Assert JsonKindOf(ByRef norm.doc, args) = 7
  Assert JsonAsLong(ByRef norm.doc, JsonGet(ByRef norm.doc, args, "arguments"), 0) = 5
  ' a nameless call is a 400
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"assistant\", \"content\": \"\", \"tool_calls\": [{\"function\": {\"arguments\": \"{}\"}}]}]}") = REQ_ERR
  ' tools: the typed spec reduces to its function object; bare stays
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"u\"}], \"tools\": [{\"type\": \"function\", \"function\": {\"name\": \"f\", \"parameters\": {}}}, {\"name\": \"g\"}]}") = REQ_OK
  norm = ReqResult()
  Assert norm.toolsId >= 0
  Assert JsonLen(ByRef norm.doc, norm.toolsId) = 2
  Dim t0 As Integer = JsonAt(ByRef norm.doc, norm.toolsId, 0)
  Assert StrEq(JsonAsString(ByRef norm.doc, JsonGet(ByRef norm.doc, t0, "name"), ""), "f")
  Assert JsonGet(ByRef norm.doc, t0, "type") < 0
  Dim t1 As Integer = JsonAt(ByRef norm.doc, norm.toolsId, 1)
  Assert StrEq(JsonAsString(ByRef norm.doc, JsonGet(ByRef norm.doc, t1, "name"), ""), "g")
  ' empty tools -> none
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"u\"}], \"tools\": []}") = REQ_OK
  norm = ReqResult()
  Assert norm.toolsId = -1
  ' bad tool shapes are 400s
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"u\"}], \"tools\": [{\"name\": \"\"}]}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"u\"}], \"tools\": [{\"name\": \"f\", \"parameters\": 5}]}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"u\"}], \"tools\": 5}") = REQ_ERR
  ' the normalized tools drive the encoder: the wrap form dumps typed
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"u\"}], \"tools\": [{\"name\": \"f\"}]}") = REQ_OK
  norm = ReqResult()
  Assert CQ4Encode(ByRef a, norm.doc, norm.msgsId, norm.toolsId, 0, -1, 0, -1) = CQ4_OK
  Dim prompt As Pointer = 0
  Assert CQ4RenderSpans(ByRef a, ByRef prompt) = CQ4_OK
  Assert TFindIn(prompt, "{\"type\": \"function\", \"function\": {\"name\": \"f\"}}") >= 0
  ArenaDestroy(ByRef a)
End Test

Private Function TFindIn(hay As Pointer, needle As Pointer) As Integer
  If IsNull(hay) Or IsNull(needle) Then
    Return -1
  End If
  Dim n As Integer = StrLen(needle)
  If n = 0 Then
    Return 0
  End If
  Dim hn As Integer = StrLen(hay)
  Dim i As Integer = 0
  While (i + n) <= hn Do
    Dim j As Integer = 0
    Dim ok As Integer = 1
    While j < n Do
      If hay(i + j) <> needle(j) Then
        ok = 0
        Break
      End If
      j = j + 1
    End While
    If ok = 1 Then
      Return i
    End If
    i = i + 1
  End While
  Return -1
End Function

' =============================================================================
' thinking kwargs
' =============================================================================

Test "request: thinking kwargs"
  Dim a As Arena = ArenaCreate(4194304)
  Dim userMsg As Pointer = "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}]"
  ' effort spellings through the dialect's effort_level
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": \"medium\"}") = REQ_OK
  Dim norm As ReqNorm = ReqResult()
  Assert norm.enableThinking = -1
  Assert StrEq(norm.reasoningEffort, "high")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": \"max\"}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "xhigh")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": \"xhigh\"}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "xhigh")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": \"low\"}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "low")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": \"none\"}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  Assert IsNull(norm.reasoningEffort)
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": \"minimal\"}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  ' unknown / numeric efforts are 400s
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": \"bogus\"}") = REQ_ERR
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": 5}") = REQ_ERR
  ' the top-level switch and reasoning dict
  Assert TNormRun(ByRef a, userMsg & ", \"enable_thinking\": false}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  Assert TNormRun(ByRef a, userMsg & ", \"enable_thinking\": true}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = -1
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning\": {\"effort\": \"low\"}}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "low")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning\": {\"enabled\": false}}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  ' the top level wins over reasoning.effort
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_effort\": \"low\", \"reasoning\": {\"effort\": \"high\"}}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "low")
  ' reasoning_budget: 0 off, negative max, thresholds
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_budget\": 0}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_budget\": -1}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "xhigh")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_budget\": 100}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "low")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_budget\": 3000}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "high")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_budget\": 9000}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "high")
  Assert TNormRun(ByRef a, userMsg & ", \"reasoning_budget\": 1.5}") = REQ_ERR
  ' chat_template_kwargs
  Assert TNormRun(ByRef a, userMsg & ", \"chat_template_kwargs\": {\"preserve_reasoning\": false}}") = REQ_OK
  norm = ReqResult()
  Assert norm.preserveThinking = 0
  Assert TNormRun(ByRef a, userMsg & ", \"chat_template_kwargs\": {\"thinking\": false}}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  Assert TNormRun(ByRef a, userMsg & ", \"chat_template_kwargs\": {\"enable_thinking\": false}}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  Assert TNormRun(ByRef a, userMsg & ", \"chat_template_kwargs\": {\"reasoning_effort\": \"low\"}}") = REQ_OK
  norm = ReqResult()
  Assert StrEq(norm.reasoningEffort, "low")
  ' off collapses the kwargs to the switch; preserve survives it
  Assert TNormRun(ByRef a, userMsg & ", \"enable_thinking\": false, \"reasoning_effort\": \"low\"}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  Assert IsNull(norm.reasoningEffort)
  Assert TNormRun(ByRef a, userMsg & ", \"enable_thinking\": false, \"chat_template_kwargs\": {\"preserve_reasoning\": false}}") = REQ_OK
  norm = ReqResult()
  Assert norm.enableThinking = 0
  Assert norm.preserveThinking = 0
  ' bad template kwargs are 400s
  Assert TNormRun(ByRef a, userMsg & ", \"chat_template_kwargs\": 5}") = REQ_ERR
  Assert TNormRun(ByRef a, userMsg & ", \"chat_template_kwargs\": {\"preserve_reasoning\": 5}}") = REQ_ERR
  ArenaDestroy(ByRef a)
End Test

' =============================================================================
' body checks
' =============================================================================

Test "request: body checks"
  Dim a As Arena = ArenaCreate(2097152)
  ' n: only 1
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"n\": 1}") = REQ_OK
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"n\": 2}") = REQ_ERR
  ' stream truthiness
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"stream\": true}") = REQ_OK
  Assert ReqResult().stream = 1
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"stream\": \"yes\"}") = REQ_OK
  Assert ReqResult().stream = 1
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}]}") = REQ_OK
  Assert ReqResult().stream = 0
  ' stream_options
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"stream_options\": 5}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"stream_options\": {\"include_usage\": 5}}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"stream\": true, \"stream_options\": {\"include_usage\": true}}") = REQ_OK
  Assert ReqResult().includeUsage = 1
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"stream_options\": {\"include_usage\": true}}") = REQ_OK
  Assert ReqResult().includeUsage = 0
  ' return_progress
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"return_progress\": 5}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"stream\": true, \"return_progress\": true}") = REQ_OK
  Assert ReqResult().returnProgress = 1
  ' max tokens
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"max_tokens\": 100}") = REQ_OK
  Assert ReqResult().maxNew = 100
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"max_completion_tokens\": 50, \"max_tokens\": 100}") = REQ_OK
  Assert ReqResult().maxNew = 50
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"max_tokens\": -1}") = REQ_OK
  Assert ReqResult().maxNew = 0
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"max_tokens\": -5}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [{\"role\": \"user\", \"content\": \"x\"}], \"max_tokens\": \"x\"}") = REQ_ERR
  ' messages shapes
  Assert TNormRun(ByRef a, "{}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": 5}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": [5]}") = REQ_ERR
  Assert TNormRun(ByRef a, "{\"messages\": \"not json\"}") = REQ_ERR
  ' a double-encoded messages list decodes
  Assert TNormRun(ByRef a, "{\"messages\": \"[{\\\"role\\\": \\\"user\\\", \\\"content\\\": \\\"hi\\\"}]\"}") = REQ_OK
  Dim norm As ReqNorm = ReqResult()
  Assert TMsgCount(norm.doc, norm.msgsId) = 1
  Assert StrEq(TRole(norm.doc, norm.msgsId, 0), "user")
  ' addGen always rides (the server asks for the generation prompt)
  Assert norm.addGen = 1
  ArenaDestroy(ByRef a)
End Test