' verbose-basalt src/openai_req.vb — P0.5 M1: OpenAI request normalization.
'
' Port of the /v1/chat/completions request path's front half:
' frontend.py's openai_to_messages (+ _object_list, _parts_of/_text_of,
' _checked_tool_call, _tool_list, _late_system_to_user, effort_kwargs,
' llama_budget, budget_effort, preserve_kwargs) and handler.py's
' _checked_max_tokens / checked_n / checked_stream_options /
' checked_return_progress. The output is what qwen4_chat.vb's CQ4Encode
' consumes: a normalized messages/tools DOM plus the thinking kwargs the
' whole frontend -> dialect -> template chain resolves to.
'
' Normalization decisions (as the server makes them before the template):
' - role: developer renders as system; a system message after the first
'   becomes a user message in place (_late_system_to_user — the template
'   allows system only first).
' - content: dict -> [dict]; string -> string; a list without media
'   parts -> a parts array of {"type": "text", "text": ...} (Python's
'   TextParts round-trips to the same parts list for the encoder, so the
'   two forms render identically); a list with image/video parts ->
'   items {"type": "text"/"image"/"video"} (the encoder renders the
'   media spans; the vision pipeline that reads sources is P3).
'   Non-string text is a 400; content of another shape is a 400.
'   Documents (file inputs) are not expanded (P3).
' - reasoning_content: a string only; empty dropped. The encoder still
'   reads the "reasoning" alias.
' - tool_calls: the function object wins, else the flat form; a string
'   argument is JSON-parsed (unparsable stays text and _checked_tool_call
'   wraps it as {"arguments": raw} — history as written); None -> {};
'   a non-dict -> wrapped. The call id stays on the call (Python moves
'   it to _call_id and pops it after reordering; the VerBose encoder's
'   own tool-result reordering matches on it instead).
' - tools: _tool_list validation (names, object schemas), then typed
'   specs reduce to their function object (the encoder re-wraps). The
'   stable_tool_order LRU cache is omitted (one client, one order).
' - thinking kwargs, strongest first: reasoning_budget (0 -> off,
'   negative -> max, N -> low/medium/high), reasoning_effort or
'   reasoning.effort (the EFFORT spellings; a number is a 400 for this
'   dialect), reasoning.enabled false / enable_thinking false -> off,
'   chat_template_kwargs.reasoning_effort / .thinking / .enable_thinking
'   / .preserve_reasoning. Off collapses the kwargs to the switch alone;
'   minimal is thinking off (the dialect has no such level); the level
'   maps through the dialect's effort_level (medium -> high, max ->
'   xhigh); preserve_reasoning becomes preserve_thinking. The server's
'   own default effort (Service.reasoning_effort, None here) is not
'   applied — the encoder's default (high) stands.
' - n must be 1; stream_options must be an object with a boolean
'   include_usage; return_progress must be a boolean; max_completion_tokens
'   / max_tokens must be integers >= -1 (0/-1: the rest of the context).
'
' Divergences (documented):
' - Sampling values pass through unchecked (the engine validates its own
'   flags; a bad value reads as an engine ERR, not a client 400).
' - tool_choice / response_format / grammar / logprobs / bias are not
'   read (P1/P2).
' - Error messages paraphrase the Python ones (the status and the
'   invalid_request_error shape are what clients parse).
' - NOT thread-safe: module state carries one request at a time; the
'   handler wraps the request path in the single request gate (M2).
'
' Arena: the caller owns one arena per request (the request doc, the
' normalized doc and every copy share it); it lives until the response
' is written. Result: ReqNormalize fills the module result (ReqResult),
' copied out right away by the gated handler.

Include "json.vb"

Public Static REQ_OK As Integer = 0
Public Static REQ_ERR As Integer = -1        ' 400 invalid_request_error
Public Static REQ_ERR_RANGE As Integer = -2  ' pools exhausted (500 family)

' Sanity bound only (Python caps nothing; MaxBody bounds the input) — the
' old 256 refused a real long-running agent session mid-edit.
Public Static REQ_MAX_MSGS As Integer = 65536
Public Static REQ_MAX_TOOLS As Integer = 64

Public Structure ReqNorm
  Dim doc As JsonDoc             ' the normalized DOM (arena-owned)
  Dim msgsId As Integer          ' normalized messages array
  Dim toolsId As Integer         ' normalized tools array (-1: none)
  Dim enableThinking As Integer  ' -1 unset, 0 off, 1 on
  Dim reasoningEffort As Pointer ' the encoder's level, 0: none
  Dim preserveThinking As Integer ' -1 unset, 0, 1
  Dim addGen As Integer          ' 1: the generation prompt rides
  Dim stream As Integer          ' 0/1
  Dim includeUsage As Integer    ' stream_options.include_usage
  Dim returnProgress As Integer  ' return_progress (and streaming)
  Dim maxNew As Long             ' the answer cap (0: the rest of context)
  Dim errCode As Integer         ' REQ_OK / REQ_ERR / REQ_ERR_RANGE
  Dim errMsg As Pointer          ' the 400's message (arena string)
End Structure

' --- error state (module-static; one request at a time) ---
Private Static g_reqFailed As Integer = 0
Private Static g_reqErr(256) As Byte
Private Static g_reqOut As ReqNorm

' --- the normalized DOM being built + the effort level scratch ---
Private Static g_reqNormArena As Arena
Private Static g_reqNormDoc As JsonDoc
Private Static g_reqLevel(16) As Byte
Private Static g_reqLevelLen As Integer = 0

Private Sub ReqFail(msg As Pointer)
  If g_reqFailed = 0 Then
    g_reqFailed = 1
    Dim i As Integer = 0
    While i < 254 Do
      Dim c As Integer = Long(msg(i)) And 255
      If c = 0 Then
        Break
      End If
      g_reqErr(i) = Byte(c)
      i = i + 1
    End While
    g_reqErr(i) = 0
  End If
End Sub

Private Function ReqErrMsg() As Pointer
  Return AddressOf(g_reqErr(0))
End Function

Public Function ReqResult() As ReqNorm
  ' the doc field is a struct copy: re-sync it so the caller sees the
  ' final node count (allocations bumped the static after the early copy)
  g_reqOut.doc = g_reqNormDoc
  Return g_reqOut
End Function

' =============================================================================
' small helpers
' =============================================================================

' Does this request ask for an SSE stream? (the truthiness ReqNormalize
' applies to "stream": the router's peek, so a bad stream value still goes
' the batch way and gets its 400 from the normalize.)
Public Function ReqWantsStream(reqDoc As JsonDoc, reqId As Integer) As Integer
  Return ReqTruthy(reqDoc, JsonGet(ByRef reqDoc, reqId, "stream"))
End Function

' Python truthiness (str non-empty, numbers non-zero, bool, list/object
' non-empty, None/missing false).
Private Function ReqTruthy(reqDoc As JsonDoc, id As Integer) As Integer
  If id < 0 Then
    Return 0
  End If
  Dim kind As Integer = JsonKindOf(ByRef reqDoc, id)
  If kind = 1 Then
    Return 0
  End If
  If kind = 2 Then
    If JsonAsBool(ByRef reqDoc, id, False) Then
      Return 1
    End If
    Return 0
  End If
  If kind = 3 Then
    If JsonAsLong(ByRef reqDoc, id, 0) <> 0 Then
      Return 1
    End If
    Return 0
  End If
  If kind = 4 Then
    If JsonAsDouble(ByRef reqDoc, id, 0.0) <> 0.0 Then
      Return 1
    End If
    Return 0
  End If
  If kind = 5 Then
    If StrLen(JsonAsString(ByRef reqDoc, id, "")) > 0 Then
      Return 1
    End If
    Return 0
  End If
  If kind = 6 Then
    If JsonLen(ByRef reqDoc, id) > 0 Then
      Return 1
    End If
    Return 0
  End If
  If kind = 7 Then
    If JsonLen(ByRef reqDoc, id) > 0 Then
      Return 1
    End If
    Return 0
  End If
  Return 0
End Function

' ASCII-whitespace strip (a local copy: qwen4_chat's is module-private).
Private Function ReqStrip(ByRef a As Arena, s As Pointer) As Pointer
  If IsNull(s) Then
    Return ""
  End If
  Dim i As Integer = 0
  Dim n As Integer = StrLen(s)
  While (i < n) And (CQ4IsWsPublic(Long(s(i)) And 255)) Do
    i = i + 1
  End While
  Dim j As Integer = n - 1
  While (j >= i) And (CQ4IsWsPublic(Long(s(j)) And 255)) Do
    j = j - 1
  End While
  If j < i Then
    Return ""
  End If
  If (i = 0) And (j = n - 1) Then
    Return s
  End If
  Return StrSubstr(ByRef a, s, i, j - i + 1)
End Function

Private Function CQ4IsWsPublic(c As Integer) As Boolean
  Return (c = 32) Or (c = 9) Or (c = 10) Or (c = 11) Or (c = 12) Or (c = 13)
End Function

' A copy of n bytes into the request arena, NUL-terminated.
Private Function ReqCopyN(ByRef a As Arena, src As Pointer, n As Integer) As Pointer
  Dim buf As Pointer = ArenaAllocBytes(ByRef a, n + 1)
  If IsNull(buf) Then
    Return 0
  End If
  Dim i As Integer = 0
  While i < n Do
    buf(i) = src(i)
    i = i + 1
  End While
  buf(n) = 0
  Return buf
End Function

' Transplant a value node from a temporary parse doc into the normalized
' doc (strings copied, structure rebuilt in insertion order).
Private Function ReqTransplant(ByRef a As Arena, srcDoc As JsonDoc, srcId As Integer, depth As Integer) As Integer
  If g_reqFailed = 1 Then
    Return -1
  End If
  If depth > 32 Then
    ReqFail("value nesting too deep")
    Return -1
  End If
  If srcId < 0 Then
    Return -1
  End If
  Dim kind As Integer = JsonKindOf(ByRef srcDoc, srcId)
  If kind = 5 Then
    Return JsonNewString(ByRef a, ByRef g_reqNormDoc, JsonAsString(ByRef srcDoc, srcId, ""))
  End If
  If kind = 3 Then
    Return JsonNewInt(ByRef g_reqNormDoc, JsonAsLong(ByRef srcDoc, srcId, 0))
  End If
  If kind = 4 Then
    Return JsonNewDouble(ByRef g_reqNormDoc, JsonAsDouble(ByRef srcDoc, srcId, 0.0))
  End If
  If kind = 2 Then
    Return JsonNewBool(ByRef g_reqNormDoc, JsonAsBool(ByRef srcDoc, srcId, False))
  End If
  If kind = 1 Then
    Return JsonNewNull(ByRef g_reqNormDoc)
  End If
  If kind = 6 Then
    Dim arrId As Integer = JsonNewArray(ByRef g_reqNormDoc)
    If arrId < 0 Then
      Return -1
    End If
    Dim e As Integer = JsonFirst(ByRef srcDoc, srcId)
    While e >= 0 Do
      Dim t As Integer = ReqTransplant(ByRef a, srcDoc, e, depth + 1)
      If t < 0 Then
        Return -1
      End If
      If Not JsonArrayPush(ByRef g_reqNormDoc, arrId, t) Then
        Return -1
      End If
      e = JsonNext(ByRef srcDoc, e)
    End While
    Return arrId
  End If
  If kind = 7 Then
    Dim objId As Integer = JsonNewObject(ByRef g_reqNormDoc)
    If objId < 0 Then
      Return -1
    End If
    Dim m As Integer = JsonFirst(ByRef srcDoc, srcId)
    While m >= 0 Do
      Dim t2 As Integer = ReqTransplant(ByRef a, srcDoc, m, depth + 1)
      If t2 < 0 Then
        Return -1
      End If
      If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, objId, JsonKey(ByRef srcDoc, m), t2) Then
        Return -1
      End If
      m = JsonNext(ByRef srcDoc, m)
    End While
    Return objId
  End If
  Return -1
End Function

' A fresh string node (copied into the arena).
Private Function ReqStrNode(ByRef a As Arena, s As Pointer) As Integer
  If IsNull(s) Then
    Return JsonNewString(ByRef a, ByRef g_reqNormDoc, "")
  End If
  Return JsonNewString(ByRef a, ByRef g_reqNormDoc, s)
End Function

' =============================================================================
' _object_list: a list of objects from a value (None empty; a double-encoded
' JSON string decoded; anything else a ValueError naming `name`)
' =============================================================================

Private Function ReqObjectList(ByRef a As Arena, reqDoc As JsonDoc, valId As Integer, name As Pointer, ByRef outId As Integer) As Integer
  ' The returned list id lives in g_reqNormDoc (the whole list is transplanted
  ' there), so callers walk the normalized doc, not the request's.
  outId = -1
  If valId < 0 Then
    Return REQ_OK
  End If
  Dim walkDoc As JsonDoc = reqDoc
  Dim walkId As Integer = valId
  Dim pa As Arena
  Dim haveTemp As Integer = 0
  If JsonKindOf(ByRef reqDoc, valId) = 5 Then
    ' a string: JSON-decode it. The temp arena is sized off the string:
    ' JsonParse pre-allocates its node pool (n/2 nodes x ~72 bytes, about
    ' 36x the text), so a fixed arena OOM-exits the server on a big list
    ' (the runtime exits on an arena OOM).
    Dim sRaw As Pointer = JsonAsString(ByRef reqDoc, valId, "")
    pa = ArenaCreate(Long(StrLen(sRaw)) * 48 + 65536)
    haveTemp = 1
    Dim sdoc As JsonDoc = JsonParse(ByRef pa, sRaw)
    If (Not sdoc.ok) Or (sdoc.root < 0) Then
      ArenaDestroy(ByRef pa)
      ReqFail(name & " must be a list of objects")
      Return REQ_ERR
    End If
    walkDoc = sdoc
    walkId = sdoc.root
  End If
  If JsonKindOf(ByRef walkDoc, walkId) <> 6 Then
    If haveTemp = 1 Then
      ArenaDestroy(ByRef pa)
    End If
    ReqFail(name & " must be a list of objects")
    Return REQ_ERR
  End If
  ' every element must be an object
  Dim e As Integer = JsonFirst(ByRef walkDoc, walkId)
  While e >= 0 Do
    If JsonKindOf(ByRef walkDoc, e) <> 7 Then
      If haveTemp = 1 Then
        ArenaDestroy(ByRef pa)
      End If
      ReqFail(name & " must be a list of objects")
      Return REQ_ERR
    End If
    e = JsonNext(ByRef walkDoc, e)
  End While
  ' transplant the whole list into the normalized doc
  Dim listId As Integer = ReqTransplant(ByRef a, walkDoc, walkId, 0)
  If haveTemp = 1 Then
    ArenaDestroy(ByRef pa)
  End If
  If listId < 0 Then
    Return REQ_ERR_RANGE
  End If
  outId = listId
  Return REQ_OK
End Function

' =============================================================================
' content normalization (_parts_of / _text_of)
' =============================================================================

' Is this part node an image/video part? (1 image, 2 video, 0 no)
Private Function ReqPartMedia(reqDoc As JsonDoc, partId As Integer) As Integer
  If JsonKindOf(ByRef reqDoc, partId) <> 7 Then
    Return 0
  End If
  Dim typeNode As Integer = JsonGet(ByRef reqDoc, partId, "type")
  If JsonKindOf(ByRef reqDoc, typeNode) <> 5 Then
    Return 0
  End If
  Dim t As Pointer = JsonAsString(ByRef reqDoc, typeNode, "")
  If StrEq(t, "image_url") Or StrEq(t, "input_image") Or StrEq(t, "image") Then
    Return 1
  End If
  If StrEq(t, "video_url") Or StrEq(t, "input_video") Or StrEq(t, "video") Then
    Return 2
  End If
  Return 0
End Function

' A part's type as _text_of reads it: "text"/"input_text"/missing/null.
Private Function ReqPartIsText(reqDoc As JsonDoc, partId As Integer) As Boolean
  If JsonKindOf(ByRef reqDoc, partId) <> 7 Then
    Return False
  End If
  Dim typeNode As Integer = JsonGet(ByRef reqDoc, partId, "type")
  If (typeNode < 0) Or JsonIsNull(ByRef reqDoc, typeNode) Then
    Return True
  End If
  If JsonKindOf(ByRef reqDoc, typeNode) <> 5 Then
    Return False
  End If
  Dim t As Pointer = JsonAsString(ByRef reqDoc, typeNode, "")
  Return StrEq(t, "text") Or StrEq(t, "input_text")
End Function

' One {"type": "text", "text": ...} item node.
Private Function ReqTextItem(ByRef a As Arena, reqDoc As JsonDoc, partId As Integer) As Integer
  Dim tNode As Integer = JsonGet(ByRef reqDoc, partId, "text")
  Dim textVal As Pointer = ""
  If tNode >= 0 Then
    If JsonIsNull(ByRef reqDoc, tNode) Then
      textVal = ""
    Else
      If JsonKindOf(ByRef reqDoc, tNode) = 5 Then
        textVal = JsonAsString(ByRef reqDoc, tNode, "")
      Else
        ReqFail("content text must be a string")
        Return -1
      End If
    End If
  End If
  Dim objId As Integer = JsonNewObject(ByRef g_reqNormDoc)
  If objId < 0 Then
    Return -1
  End If
  If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, objId, "type", JsonNewString(ByRef a, ByRef g_reqNormDoc, "text")) Then
    Return -1
  End If
  If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, objId, "text", JsonNewString(ByRef a, ByRef g_reqNormDoc, textVal)) Then
    Return -1
  End If
  Return objId
End Function

' One media item node ({"type": "image"/"video"}; the source is not read —
' the vision pipeline is P3).
Private Function ReqMediaItem(ByRef a As Arena, kindWord As Pointer) As Integer
  Dim objId As Integer = JsonNewObject(ByRef g_reqNormDoc)
  If objId < 0 Then
    Return -1
  End If
  If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, objId, "type", JsonNewString(ByRef a, ByRef g_reqNormDoc, kindWord)) Then
    Return -1
  End If
  Return objId
End Function

' Build the normalized content node for a message's content value.
Private Function ReqContentNode(ByRef a As Arena, reqDoc As JsonDoc, contentId As Integer) As Integer
  If contentId < 0 Then
    Return ReqStrNode(ByRef a, "")
  End If
  Dim kind As Integer = JsonKindOf(ByRef reqDoc, contentId)
  If kind = 1 Then
    Return ReqStrNode(ByRef a, "")
  End If
  If kind = 5 Then
    Return ReqStrNode(ByRef a, JsonAsString(ByRef reqDoc, contentId, ""))
  End If
  If kind = 7 Then
    ' a single object: [content], then the list logic
    Dim media1 As Integer = ReqPartMedia(reqDoc, contentId)
    If media1 = 1 Then
      Dim arr1 As Integer = JsonNewArray(ByRef g_reqNormDoc)
      If arr1 < 0 Then
        Return -1
      End If
      Dim n1 As Integer = ReqMediaItem(ByRef a, "image")
      If n1 < 0 Then
        Return -1
      End If
      If Not JsonArrayPush(ByRef g_reqNormDoc, arr1, n1) Then
        Return -1
      End If
      Return arr1
    End If
    If media1 = 2 Then
      Dim arr2 As Integer = JsonNewArray(ByRef g_reqNormDoc)
      If arr2 < 0 Then
        Return -1
      End If
      Dim n2 As Integer = ReqMediaItem(ByRef a, "video")
      If n2 < 0 Then
        Return -1
      End If
      If Not JsonArrayPush(ByRef g_reqNormDoc, arr2, n2) Then
        Return -1
      End If
      Return arr2
    End If
    If ReqPartIsText(reqDoc, contentId) Then
      ' _text_of on one qualifying part: its text (missing -> "")
      Dim tNode As Integer = JsonGet(ByRef reqDoc, contentId, "text")
      Dim textVal As Pointer = ""
      If tNode >= 0 Then
        If JsonIsNull(ByRef reqDoc, tNode) Then
          textVal = ""
        Else
          If JsonKindOf(ByRef reqDoc, tNode) = 5 Then
            textVal = JsonAsString(ByRef reqDoc, tNode, "")
          Else
            ReqFail("content text must be a string")
            Return -1
          End If
        End If
      End If
      Return ReqStrNode(ByRef a, textVal)
    End If
    Return ReqStrNode(ByRef a, "")
  End If
  If kind <> 6 Then
    ReqFail("content must be a string, list, or object")
    Return -1
  End If
  ' a list (in the request doc): media present?
  Dim hasMedia As Integer = 0
  Dim e As Integer = JsonFirst(ByRef reqDoc, contentId)
  While e >= 0 Do
    If ReqPartMedia(reqDoc, e) <> 0 Then
      hasMedia = 1
      Break
    End If
    e = JsonNext(ByRef reqDoc, e)
  End While
  Dim outArr As Integer = JsonNewArray(ByRef g_reqNormDoc)
  If outArr < 0 Then
    Return -1
  End If
  e = JsonFirst(ByRef reqDoc, contentId)
  While e >= 0 Do
    If hasMedia = 1 Then
      ' _parts_of's media branch: text/image/video items; non-dict skipped
      If JsonKindOf(ByRef reqDoc, e) = 7 Then
        Dim media As Integer = ReqPartMedia(reqDoc, e)
        If media = 1 Then
          Dim n3 As Integer = ReqMediaItem(ByRef a, "image")
          If n3 < 0 Then
            Return -1
          End If
          If Not JsonArrayPush(ByRef g_reqNormDoc, outArr, n3) Then
            Return -1
          End If
        Else
          If media = 2 Then
            Dim n4 As Integer = ReqMediaItem(ByRef a, "video")
            If n4 < 0 Then
              Return -1
            End If
            If Not JsonArrayPush(ByRef g_reqNormDoc, outArr, n4) Then
              Return -1
            End If
          Else
            ' text part in this branch: only with a "text" key
            If ReqPartIsText(reqDoc, e) Then
              If JsonGet(ByRef reqDoc, e, "text") >= 0 Then
                Dim n5 As Integer = ReqTextItem(ByRef a, reqDoc, e)
                If n5 < 0 Then
                  Return -1
                End If
                If Not JsonArrayPush(ByRef g_reqNormDoc, outArr, n5) Then
                  Return -1
                End If
              End If
            End If
          End If
        End If
      End If
    Else
      ' no media: _text_of reads text/input_text/None-typed dict parts
      If ReqPartIsText(reqDoc, e) Then
        Dim n6 As Integer = ReqTextItem(ByRef a, reqDoc, e)
        If n6 < 0 Then
          Return -1
        End If
        If Not JsonArrayPush(ByRef g_reqNormDoc, outArr, n6) Then
          Return -1
        End If
      End If
    End If
    If g_reqFailed = 1 Then
      Return -1
    End If
    e = JsonNext(ByRef reqDoc, e)
  End While
  Return outArr
End Function

' =============================================================================
' tool_calls normalization (_checked_tool_call + the string-argument parse)
' =============================================================================

Private Function ReqArgsNode(ByRef a As Arena, reqDoc As JsonDoc, fnId As Integer) As Integer
  Dim argsId As Integer = JsonGet(ByRef reqDoc, fnId, "arguments")
  If argsId < 0 Then
    Return JsonNewObject(ByRef g_reqNormDoc)
  End If
  Dim kind As Integer = JsonKindOf(ByRef reqDoc, argsId)
  If kind = 1 Then
    Return JsonNewObject(ByRef g_reqNormDoc)
  End If
  If kind = 5 Then
    ' a string: parse it; empty -> {}; unparsable stays text
    Dim raw As Pointer = JsonAsString(ByRef reqDoc, argsId, "")
    Dim stripped As Pointer = ReqStrip(ByRef a, raw)
    If StrLen(stripped) = 0 Then
      Return JsonNewObject(ByRef g_reqNormDoc)
    End If
    ' the temp arena is sized off the string: JsonParse pre-allocates its
    ' node pool (~36x the text), so a fixed arena OOM-exits the server on
    ' a big tool-call argument — real conversations carry multi-KiB
    ' arguments in every request's history, and every request re-parses
    ' them
    Dim pa As Arena = ArenaCreate(Long(StrLen(stripped)) * 48 + 65536)
    Dim adoc As JsonDoc = JsonParse(ByRef pa, stripped)
    If adoc.ok And (adoc.root >= 0) Then
      Dim t As Integer = ReqTransplant(ByRef a, adoc, adoc.root, 0)
      ArenaDestroy(ByRef pa)
      If t < 0 Then
        Return -1
      End If
      Return t
    End If
    ArenaDestroy(ByRef pa)
    ' _checked_tool_call wraps non-dict args as {"arguments": raw}
    Dim wrapObj As Integer = JsonNewObject(ByRef g_reqNormDoc)
    If wrapObj < 0 Then
      Return -1
    End If
    Dim rawNode As Integer = ReqStrNode(ByRef a, raw)
    If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, wrapObj, "arguments", rawNode) Then
      Return -1
    End If
    Return wrapObj
  End If
  If kind = 7 Then
    Dim t2 As Integer = ReqTransplant(ByRef a, reqDoc, argsId, 0)
    If t2 < 0 Then
      Return -1
    End If
    Return t2
  End If
  ' a non-dict (number/bool/list): {"arguments": <as sent>}
  Dim wrapObj2 As Integer = JsonNewObject(ByRef g_reqNormDoc)
  If wrapObj2 < 0 Then
    Return -1
  End If
  Dim t3 As Integer = ReqTransplant(ByRef a, reqDoc, argsId, 0)
  If t3 < 0 Then
    Return -1
  End If
  If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, wrapObj2, "arguments", t3) Then
    Return -1
  End If
  Return wrapObj2
End Function

Private Function ReqToolCallsNode(ByRef a As Arena, reqDoc As JsonDoc, callsId As Integer) As Integer
  Dim outArr As Integer = JsonNewArray(ByRef g_reqNormDoc)
  If outArr < 0 Then
    Return -1
  End If
  Dim n As Integer = JsonLen(ByRef reqDoc, callsId)
  Dim i As Integer = 0
  While i < n Do
    Dim cId As Integer = JsonAt(ByRef reqDoc, callsId, i)
    If JsonKindOf(ByRef reqDoc, cId) <> 7 Then
      ReqFail("tool_calls must be a list of objects")
      Return -1
    End If
    ' fn = c.get("function", c)
    Dim fnId As Integer = JsonGet(ByRef reqDoc, cId, "function")
    If fnId < 0 Then
      fnId = cId
    End If
    If JsonKindOf(ByRef reqDoc, fnId) <> 7 Then
      ReqFail("tool_calls must be a list of objects")
      Return -1
    End If
    ' the name must be a non-empty string
    Dim nameNode As Integer = JsonGet(ByRef reqDoc, fnId, "name")
    If (JsonKindOf(ByRef reqDoc, nameNode) <> 5) Or (StrLen(JsonAsString(ByRef reqDoc, nameNode, "")) = 0) Then
      ReqFail("each tool call must have a string name")
      Return -1
    End If
    Dim callObj As Integer = JsonNewObject(ByRef g_reqNormDoc)
    If callObj < 0 Then
      Return -1
    End If
    ' the id stays (the encoder's reordering matches on it)
    Dim idNode As Integer = JsonGet(ByRef reqDoc, cId, "id")
    If idNode >= 0 Then
      Dim tId As Integer = ReqTransplant(ByRef a, reqDoc, idNode, 0)
      If tId < 0 Then
        Return -1
      End If
      If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, callObj, "id", tId) Then
        Return -1
      End If
    End If
    Dim fnObj As Integer = JsonNewObject(ByRef g_reqNormDoc)
    If fnObj < 0 Then
      Return -1
    End If
    Dim nameCopy As Integer = ReqTransplant(ByRef a, reqDoc, nameNode, 0)
    If nameCopy < 0 Then
      Return -1
    End If
    If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, fnObj, "name", nameCopy) Then
      Return -1
    End If
    Dim argsNode As Integer = ReqArgsNode(ByRef a, reqDoc, fnId)
    If argsNode < 0 Then
      Return -1
    End If
    If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, fnObj, "arguments", argsNode) Then
      Return -1
    End If
    If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, callObj, "function", fnObj) Then
      Return -1
    End If
    If Not JsonArrayPush(ByRef g_reqNormDoc, outArr, callObj) Then
      Return -1
    End If
    i = i + 1
  End While
  Return outArr
End Function

' =============================================================================
' messages
' =============================================================================

Private Function ReqMessagesNode(ByRef a As Arena, reqDoc As JsonDoc, msgsListId As Integer) As Integer
  Dim outArr As Integer = JsonNewArray(ByRef g_reqNormDoc)
  If outArr < 0 Then
    Return -1
  End If
  Dim n As Integer = JsonLen(ByRef reqDoc, msgsListId)
  If n > REQ_MAX_MSGS Then
    ReqFail("too many messages")
    Return -1
  End If
  Dim sysSeen As Integer = 0
  Dim i As Integer = 0
  While i < n Do
    Dim mId As Integer = JsonAt(ByRef reqDoc, msgsListId, i)
    Dim roleNode As Integer = JsonGet(ByRef reqDoc, mId, "role")
    If JsonKindOf(ByRef reqDoc, roleNode) <> 5 Then
      ReqFail("each message must have a string role")
      Return -1
    End If
    Dim role As Pointer = JsonAsString(ByRef reqDoc, roleNode, "")
    If StrLen(role) = 0 Then
      ReqFail("each message must have a string role")
      Return -1
    End If
    Dim roleOut As Pointer = role
    If StrEq(role, "developer") Then
      roleOut = "system"
    End If
    If StrEq(roleOut, "system") Then
      If sysSeen = 1 Then
        roleOut = "user"
      Else
        sysSeen = 1
      End If
    End If
    If (Not StrEq(roleOut, "system")) And (Not StrEq(roleOut, "user")) And (Not StrEq(roleOut, "assistant")) And (Not StrEq(roleOut, "tool")) Then
      ReqFail("unsupported message role")
      Return -1
    End If
    Dim msgObj As Integer = JsonNewObject(ByRef g_reqNormDoc)
    If msgObj < 0 Then
      Return -1
    End If
    Dim roleCopy As Integer = ReqStrNode(ByRef a, roleOut)
    If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, msgObj, "role", roleCopy) Then
      Return -1
    End If
    Dim contentNode As Integer = ReqContentNode(ByRef a, reqDoc, JsonGet(ByRef reqDoc, mId, "content"))
    If contentNode < 0 Then
      Return -1
    End If
    If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, msgObj, "content", contentNode) Then
      Return -1
    End If
    Dim rcId As Integer = JsonGet(ByRef reqDoc, mId, "reasoning_content")
    If rcId >= 0 Then
      If JsonKindOf(ByRef reqDoc, rcId) <> 5 Then
        ReqFail("reasoning_content must be a string")
        Return -1
      End If
      If StrLen(JsonAsString(ByRef reqDoc, rcId, "")) > 0 Then
        Dim rcCopy As Integer = ReqStrNode(ByRef a, JsonAsString(ByRef reqDoc, rcId, ""))
        If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, msgObj, "reasoning_content", rcCopy) Then
          Return -1
        End If
      End If
    End If
    ' tool_call_id: kept on tool messages (Python moves it to _call_id and
    ' reorders with it; the VerBose encoder reorders on it in place)
    Dim tciId As Integer = JsonGet(ByRef reqDoc, mId, "tool_call_id")
    If tciId >= 0 Then
      Dim tciCopy As Integer = ReqTransplant(ByRef a, reqDoc, tciId, 0)
      If tciCopy < 0 Then
        Return -1
      End If
      If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, msgObj, "tool_call_id", tciCopy) Then
        Return -1
      End If
    End If
    Dim tcId As Integer = JsonGet(ByRef reqDoc, mId, "tool_calls")
    If tcId >= 0 Then
      Dim tck As Integer = JsonKindOf(ByRef reqDoc, tcId)
      If (tck = 6) And (JsonLen(ByRef reqDoc, tcId) > 0) Then
        Dim callsNode As Integer = ReqToolCallsNode(ByRef a, reqDoc, tcId)
        If callsNode < 0 Then
          Return -1
        End If
        If Not JsonObjectSet(ByRef a, ByRef g_reqNormDoc, msgObj, "tool_calls", callsNode) Then
          Return -1
        End If
      Else
        If (tck <> 1) And (tck <> 6) Then
          ReqFail("tool_calls must be a list of objects")
          Return -1
        End If
      End If
    End If
    If Not JsonArrayPush(ByRef g_reqNormDoc, outArr, msgObj) Then
      Return -1
    End If
    i = i + 1
  End While
  Return outArr
End Function

' =============================================================================
' tools (_tool_list + the typed-spec reduction)
' =============================================================================

Private Function ReqToolsNode(ByRef a As Arena, reqDoc As JsonDoc, toolsListId As Integer) As Integer
  Dim outArr As Integer = JsonNewArray(ByRef g_reqNormDoc)
  If outArr < 0 Then
    Return -1
  End If
  Dim n As Integer = JsonLen(ByRef reqDoc, toolsListId)
  If n > REQ_MAX_TOOLS Then
    ReqFail("too many tools")
    Return -1
  End If
  Dim i As Integer = 0
  While i < n Do
    Dim tId As Integer = JsonAt(ByRef reqDoc, toolsListId, i)
    If JsonKindOf(ByRef reqDoc, tId) <> 7 Then
      ReqFail("tools must be a list of tool objects")
      Return -1
    End If
    Dim typeNode As Integer = JsonGet(ByRef reqDoc, tId, "type")
    Dim isTyped As Integer = 0
    If (JsonKindOf(ByRef reqDoc, typeNode) = 5) And StrEq(JsonAsString(ByRef reqDoc, typeNode, ""), "function") Then
      isTyped = 1
    End If
    Dim fnId As Integer = tId
    If isTyped = 1 Then
      Dim fNode As Integer = JsonGet(ByRef reqDoc, tId, "function")
      If fNode >= 0 Then
        fnId = fNode
      End If
    End If
    If JsonKindOf(ByRef reqDoc, fnId) <> 7 Then
      ReqFail("tools must be a list of tool objects")
      Return -1
    End If
    Dim nameNode As Integer = JsonGet(ByRef reqDoc, fnId, "name")
    If (JsonKindOf(ByRef reqDoc, nameNode) <> 5) Or (StrLen(JsonAsString(ByRef reqDoc, nameNode, "")) = 0) Then
      ReqFail("each tool must have a string name")
      Return -1
    End If
    Dim schemaId As Integer = JsonGet(ByRef reqDoc, fnId, "parameters")
    If (schemaId >= 0) And (Not JsonIsNull(ByRef reqDoc, schemaId)) Then
      If JsonKindOf(ByRef reqDoc, schemaId) <> 7 Then
        ReqFail("tools: \"parameters\" must be an object (the JSON schema of its parameters)")
        Return -1
      End If
    End If
    ' the normalized tool: the typed spec reduces to its function object
    Dim outToolId As Integer = tId
    If isTyped = 1 Then
      Dim fNode2 As Integer = JsonGet(ByRef reqDoc, tId, "function")
      If fNode2 >= 0 Then
        outToolId = fNode2
      End If
    End If
    Dim tCopy As Integer = ReqTransplant(ByRef a, reqDoc, outToolId, 0)
    If tCopy < 0 Then
      Return -1
    End If
    If Not JsonArrayPush(ByRef g_reqNormDoc, outArr, tCopy) Then
      Return -1
    End If
    i = i + 1
  End While
  Return outArr
End Function

' =============================================================================
' thinking kwargs (effort_kwargs + llama_budget + the template kwargs)
' =============================================================================

' Set the level scratch to s (NUL-terminated for StrEq).
Private Sub ReqSetLevel(s As Pointer, n As Integer)
  Dim k As Integer = 0
  While k < n Do
    g_reqLevel(k) = s(k)
    k = k + 1
  End While
  g_reqLevelLen = n
  g_reqLevel(n) = 0
End Sub

' effort_kwargs: 0 ok (off/level in the scratch), REQ_ERR on a 400.
Private Function ReqEffortKw(reqDoc As JsonDoc, valId As Integer, ByRef off As Integer) As Integer
  off = 0
  g_reqLevelLen = 0
  If valId < 0 Then
    Return REQ_OK
  End If
  Dim kind As Integer = JsonKindOf(ByRef reqDoc, valId)
  If kind = 1 Then
    Return REQ_OK
  End If
  If kind = 5 Then
    Dim raw As Pointer = JsonAsString(ByRef reqDoc, valId, "")
    Dim s As Pointer = ReqStrip(ByRef g_reqNormArena, raw)
    ' lower-case (ASCII) into a scratch
    Dim low(64) As Byte
    Dim k As Integer = 0
    While (k < StrLen(s)) And (k < 64) Do
      Dim c As Integer = Long(s(k)) And 255
      If (c >= 65) And (c <= 90) Then
        c = c + 32
      End If
      low(k) = Byte(c)
      k = k + 1
    End While
    low(k) = 0
    Dim key As Pointer = AddressOf(low(0))
    If StrLen(key) = 0 Then
      Return REQ_OK
    End If
    ' a number is a 400 for this dialect (effort_level refuses ints)
    Dim allDigits As Integer = 0
    If k > 0 Then
      allDigits = 1
    End If
    Dim dd As Integer = 0
    While dd < k Do
      If (Long(low(dd)) And 255) < 48 Or (Long(low(dd)) And 255) > 57 Then
        allDigits = 0
        Break
      End If
      dd = dd + 1
    End While
    If allDigits = 1 Then
      ReqFail("unknown reasoning effort: use none, low, medium, high or max")
      Return REQ_ERR
    End If
    ' EFFORT spellings
    If StrEq(key, "none") Or StrEq(key, "off") Or StrEq(key, "disabled") Or StrEq(key, "false") Or StrEq(key, "no_think") Then
      off = 1
      Return REQ_OK
    End If
    If StrEq(key, "minimal") Then
      ' the dialect has no minimal level: it is thinking off
      off = 1
      Return REQ_OK
    End If
    If StrEq(key, "low") Then
      ReqSetLevel("low", 3)
      Return REQ_OK
    End If
    If StrEq(key, "medium") Then
      ReqSetLevel("medium", 6)
      Return REQ_OK
    End If
    If StrEq(key, "high") Then
      ReqSetLevel("high", 4)
      Return REQ_OK
    End If
    If StrEq(key, "xhigh") Or StrEq(key, "max") Or StrEq(key, "maximum") Then
      ReqSetLevel("max", 3)
      Return REQ_OK
    End If
    ReqFail("unknown reasoning effort: use none, low, medium, high or max")
    Return REQ_ERR
  End If
  If kind = 2 Then
    If Not JsonAsBool(ByRef reqDoc, valId, False) Then
      off = 1
      Return REQ_OK
    End If
    ReqFail("unknown reasoning effort: use none, low, medium, high or max")
    Return REQ_ERR
  End If
  ReqFail("unknown reasoning effort: use none, low, medium, high or max")
  Return REQ_ERR
End Function

' =============================================================================
' the entry point
' =============================================================================

Public Function ReqNormalize(ByRef a As Arena, reqDoc As JsonDoc, reqId As Integer) As Integer
  ' --- reset ---
  g_reqFailed = 0
  Dim zi As Integer = 0
  While zi < 256 Do
    g_reqErr(zi) = 0
    zi = zi + 1
  End While
  g_reqNormArena = a
  g_reqLevelLen = 0
  ' size the normalized doc off the request's shapes (not the whole doc's
  ' node count — the request doc may be a large shared fixture); a
  ' double-encoded list is estimated from its text length
  Dim msgLen As Integer = 0
  Dim mNodeSize As Integer = JsonGet(ByRef reqDoc, reqId, "messages")
  If mNodeSize >= 0 Then
    Dim mk As Integer = JsonKindOf(ByRef reqDoc, mNodeSize)
    If mk = 6 Then
      msgLen = JsonLen(ByRef reqDoc, mNodeSize)
    Else
      If mk = 5 Then
        msgLen = (StrLen(JsonAsString(ByRef reqDoc, mNodeSize, "")) / 16) + 8
      End If
    End If
  End If
  Dim toolLen As Integer = 0
  Dim tNodeSize As Integer = JsonGet(ByRef reqDoc, reqId, "tools")
  If tNodeSize >= 0 Then
    Dim tk As Integer = JsonKindOf(ByRef reqDoc, tNodeSize)
    If tk = 6 Then
      toolLen = JsonLen(ByRef reqDoc, tNodeSize)
    Else
      If tk = 5 Then
        toolLen = (StrLen(JsonAsString(ByRef reqDoc, tNodeSize, "")) / 16) + 8
      End If
    End If
  End If
  ' the normalized doc holds the transplanted raw lists AND the rebuilt
  ' normalized ones; size off the shapes with headroom for both
  Dim nodeCap As Integer = (msgLen * 96) + (toolLen * 384) + 8192
  If nodeCap < 8192 Then
    nodeCap = 8192
  End If
  g_reqNormDoc = JsonDocNew(ByRef a, nodeCap)
  If Not g_reqNormDoc.ok Then
    ReqFail("out of memory")
    g_reqOut.errCode = REQ_ERR_RANGE
    g_reqOut.errMsg = ReqErrMsg()
    Return REQ_ERR_RANGE
  End If
  g_reqOut.doc = g_reqNormDoc
  g_reqOut.msgsId = -1
  g_reqOut.toolsId = -1
  g_reqOut.enableThinking = -1
  g_reqOut.reasoningEffort = 0
  g_reqOut.preserveThinking = -1
  g_reqOut.addGen = 1
  g_reqOut.stream = 0
  g_reqOut.includeUsage = 0
  g_reqOut.returnProgress = 0
  g_reqOut.maxNew = 0
  g_reqOut.errCode = REQ_OK
  g_reqOut.errMsg = 0

  If (reqId < 0) Or (JsonKindOf(ByRef reqDoc, reqId) <> 7) Then
    ReqFail("send a JSON object")
    g_reqOut.errCode = REQ_ERR
    g_reqOut.errMsg = ReqErrMsg()
    Return REQ_ERR
  End If

  ' --- stream ---
  If ReqTruthy(reqDoc, JsonGet(ByRef reqDoc, reqId, "stream")) = 1 Then
    g_reqOut.stream = 1
  End If
  ' --- n: only 1 ---
  Dim nId As Integer = JsonGet(ByRef reqDoc, reqId, "n")
  If (nId >= 0) And (Not JsonIsNull(ByRef reqDoc, nId)) Then
    If (JsonKindOf(ByRef reqDoc, nId) <> 3) Or (JsonAsLong(ByRef reqDoc, nId, 0) <> 1) Then
      ReqFail("n: only 1 choice per request")
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
  End If
  ' --- stream_options.include_usage ---
  Dim soId As Integer = JsonGet(ByRef reqDoc, reqId, "stream_options")
  If (soId >= 0) And (Not JsonIsNull(ByRef reqDoc, soId)) Then
    If JsonKindOf(ByRef reqDoc, soId) <> 7 Then
      ReqFail("stream_options: expected an object")
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
    Dim iuId As Integer = JsonGet(ByRef reqDoc, soId, "include_usage")
    If (iuId >= 0) And (Not JsonIsNull(ByRef reqDoc, iuId)) Then
      If JsonKindOf(ByRef reqDoc, iuId) <> 2 Then
        ReqFail("stream_options.include_usage: expected a boolean")
        g_reqOut.errCode = REQ_ERR
        g_reqOut.errMsg = ReqErrMsg()
        Return REQ_ERR
      End If
      If JsonAsBool(ByRef reqDoc, iuId, False) And (g_reqOut.stream = 1) Then
        g_reqOut.includeUsage = 1
      End If
    End If
  End If
  ' --- return_progress ---
  Dim rpId As Integer = JsonGet(ByRef reqDoc, reqId, "return_progress")
  If (rpId >= 0) And (Not JsonIsNull(ByRef reqDoc, rpId)) Then
    If JsonKindOf(ByRef reqDoc, rpId) <> 2 Then
      ReqFail("return_progress: expected a boolean")
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
    If JsonAsBool(ByRef reqDoc, rpId, False) And (g_reqOut.stream = 1) Then
      g_reqOut.returnProgress = 1
    End If
  End If
  ' --- max_completion_tokens / max_tokens ---
  Dim mxId As Integer = JsonGet(ByRef reqDoc, reqId, "max_completion_tokens")
  If mxId < 0 Then
    mxId = JsonGet(ByRef reqDoc, reqId, "max_tokens")
  End If
  If (mxId >= 0) And (Not JsonIsNull(ByRef reqDoc, mxId)) Then
    If JsonKindOf(ByRef reqDoc, mxId) <> 3 Then
      ReqFail("max_tokens: expected an integer")
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
    Dim mv As Long = JsonAsLong(ByRef reqDoc, mxId, 0)
    If mv < -1 Then
      ReqFail("max_tokens: expected an integer >= -1")
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
    If mv > 0 Then
      g_reqOut.maxNew = mv
    End If
  End If

  ' --- messages ---
  Dim msgsListId As Integer = -1
  Dim rc As Integer = ReqObjectList(ByRef a, reqDoc, JsonGet(ByRef reqDoc, reqId, "messages"), "messages", ByRef msgsListId)
  If rc <> REQ_OK Then
    g_reqOut.errCode = REQ_ERR
    g_reqOut.errMsg = ReqErrMsg()
    Return rc
  End If
  If msgsListId < 0 Then
    ReqFail("messages are required")
    g_reqOut.errCode = REQ_ERR
    g_reqOut.errMsg = ReqErrMsg()
    Return REQ_ERR
  End If
  g_reqOut.msgsId = ReqMessagesNode(ByRef a, g_reqNormDoc, msgsListId)
  If g_reqOut.msgsId < 0 Then
    g_reqOut.errCode = REQ_ERR
    g_reqOut.errMsg = ReqErrMsg()
    Return REQ_ERR
  End If

  ' --- tools ---
  Dim toolsRawId As Integer = JsonGet(ByRef reqDoc, reqId, "tools")
  If (toolsRawId >= 0) And (Not JsonIsNull(ByRef reqDoc, toolsRawId)) Then
    Dim toolsListId As Integer = -1
    rc = ReqObjectList(ByRef a, reqDoc, toolsRawId, "tools", ByRef toolsListId)
    If rc <> REQ_OK Then
      ReqFail("tools must be a list of tool objects")
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
    If (toolsListId >= 0) And (JsonLen(ByRef g_reqNormDoc, toolsListId) > 0) Then
      g_reqOut.toolsId = ReqToolsNode(ByRef a, g_reqNormDoc, toolsListId)
      If g_reqOut.toolsId < 0 Then
        g_reqOut.errCode = REQ_ERR
        g_reqOut.errMsg = ReqErrMsg()
        Return REQ_ERR
      End If
    End If
  End If

  ' --- thinking kwargs ---
  Dim off As Integer = 0
  ' reasoning_budget first; the effort fields override it
  Dim rbId As Integer = JsonGet(ByRef reqDoc, reqId, "reasoning_budget")
  If (rbId >= 0) And (Not JsonIsNull(ByRef reqDoc, rbId)) Then
    Dim rbk As Integer = JsonKindOf(ByRef reqDoc, rbId)
    If rbk = 4 Then
      Dim rv As Double = JsonAsDouble(ByRef reqDoc, rbId, 0.0)
      If rv <> Double(Long(rv)) Then
        rbk = 2
      Else
        rbk = 3
      End If
    End If
    If rbk <> 3 Then
      ReqFail("reasoning_budget: expected a whole number (0 = off, -1 = unbounded)")
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
    Dim rbv As Long = JsonAsLong(ByRef reqDoc, rbId, 0)
    If rbv = 0 Then
      off = 1
    Else
      If rbv < 0 Then
        ReqSetLevel("max", 3)
      Else
        If rbv <= 2048 Then
          ReqSetLevel("low", 3)
        Else
          If rbv <= 8192 Then
            ReqSetLevel("medium", 6)
          Else
            ReqSetLevel("high", 4)
          End If
        End If
      End If
    End If
  End If
  ' reasoning_effort, else reasoning.effort (Python's `or`: falsy falls through)
  Dim reId As Integer = JsonGet(ByRef reqDoc, reqId, "reasoning_effort")
  If ReqTruthy(reqDoc, reId) = 0 Then
    Dim reasoningId As Integer = JsonGet(ByRef reqDoc, reqId, "reasoning")
    If (reasoningId >= 0) And (JsonKindOf(ByRef reqDoc, reasoningId) = 7) Then
      reId = JsonGet(ByRef reqDoc, reasoningId, "effort")
    Else
      reId = -1
    End If
  End If
  If reId >= 0 Then
    rc = ReqEffortKw(reqDoc, reId, ByRef off)
    If rc <> REQ_OK Then
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
  End If
  ' reasoning.enabled false / enable_thinking false -> off (strict False)
  Dim reasoningId2 As Integer = JsonGet(ByRef reqDoc, reqId, "reasoning")
  If (reasoningId2 >= 0) And (JsonKindOf(ByRef reqDoc, reasoningId2) = 7) Then
    Dim enId As Integer = JsonGet(ByRef reqDoc, reasoningId2, "enabled")
    If (enId >= 0) And (JsonKindOf(ByRef reqDoc, enId) = 2) Then
      If Not JsonAsBool(ByRef reqDoc, enId, True) Then
        off = 1
      End If
    End If
  End If
  Dim etId As Integer = JsonGet(ByRef reqDoc, reqId, "enable_thinking")
  If (etId >= 0) And (JsonKindOf(ByRef reqDoc, etId) = 2) Then
    If Not JsonAsBool(ByRef reqDoc, etId, True) Then
      off = 1
    End If
  End If
  ' chat_template_kwargs
  Dim ctId As Integer = JsonGet(ByRef reqDoc, reqId, "chat_template_kwargs")
  If (ctId >= 0) And (Not JsonIsNull(ByRef reqDoc, ctId)) Then
    If JsonKindOf(ByRef reqDoc, ctId) <> 7 Then
      ReqFail("chat_template_kwargs must be an object")
      g_reqOut.errCode = REQ_ERR
      g_reqOut.errMsg = ReqErrMsg()
      Return REQ_ERR
    End If
    Dim ctEffortId As Integer = JsonGet(ByRef reqDoc, ctId, "reasoning_effort")
    If ctEffortId >= 0 Then
      rc = ReqEffortKw(reqDoc, ctEffortId, ByRef off)
      If rc <> REQ_OK Then
        g_reqOut.errCode = REQ_ERR
        g_reqOut.errMsg = ReqErrMsg()
        Return REQ_ERR
      End If
    End If
    Dim ctThinkId As Integer = JsonGet(ByRef reqDoc, ctId, "thinking")
    Dim ctEnableId As Integer = JsonGet(ByRef reqDoc, ctId, "enable_thinking")
    If ctThinkId >= 0 Then
      If ReqTruthy(reqDoc, ctThinkId) = 0 Then
        off = 1
      End If
    Else
      If ctEnableId >= 0 Then
        If ReqTruthy(reqDoc, ctEnableId) = 0 Then
          off = 1
        End If
      End If
    End If
    Dim prId As Integer = JsonGet(ByRef reqDoc, ctId, "preserve_reasoning")
    If (prId >= 0) And (Not JsonIsNull(ByRef reqDoc, prId)) Then
      If JsonKindOf(ByRef reqDoc, prId) <> 2 Then
        ReqFail("preserve_reasoning: expected true or false")
        g_reqOut.errCode = REQ_ERR
        g_reqOut.errMsg = ReqErrMsg()
        Return REQ_ERR
      End If
      If JsonAsBool(ByRef reqDoc, prId, False) Then
        g_reqOut.preserveThinking = 1
      Else
        g_reqOut.preserveThinking = 0
      End If
    End If
  End If

  ' --- the final kwargs ---
  If off = 1 Then
    ' off collapses the kwargs to the switch alone
    g_reqOut.enableThinking = 0
    g_reqOut.reasoningEffort = 0
  Else
    g_reqOut.enableThinking = -1
    If g_reqLevelLen > 0 Then
      ' the dialect's effort_level: medium -> high, max -> xhigh
      If StrEq(AddressOf(g_reqLevel(0)), "medium") Then
        ReqSetLevel("high", 4)
      Else
        If StrEq(AddressOf(g_reqLevel(0)), "max") Then
          ReqSetLevel("xhigh", 5)
        End If
      End If
      g_reqOut.reasoningEffort = ReqCopyN(ByRef a, AddressOf(g_reqLevel(0)), g_reqLevelLen)
      If IsNull(g_reqOut.reasoningEffort) Then
        ReqFail("out of memory")
        g_reqOut.errCode = REQ_ERR_RANGE
        g_reqOut.errMsg = ReqErrMsg()
        Return REQ_ERR_RANGE
      End If
    End If
  End If

  If g_reqFailed = 1 Then
    g_reqOut.errCode = REQ_ERR
    g_reqOut.errMsg = ReqErrMsg()
    Return REQ_ERR
  End If
  g_reqOut.errCode = REQ_OK
  Return REQ_OK
End Function