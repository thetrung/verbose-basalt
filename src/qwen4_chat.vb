' verbose-basalt src/qwen4_chat.vb — P0.4 M3a: the Qwen4 chat encoder.
'
' Port of serve/models/qwen4_encoding.py (vendored from Qwen's reference
' encoding_qwen4.py, Apache-2.0) — the segment encoder, unchanged in
' behaviour:
'
'   Input  : OpenAI-compatible messages (+ optional tools) as a JsonDoc.
'   Output : an ordered list of segments — each a chunk of text tagged
'            with allow_special. Concatenating the segment texts yields
'            the prompt; only protocol delimiters are allow_special=True,
'            so data cannot inject control tokens. The engine's tokenizer
'            reads each segment on its own (cuts from CQ4RenderSpans), so
'            no BPE piece ever spans two segments.
'
' Flow (encode): validate thinking controls -> effective effort;
' normalize messages (developer->system, reasoning alias, preserve_thinking
' clearing, tool-result reordering — all render-time decisions here, the
' input DOM is never mutated); the effort instruction is a leading system
' turn; tools ride the first system turn (the effort turn once inserted);
' render each message; append the generation prompt.
'
' json.dumps parity: Python's default separators are ", " and ": " and
' ensure_ascii=False keeps raw UTF-8 — std/json's JsonStringify is compact
' (","/":"), so tool schemas and argument values go through CQ4Dumps (this
' module's Python-style dumper over the JsonDoc: JwPutEscapedBytes
' escaping, ", "/": " separators, insertion order, floats via
' JwPutDoubleRaw). Capacity is measured with JsonMeasureNode (Python
' separators add at most one byte per separator position).
'
' Strings: std's StrBuilder asserts on capacity overflow (it does not
' grow), so every joined string here is measured first and allocated once.
'
' Documented divergences:
' - strip/lstrip/rstrip use the ASCII whitespace set (32,9,10,11,12,13);
'   Python also strips Unicode space chars. Fixtures and real request
'   data use ASCII whitespace.
' - CQ4RenderSpans emits UTF-8 BYTE spans/cuts directly; Python emits
'   character spans that serve/prompt.py converts to the same bytes.
' - Error signalling is a flag + message buffer (CQ4Err) instead of
'   exceptions; CQ4Encode returns the error code.
' - Defensive edges Python would crash on (non-string tool-call names,
'   non-string part text, tool_calls of the wrong shape) degrade to
'   empty/skipped instead of raising.
' - Arenas: every allocating helper takes the arena ByRef (VerBose Arena
'   is a value struct — allocating through a copy desyncs it).

Include "json.vb"

Public Static CQ4_OK As Integer = 0
Public Static CQ4_ERR_ROLE As Integer = -1    ' unsupported message role / shape
Public Static CQ4_ERR_PART As Integer = -2    ' unsupported content part type
Public Static CQ4_ERR_ARGS As Integer = -3    ' tool arguments not valid / unsupported
Public Static CQ4_ERR_TOOL As Integer = -4    ' unsupported tool spec
Public Static CQ4_ERR_THINK As Integer = -5   ' thinking controls conflict / invalid
Public Static CQ4_ERR_RANGE As Integer = -6   ' pools exhausted
Public Static CQ4_ERR_JSON As Integer = -7    ' malformed input DOM

Public Static CQ4_MAX_SEGS As Integer = 4096
Public Static CQ4_MAX_MSGS As Integer = 256
Public Static CQ4_MAX_CALLS As Integer = 64
Public Static CQ4_MAX_TOOLS As Integer = 64

' Roles (normalized): system, user, assistant, tool
Private Static CQ4_ROLE_SYSTEM As Integer = 0
Private Static CQ4_ROLE_USER As Integer = 1
Private Static CQ4_ROLE_ASSIST As Integer = 2
Private Static CQ4_ROLE_TOOL As Integer = 3

' --- control literals (media combinations pre-joined) ---
Private Static CQ4_IMG_SPAN As Pointer = "<|vision_start|><|image_pad|><|vision_end|>"
Private Static CQ4_VIDEO_SPAN As Pointer = "<|vision_start|><|video_pad|><|vision_end|>"
Private Static CQ4_AUDIO_SPAN As Pointer = "<|audio_start|><|audio_pad|><|audio_end|>"

' --- segment pool (module-static; strings live in the caller's arena) ---
Private Static g_q4SegText(4096) As Pointer
Private Static g_q4SegAllow(4096) As Integer
Private Static g_q4SegTrain(4096) As Integer
Private Static g_q4SegTag(4096) As Pointer
Private Static g_q4SegCount As Integer = 0

' --- scratch segment pool: the assistant content block is rendered here
' first and flushed after the think block (Python renders it into a local
' list and extends the segment list after the think block) ---
Private Static g_q4ScrText(4096) As Pointer
Private Static g_q4ScrAllow(4096) As Integer
Private Static g_q4ScrTrain(4096) As Integer
Private Static g_q4ScrTag(4096) As Pointer
Private Static g_q4ScrCount As Integer = 0
Private Static g_q4ScrOn As Integer = 0

' --- span pool (CQ4RenderSpans) ---
Private Static g_q4PlainStart(4096) As Integer
Private Static g_q4PlainEnd(4096) As Integer
Private Static g_q4PlainCount As Integer = 0
Private Static g_q4Cuts(4096) As Integer
Private Static g_q4CutCount As Integer = 0

' --- error state ---
Private Static g_q4ErrCode As Integer = 0
Private Static g_q4Err(512) As Byte
Private Static g_q4Failed As Integer = 0

' --- message pool (DOM node ids + normalized roles) ---
Private Static g_q4MsgIds(256) As Integer
Private Static g_q4Role(256) As Integer
Private Static g_q4MsgCount As Integer = 0

' --- assistant tool-call id map (tool-result reordering) ---
Private Static g_q4CallIds(64) As Pointer
Private Static g_q4CallPos(64) As Integer
Private Static g_q4CallCount As Integer = 0

' --- tool-call argument pairs (current call) ---
Private Static g_q4PairKeys(64) As Pointer
Private Static g_q4PairVals(64) As Pointer
Private Static g_q4PairCount As Integer = 0

' --- tool reorder run ---
Private Static g_q4RunMsgs(256) As Integer
Private Static g_q4RunPos(256) As Integer
Private Static g_q4RunCount As Integer = 0

' =============================================================================
' error plumbing
' =============================================================================

Public Function CQ4Err() As Pointer
  Return AddressOf(g_q4Err(0))
End Function

Public Function CQ4ErrorCode() As Integer
  Return g_q4ErrCode
End Function

Private Sub CQ4Fail(code As Integer, msg As Pointer)
  If g_q4Failed = 0 Then
    g_q4Failed = 1
    g_q4ErrCode = code
    Dim i As Integer = 0
    While i < 510 Do
      Dim c As Integer = Long(msg(i)) And 255
      If c = 0 Then
        Break
      End If
      g_q4Err(i) = Byte(c)
      i = i + 1
    End While
    g_q4Err(i) = 0
  End If
End Sub

' =============================================================================
' byte-level string helpers (measured allocation; StrBuilder does not grow)
' =============================================================================

' Append s to buf at pos (buf must have room); returns the new pos.
Private Function CQ4CopyTo(buf As Pointer, pos As Integer, s As Pointer) As Integer
  If IsNull(s) Then
    Return pos
  End If
  Dim i As Integer = 0
  While s(i) <> 0 Do
    buf(pos + i) = s(i)
    i = i + 1
  End While
  Return pos + i
End Function

Private Function CQ4Len(s As Pointer) As Integer
  If IsNull(s) Then
    Return 0
  End If
  Return StrLen(s)
End Function

' =============================================================================
' segment appenders + accessors
' =============================================================================

' One segment into the active pool (scratch when CQ4ScrOn, else main).
Private Sub CQ4Push(text As Pointer, allow As Integer, trainable As Integer, tag As Pointer)
  If g_q4Failed = 1 Then
    Return
  End If
  If CQ4Len(text) = 0 Then
    Return
  End If
  If g_q4ScrOn = 1 Then
    If g_q4ScrCount >= CQ4_MAX_SEGS Then
      CQ4Fail(CQ4_ERR_RANGE, "too many segments")
      Return
    End If
    g_q4ScrText(g_q4ScrCount) = text
    g_q4ScrAllow(g_q4ScrCount) = allow
    g_q4ScrTrain(g_q4ScrCount) = trainable
    g_q4ScrTag(g_q4ScrCount) = tag
    g_q4ScrCount = g_q4ScrCount + 1
    Return
  End If
  If g_q4SegCount >= CQ4_MAX_SEGS Then
    CQ4Fail(CQ4_ERR_RANGE, "too many segments")
    Return
  End If
  g_q4SegText(g_q4SegCount) = text
  g_q4SegAllow(g_q4SegCount) = allow
  g_q4SegTrain(g_q4SegCount) = trainable
  g_q4SegTag(g_q4SegCount) = tag
  g_q4SegCount = g_q4SegCount + 1
End Sub

' scaffolding (control tokens recognized)
Private Sub CQ4Sp(ByRef a As Arena, text As Pointer, trainable As Integer, tag As Pointer)
  CQ4Push(text, 1, trainable, tag)
End Sub

' data (control tokens NOT recognized -> anti-injection)
Private Sub CQ4Dt(ByRef a As Arena, text As Pointer, trainable As Integer, tag As Pointer)
  CQ4Push(text, 0, trainable, tag)
End Sub

' Move the scratch buffer's segments into the main pool (assistant content
' block, flushed after the think block).
Private Sub CQ4FlushScratch()
  Dim i As Integer = 0
  g_q4ScrOn = 0
  While i < g_q4ScrCount Do
    CQ4Push(g_q4ScrText(i), g_q4ScrAllow(i), g_q4ScrTrain(i), g_q4ScrTag(i))
    i = i + 1
  End While
  g_q4ScrCount = 0
End Sub

Public Function CQ4SegCount() As Integer
  Return g_q4SegCount
End Function

Public Function CQ4SegText(i As Integer) As Pointer
  If (i < 0) Or (i >= g_q4SegCount) Then
    Return 0
  End If
  Return g_q4SegText(i)
End Function

Public Function CQ4SegAllow(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4SegCount) Then
    Return 0
  End If
  Return g_q4SegAllow(i)
End Function

Public Function CQ4SegTrain(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4SegCount) Then
    Return 0
  End If
  Return g_q4SegTrain(i)
End Function

Public Function CQ4SegTag(i As Integer) As Pointer
  If (i < 0) Or (i >= g_q4SegCount) Then
    Return 0
  End If
  Return g_q4SegTag(i)
End Function

' =============================================================================
' Python-style json.dumps (", "/": " separators, raw UTF-8)
' =============================================================================

Private Sub CQ4DumpNode(ByRef w As JsonWriter, doc As JsonDoc, id As Integer, depth As Integer)
  If g_q4Failed = 1 Then
    Return
  End If
  If depth > 24 Then
    CQ4Fail(CQ4_ERR_JSON, "value nesting too deep")
    JwPutStr(ByRef w, "null")
    Return
  End If
  Dim kind As Integer = JsonKindOf(ByRef doc, id)
  If kind = 5 Then
    JwPutEscapedBytes(ByRef w, JsonAsString(ByRef doc, id, ""), JsonStrLen(ByRef doc, id))
    Return
  End If
  If kind = 3 Then
    JwPutLongRaw(ByRef w, JsonAsLong(ByRef doc, id, 0))
    Return
  End If
  If kind = 4 Then
    JwPutDoubleRaw(ByRef w, JsonAsDouble(ByRef doc, id, 0.0))
    Return
  End If
  If kind = 2 Then
    If JsonAsBool(ByRef doc, id, False) Then
      JwPutStr(ByRef w, "true")
    Else
      JwPutStr(ByRef w, "false")
    End If
    Return
  End If
  If kind = 1 Then
    JwPutStr(ByRef w, "null")
    Return
  End If
  If kind = 6 Then
    ' array
    JwPutByte(ByRef w, 91)
    Dim first As Integer = 1
    Dim elem As Integer = JsonFirst(ByRef doc, id)
    While elem >= 0 Do
      If first = 0 Then
        JwPutStr(ByRef w, ", ")
      End If
      first = 0
      CQ4DumpNode(ByRef w, doc, elem, depth + 1)
      elem = JsonNext(ByRef doc, elem)
    End While
    JwPutByte(ByRef w, 93)
    Return
  End If
  If kind = 7 Then
    ' object — insertion order, ", " between members, ": " after keys
    JwPutByte(ByRef w, 123)
    Dim first2 As Integer = 1
    Dim mem As Integer = JsonFirst(ByRef doc, id)
    While mem >= 0 Do
      If first2 = 0 Then
        JwPutStr(ByRef w, ", ")
      End If
      first2 = 0
      Dim k As Pointer = JsonKey(ByRef doc, mem)
      JwPutEscapedBytes(ByRef w, k, StrLen(k))
      JwPutByte(ByRef w, 58)
      JwPutByte(ByRef w, 32)
      CQ4DumpNode(ByRef w, doc, mem, depth + 1)
      mem = JsonNext(ByRef doc, mem)
    End While
    JwPutByte(ByRef w, 125)
    Return
  End If
  JwPutStr(ByRef w, "null")
End Sub

' json.dumps(value, ensure_ascii=False) for one DOM node; 0 on failure.
Private Function CQ4Dumps(ByRef a As Arena, doc As JsonDoc, id As Integer) As Pointer
  ' Python separators add at most one byte per separator position; the
  ' compact measure already counts one per child/member, so x2+slack is
  ' a safe upper bound.
  Dim need As Integer = JsonMeasureNode(ByRef doc, id, 0) * 2 + 32
  Dim w As JsonWriter = JwNew(ByRef a, need)
  CQ4DumpNode(ByRef w, doc, id, 0)
  If g_q4Failed = 1 Then
    Return 0
  End If
  Dim s As Pointer = JwFinish(ByRef w)
  If w.overflow Then
    CQ4Fail(CQ4_ERR_RANGE, "value too large to stringify")
    Return 0
  End If
  Return s
End Function

' _as_text: a string stays verbatim; anything else is json.dumps'd.
Private Function CQ4AsText(ByRef a As Arena, doc As JsonDoc, id As Integer) As Pointer
  If id < 0 Then
    Return "null"
  End If
  If JsonIsString(ByRef doc, id) Then
    Return JsonAsString(ByRef doc, id, "")
  End If
  Dim s As Pointer = CQ4Dumps(ByRef a, doc, id)
  If IsNull(s) Then
    CQ4Fail(CQ4_ERR_ARGS, "argument value not renderable")
  End If
  Return s
End Function

' str(call_id) for the reorder map: strings verbatim, ints decimal.
Private Function CQ4IdText(ByRef a As Arena, doc As JsonDoc, id As Integer) As Pointer
  If id < 0 Then
    Return 0
  End If
  If JsonIsString(ByRef doc, id) Then
    Return JsonAsString(ByRef doc, id, "")
  End If
  If JsonIsInt(ByRef doc, id) Then
    Return LongToStr(ByRef a, JsonAsLong(ByRef doc, id, 0))
  End If
  Return 0
End Function

' =============================================================================
' whitespace trims (ASCII set; see header divergences)
' =============================================================================

Private Function CQ4IsWs(c As Integer) As Boolean
  Return (c = 32) Or (c = 9) Or (c = 10) Or (c = 11) Or (c = 12) Or (c = 13)
End Function

Private Function CQ4Lstrip(ByRef a As Arena, s As Pointer) As Pointer
  Dim i As Integer = 0
  Dim n As Integer = CQ4Len(s)
  While (i < n) And CQ4IsWs(Long(s(i)) And 255) Do
    i = i + 1
  End While
  If i = 0 Then
    Return s
  End If
  If i >= n Then
    Return ""
  End If
  Return StrSubstr(ByRef a, s, i, n - i)
End Function

Private Function CQ4Rstrip(ByRef a As Arena, s As Pointer) As Pointer
  Dim n As Integer = CQ4Len(s)
  Dim j As Integer = n - 1
  While (j >= 0) And CQ4IsWs(Long(s(j)) And 255) Do
    j = j - 1
  End While
  If j = n - 1 Then
    Return s
  End If
  If j < 0 Then
    Return ""
  End If
  Return StrSubstr(ByRef a, s, 0, j + 1)
End Function

Private Function CQ4Strip(ByRef a As Arena, s As Pointer) As Pointer
  Return CQ4Rstrip(ByRef a, CQ4Lstrip(ByRef a, s))
End Function

' =============================================================================
' reasoning_content -> think-block text (_reasoning_to_text)
' =============================================================================

Private Function CQ4ReasoningText(ByRef a As Arena, doc As JsonDoc, id As Integer) As Pointer
  If id < 0 Then
    Return ""
  End If
  Dim kind As Integer = JsonKindOf(ByRef doc, id)
  If kind = 1 Then
    Return ""
  End If
  If kind = 5 Then
    Return JsonAsString(ByRef doc, id, "")
  End If
  If kind = 6 Then
    ' list of parts: text parts concatenate, anything else stringifies.
    ' Measure first (StrBuilder does not grow), then copy.
    Dim total As Integer = 0
    Dim part As Integer = JsonFirst(ByRef doc, id)
    While part >= 0 Do
      Dim pk As Integer = JsonKindOf(ByRef doc, part)
      If pk = 5 Then
        total = total + CQ4Len(JsonAsString(ByRef doc, part, ""))
      Else
        If pk = 7 Then
          Dim typeNode As Integer = JsonGet(ByRef doc, part, "type")
          Dim isTextPart As Integer = 0
          If (typeNode < 0) Or JsonIsNull(ByRef doc, typeNode) Then
            isTextPart = 1
          Else
            If (JsonKindOf(ByRef doc, typeNode) = 5) And StrEq(JsonAsString(ByRef doc, typeNode, ""), "text") Then
              isTextPart = 1
            End If
          End If
          If isTextPart = 1 Then
            Dim tNode As Integer = JsonGet(ByRef doc, part, "text")
            If JsonIsString(ByRef doc, tNode) Then
              total = total + CQ4Len(JsonAsString(ByRef doc, tNode, ""))
            Else
              If tNode >= 0 Then
                total = total + CQ4Len(CQ4Dumps(ByRef a, doc, tNode))
              End If
            End If
          Else
            total = total + CQ4Len(CQ4Dumps(ByRef a, doc, part))
          End If
        Else
          total = total + CQ4Len(CQ4Dumps(ByRef a, doc, part))
        End If
      End If
      If g_q4Failed = 1 Then
        Return ""
      End If
      part = JsonNext(ByRef doc, part)
    End While
    Dim buf As Pointer = ArenaAllocBytes(ByRef a, total + 1)
    If IsNull(buf) Then
      CQ4Fail(CQ4_ERR_RANGE, "reasoning too large")
      Return ""
    End If
    Dim pos As Integer = 0
    part = JsonFirst(ByRef doc, id)
    While part >= 0 Do
      Dim pk2 As Integer = JsonKindOf(ByRef doc, part)
      If pk2 = 5 Then
        pos = CQ4CopyTo(buf, pos, JsonAsString(ByRef doc, part, ""))
      Else
        If pk2 = 7 Then
          Dim typeNode2 As Integer = JsonGet(ByRef doc, part, "type")
          Dim isTextPart2 As Integer = 0
          If (typeNode2 < 0) Or JsonIsNull(ByRef doc, typeNode2) Then
            isTextPart2 = 1
          Else
            If (JsonKindOf(ByRef doc, typeNode2) = 5) And StrEq(JsonAsString(ByRef doc, typeNode2, ""), "text") Then
              isTextPart2 = 1
            End If
          End If
          If isTextPart2 = 1 Then
            Dim tNode2 As Integer = JsonGet(ByRef doc, part, "text")
            If JsonIsString(ByRef doc, tNode2) Then
              pos = CQ4CopyTo(buf, pos, JsonAsString(ByRef doc, tNode2, ""))
            Else
              If tNode2 >= 0 Then
                pos = CQ4CopyTo(buf, pos, CQ4Dumps(ByRef a, doc, tNode2))
              End If
            End If
          Else
            pos = CQ4CopyTo(buf, pos, CQ4Dumps(ByRef a, doc, part))
          End If
        Else
          pos = CQ4CopyTo(buf, pos, CQ4Dumps(ByRef a, doc, part))
        End If
      End If
      If g_q4Failed = 1 Then
        Return ""
      End If
      part = JsonNext(ByRef doc, part)
    End While
    buf(pos) = 0
    Return buf
  End If
  ' any other scalar: _as_text fallback
  Dim ds4 As Pointer = CQ4AsText(ByRef a, doc, id)
  If IsNull(ds4) Then
    Return ""
  End If
  Return ds4
End Function

' =============================================================================
' tool-call arguments -> ordered (key, value) pairs (_normalize_arguments)
' =============================================================================

' One object member -> a pair; strings are copied into the caller's arena
' (a sub-parse arena may die before the segments do).
Private Sub CQ4AddPairMember(ByRef a As Arena, doc As JsonDoc, memNode As Integer)
  If g_q4PairCount >= CQ4_MAX_CALLS Then
    CQ4Fail(CQ4_ERR_RANGE, "too many argument pairs")
    Return
  End If
  Dim k As Pointer = StrCopy(ByRef a, JsonKey(ByRef doc, memNode))
  If IsNull(k) Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return
  End If
  Dim v As Pointer = 0
  If JsonIsString(ByRef doc, memNode) Then
    v = StrCopy(ByRef a, JsonAsString(ByRef doc, memNode, ""))
  Else
    v = CQ4AsText(ByRef a, doc, memNode)
    If Not IsNull(v) Then
      Dim vc As Pointer = StrCopy(ByRef a, v)
      If IsNull(vc) Then
        CQ4Fail(CQ4_ERR_RANGE, "out of memory")
        Return
      End If
      v = vc
    End If
  End If
  If IsNull(v) Then
    If g_q4Failed = 0 Then
      CQ4Fail(CQ4_ERR_ARGS, "argument value not renderable")
    End If
    Return
  End If
  g_q4PairKeys(g_q4PairCount) = k
  g_q4PairVals(g_q4PairCount) = v
  g_q4PairCount = g_q4PairCount + 1
End Sub

' Fills the pair pool from the arguments node. 0 = ok.
Private Function CQ4NormArgs(ByRef a As Arena, doc As JsonDoc, argsId As Integer) As Integer
  g_q4PairCount = 0
  If argsId < 0 Then
    Return CQ4_OK
  End If
  Dim kind As Integer = JsonKindOf(ByRef doc, argsId)
  If kind = 1 Then
    Return CQ4_OK
  End If
  If kind = 5 Then
    ' JSON string: strip, empty -> [], else parse strictly
    Dim raw As Pointer = JsonAsString(ByRef doc, argsId, "")
    Dim stripped As Pointer = CQ4Strip(ByRef a, raw)
    If CQ4Len(stripped) = 0 Then
      Return CQ4_OK
    End If
    Dim pa As Arena = ArenaCreate(262144)
    Dim adoc As JsonDoc = JsonParse(ByRef pa, stripped)
    If (Not adoc.ok) Or (adoc.root < 0) Then
      ArenaDestroy(ByRef pa)
      CQ4Fail(CQ4_ERR_ARGS, "tool arguments not valid JSON")
      Return CQ4_ERR_ARGS
    End If
    Dim rkind As Integer = JsonKindOf(ByRef adoc, adoc.root)
    If rkind = 7 Then
      Dim mem As Integer = JsonFirst(ByRef adoc, adoc.root)
      While mem >= 0 Do
        CQ4AddPairMember(ByRef a, adoc, mem)
        If g_q4Failed = 1 Then
          ArenaDestroy(ByRef pa)
          Return CQ4_ERR_ARGS
        End If
        mem = JsonNext(ByRef adoc, mem)
      End While
    Else
      If rkind = 6 Then
        Dim item As Integer = JsonFirst(ByRef adoc, adoc.root)
        While item >= 0 Do
          If JsonKindOf(ByRef adoc, item) <> 7 Then
            ArenaDestroy(ByRef pa)
            CQ4Fail(CQ4_ERR_ARGS, "list argument element must be dict")
            Return CQ4_ERR_ARGS
          End If
          Dim sub2 As Integer = JsonFirst(ByRef adoc, item)
          While sub2 >= 0 Do
            CQ4AddPairMember(ByRef a, adoc, sub2)
            If g_q4Failed = 1 Then
              ArenaDestroy(ByRef pa)
              Return CQ4_ERR_ARGS
            End If
            sub2 = JsonNext(ByRef adoc, sub2)
          End While
          item = JsonNext(ByRef adoc, item)
        End While
      Else
        ArenaDestroy(ByRef pa)
        CQ4Fail(CQ4_ERR_ARGS, "unsupported arguments type")
        Return CQ4_ERR_ARGS
      End If
    End If
    ArenaDestroy(ByRef pa)
    Return CQ4_OK
  End If
  If kind = 7 Then
    ' dict (Hugging Face form): insertion-order items
    Dim mem2 As Integer = JsonFirst(ByRef doc, argsId)
    While mem2 >= 0 Do
      CQ4AddPairMember(ByRef a, doc, mem2)
      If g_q4Failed = 1 Then
        Return CQ4_ERR_ARGS
      End If
      mem2 = JsonNext(ByRef doc, mem2)
    End While
    Return CQ4_OK
  End If
  If kind = 6 Then
    ' list of dicts: expand in order
    Dim item2 As Integer = JsonFirst(ByRef doc, argsId)
    While item2 >= 0 Do
      If JsonKindOf(ByRef doc, item2) <> 7 Then
        CQ4Fail(CQ4_ERR_ARGS, "list argument element must be dict")
        Return CQ4_ERR_ARGS
      End If
      Dim sub3 As Integer = JsonFirst(ByRef doc, item2)
      While sub3 >= 0 Do
        CQ4AddPairMember(ByRef a, doc, sub3)
        If g_q4Failed = 1 Then
          Return CQ4_ERR_ARGS
        End If
        sub3 = JsonNext(ByRef doc, sub3)
      End While
      item2 = JsonNext(ByRef doc, item2)
    End While
    Return CQ4_OK
  End If
  CQ4Fail(CQ4_ERR_ARGS, "unsupported arguments type")
  Return CQ4_ERR_ARGS
End Function

' =============================================================================
' assistant tool-call id map (for _reorder_tool_results)
' =============================================================================

' Every list entry advances the 1-based position, malformed/id-less
' entries are skipped, and duplicate ids retain their first occurrence.
Private Sub CQ4BuildCallMap(ByRef a As Arena, doc As JsonDoc, callsId As Integer)
  g_q4CallCount = 0
  If callsId < 0 Then
    Return
  End If
  If JsonKindOf(ByRef doc, callsId) <> 6 Then
    Return
  End If
  Dim pos As Integer = 0
  Dim tc As Integer = JsonFirst(ByRef doc, callsId)
  While tc >= 0 Do
    pos = pos + 1
    If JsonKindOf(ByRef doc, tc) = 7 Then
      Dim idNode As Integer = JsonGet(ByRef doc, tc, "id")
      If (idNode >= 0) And (Not JsonIsNull(ByRef doc, idNode)) Then
        Dim idText As Pointer = CQ4IdText(ByRef a, doc, idNode)
        If Not IsNull(idText) Then
          Dim dup As Integer = 0
          Dim j As Integer = 0
          While j < g_q4CallCount Do
            If StrEq(g_q4CallIds(j), idText) Then
              dup = 1
              Break
            End If
            j = j + 1
          End While
          If (dup = 0) And (g_q4CallCount < CQ4_MAX_CALLS) Then
            g_q4CallIds(g_q4CallCount) = idText
            g_q4CallPos(g_q4CallCount) = pos
            g_q4CallCount = g_q4CallCount + 1
          End If
        End If
      End If
    End If
    tc = JsonNext(ByRef doc, tc)
  End While
End Sub

' =============================================================================
' renderers
' =============================================================================

' _render_content: string / list-of-parts / other-scalar fallback.
Private Sub CQ4RenderContent(ByRef a As Arena, doc As JsonDoc, contentId As Integer, tag As Pointer, trainable As Integer)
  If g_q4Failed = 1 Then
    Return
  End If
  If contentId < 0 Then
    Return
  End If
  Dim kind As Integer = JsonKindOf(ByRef doc, contentId)
  If kind = 1 Then
    Return
  End If
  If kind = 5 Then
    CQ4Dt(ByRef a, JsonAsString(ByRef doc, contentId, ""), trainable, tag)
    Return
  End If
  If kind = 6 Then
    Dim part As Integer = JsonFirst(ByRef doc, contentId)
    While part >= 0 Do
      Dim pk As Integer = JsonKindOf(ByRef doc, part)
      If pk = 5 Then
        CQ4Dt(ByRef a, JsonAsString(ByRef doc, part, ""), trainable, tag)
      Else
        If pk <> 7 Then
          CQ4Fail(CQ4_ERR_PART, "content part must be a string or object")
          Return
        End If
        Dim typeNode As Integer = JsonGet(ByRef doc, part, "type")
        If (typeNode < 0) Or (JsonKindOf(ByRef doc, typeNode) <> 5) Then
          CQ4Fail(CQ4_ERR_PART, "content part without a type")
          Return
        End If
        Dim ptype As Pointer = JsonAsString(ByRef doc, typeNode, "")
        If StrEq(ptype, "text") Then
          Dim tNode As Integer = JsonGet(ByRef doc, part, "text")
          If JsonIsString(ByRef doc, tNode) Then
            CQ4Dt(ByRef a, JsonAsString(ByRef doc, tNode, ""), trainable, tag)
          Else
            CQ4Dt(ByRef a, "", trainable, tag)
          End If
        Else
          If StrEq(ptype, "image") Or StrEq(ptype, "image_url") Then
            CQ4Sp(ByRef a, CQ4_IMG_SPAN, 0, StrConcat3(ByRef a, tag, "/image", ""))
          Else
            If StrEq(ptype, "video") Or StrEq(ptype, "video_url") Then
              CQ4Sp(ByRef a, CQ4_VIDEO_SPAN, 0, StrConcat3(ByRef a, tag, "/video", ""))
            Else
              If StrEq(ptype, "audio") Or StrEq(ptype, "audio_url") Then
                CQ4Sp(ByRef a, CQ4_AUDIO_SPAN, 0, StrConcat3(ByRef a, tag, "/audio", ""))
              Else
                CQ4Fail(CQ4_ERR_PART, "unsupported content part type")
                Return
              End If
            End If
          End If
        End If
      End If
      If g_q4Failed = 1 Then
        Return
      End If
      part = JsonNext(ByRef doc, part)
    End While
    Return
  End If
  ' any other scalar (dict/bool/number): stringify defensively as data
  Dim s As Pointer = CQ4AsText(ByRef a, doc, contentId)
  If Not IsNull(s) Then
    CQ4Dt(ByRef a, s, trainable, tag)
  End If
End Sub

' {"type": "function", "function": <inner dumps>} — the wrap form, dumped
' with Python separators without building DOM.
Private Function CQ4WrapDump(ByRef a As Arena, doc As JsonDoc, innerId As Integer) As Pointer
  Dim inner As Pointer = CQ4Dumps(ByRef a, doc, innerId)
  If IsNull(inner) Then
    Return 0
  End If
  Dim prefix As Pointer = "{\"type\": \"function\", \"function\": "
  Dim total As Integer = StrLen(prefix) + StrLen(inner) + 2
  Dim buf As Pointer = ArenaAllocBytes(ByRef a, total + 1)
  If IsNull(buf) Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return 0
  End If
  Dim pos As Integer = CQ4CopyTo(buf, 0, prefix)
  pos = CQ4CopyTo(buf, pos, inner)
  buf(pos) = 125
  pos = pos + 1
  buf(pos) = 0
  Return buf
End Function

' The tools block (schema dumps + format example) into the target system turn.
Private Sub CQ4RenderToolsBlock(ByRef a As Arena, doc As JsonDoc, toolsId As Integer)
  CQ4Sp(ByRef a, "# Tools\n\nYou may call one or more functions to assist with the user query.\n\nYou are provided with function signatures within <tools></tools> XML tags:\n<tools>\n", 0, "tools/prose")
  Dim t As Integer = JsonFirst(ByRef doc, toolsId)
  While t >= 0 Do
    If g_q4Failed = 1 Then
      Return
    End If
    If JsonKindOf(ByRef doc, t) <> 7 Then
      CQ4Fail(CQ4_ERR_TOOL, "unsupported tool spec")
      Return
    End If
    ' normalize: keep type=function specs; wrap bare/legacy ones
    Dim typeNode As Integer = JsonGet(ByRef doc, t, "type")
    Dim fnNode As Integer = JsonGet(ByRef doc, t, "function")
    Dim dump As Pointer = 0
    If (JsonKindOf(ByRef doc, typeNode) = 5) And StrEq(JsonAsString(ByRef doc, typeNode, ""), "function") And (fnNode >= 0) Then
      dump = CQ4Dumps(ByRef a, doc, t)
    Else
      If fnNode >= 0 Then
        dump = CQ4WrapDump(ByRef a, doc, fnNode)
      Else
        dump = CQ4WrapDump(ByRef a, doc, t)
      End If
    End If
    If IsNull(dump) Then
      If g_q4Failed = 0 Then
        CQ4Fail(CQ4_ERR_TOOL, "tool spec not renderable")
      End If
      Return
    End If
    CQ4Dt(ByRef a, dump, 0, "tools/schema")
    CQ4Sp(ByRef a, "\n", 0, "tools/sep")
    t = JsonNext(ByRef doc, t)
  End While
  CQ4Sp(ByRef a, "</tools>\n\nIf you choose to call a function, use exactly this format:\n", 0, "tools/prose2")
  CQ4Sp(ByRef a, "<tool_call>\n", 0, "tools/ex")
  CQ4Dt(ByRef a, "<function={function-name}>\n<parameter={parameter-name}>\n{parameter-value}\n</parameter>\n</function>\n", 0, "tools/ex")
  CQ4Sp(ByRef a, "</tool_call>", 0, "tools/ex")
End Sub

' One system turn. msgId < 0: synthetic (synthContent is the whole content).
Private Sub CQ4RenderSystem(ByRef a As Arena, doc As JsonDoc, msgId As Integer, synthContent As Pointer, toolsId As Integer)
  If g_q4Failed = 1 Then
    Return
  End If
  CQ4Sp(ByRef a, "<|im_start|>system\n", 0, "sys/role")
  Dim before As Integer = g_q4SegCount
  If msgId < 0 Then
    CQ4Dt(ByRef a, synthContent, 0, "sys/content")
  Else
    CQ4RenderContent(ByRef a, doc, JsonGet(ByRef doc, msgId, "content"), "sys/content", 0)
  End If
  If g_q4Failed = 1 Then
    Return
  End If
  If toolsId >= 0 Then
    ' Zero-text cache anchors must not introduce a separator.
    If g_q4SegCount > before Then
      CQ4Sp(ByRef a, "\n\n", 0, "sys/sep")
    End If
    CQ4RenderToolsBlock(ByRef a, doc, toolsId)
  End If
  CQ4Sp(ByRef a, "<|im_end|>\n", 0, "sys/role")
End Sub

Private Sub CQ4RenderUser(ByRef a As Arena, doc As JsonDoc, msgId As Integer)
  If g_q4Failed = 1 Then
    Return
  End If
  CQ4Sp(ByRef a, "<|im_start|>user\n", 0, "user/role")
  CQ4RenderContent(ByRef a, doc, JsonGet(ByRef doc, msgId, "content"), "user/content", 0)
  CQ4Sp(ByRef a, "<|im_end|>\n", 0, "user/role")
End Sub

Private Sub CQ4RenderToolMsg(ByRef a As Arena, doc As JsonDoc, msgId As Integer)
  If g_q4Failed = 1 Then
    Return
  End If
  CQ4Sp(ByRef a, "<|im_start|>tool\n", 0, "tool/role")
  CQ4RenderContent(ByRef a, doc, JsonGet(ByRef doc, msgId, "content"), "tool/content", 0)
  ' Association IDs and legacy <tool_response> wrappers are not rendered.
  CQ4Sp(ByRef a, "\n<|im_end|>\n", 0, "tool/role")
End Sub

' One tool call's three segments: open (special), body (one data segment —
' splitting it would create impossible BPE boundaries), close (special).
Private Sub CQ4ToolCallSegs(ByRef a As Arena, doc As JsonDoc, tcId As Integer, trainable As Integer)
  If g_q4Failed = 1 Then
    Return
  End If
  ' _tc_fields: a function object wins, else the flat form
  Dim name As Pointer = ""
  Dim argsId As Integer = -1
  Dim fnId As Integer = JsonGet(ByRef doc, tcId, "function")
  If (fnId >= 0) And (JsonKindOf(ByRef doc, fnId) = 7) Then
    Dim nNode As Integer = JsonGet(ByRef doc, fnId, "name")
    If JsonIsString(ByRef doc, nNode) Then
      name = JsonAsString(ByRef doc, nNode, "")
    End If
    argsId = JsonGet(ByRef doc, fnId, "arguments")
  Else
    Dim nNode2 As Integer = JsonGet(ByRef doc, tcId, "name")
    If JsonIsString(ByRef doc, nNode2) Then
      name = JsonAsString(ByRef doc, nNode2, "")
    End If
    argsId = JsonGet(ByRef doc, tcId, "arguments")
  End If
  If CQ4NormArgs(ByRef a, doc, argsId) <> 0 Then
    Return
  End If
  ' body: "<function=" name ">\n" + pairs + "</function>\n" (measured;
  ' the per-pair close "\n</parameter" + ">" + "\n" is 14 bytes)
  Dim total As Integer = 10 + CQ4Len(name) + 2 + 12
  Dim pi As Integer = 0
  While pi < g_q4PairCount Do
    total = total + 11 + CQ4Len(g_q4PairKeys(pi)) + 2 + CQ4Len(g_q4PairVals(pi)) + 14
    pi = pi + 1
  End While
  Dim buf As Pointer = ArenaAllocBytes(ByRef a, total + 1)
  If IsNull(buf) Then
    CQ4Fail(CQ4_ERR_RANGE, "tool call body too large")
    Return
  End If
  Dim pos As Integer = 0
  pos = CQ4CopyTo(buf, pos, "<function=")
  pos = CQ4CopyTo(buf, pos, name)
  pos = CQ4CopyTo(buf, pos, ">\n")
  pi = 0
  While pi < g_q4PairCount Do
    pos = CQ4CopyTo(buf, pos, "<parameter=")
    pos = CQ4CopyTo(buf, pos, g_q4PairKeys(pi))
    pos = CQ4CopyTo(buf, pos, ">\n")
    pos = CQ4CopyTo(buf, pos, g_q4PairVals(pi))
    pos = CQ4CopyTo(buf, pos, "\n</parameter>\n")
    pi = pi + 1
  End While
  pos = CQ4CopyTo(buf, pos, "</function>\n")
  buf(pos) = 0
  CQ4Sp(ByRef a, "<tool_call>\n", trainable, "tc/open")
  CQ4Dt(ByRef a, buf, trainable, "tc/body")
  CQ4Sp(ByRef a, "</tool_call>", trainable, "tc/close")
End Sub

' One assistant turn. skipReasoning: preserve_thinking=False before the
' last user turn. thinkingOff: the generation region pre-closes the think.
' Segment order (as the reference): role, think, reasoning, /think,
' content block, tool calls, im_end, newline.
Private Sub CQ4RenderAssistant(ByRef a As Arena, doc As JsonDoc, msgId As Integer, thinkingOff As Integer, skipReasoning As Integer)
  If g_q4Failed = 1 Then
    Return
  End If
  CQ4Sp(ByRef a, "<|im_start|>assistant\n", 0, "asst/role")
  ' content block rendered into the scratch buffer first
  g_q4ScrOn = 1
  g_q4ScrCount = 0
  CQ4RenderContent(ByRef a, doc, JsonGet(ByRef doc, msgId, "content"), "asst/content", 1)
  If g_q4Failed = 1 Then
    g_q4ScrOn = 0
    Return
  End If
  ' Canonicalize only the OUTER data-text boundaries of the content block,
  ' stopping at the first media/control segment (cache-key stability).
  Dim k As Integer = 0
  While k < g_q4ScrCount Do
    Dim txt As Pointer = g_q4ScrText(k)
    If CQ4Len(txt) > 0 Then
      If g_q4ScrAllow(k) = 1 Then
        Break
      End If
      Dim lt As Pointer = CQ4Lstrip(ByRef a, txt)
      g_q4ScrText(k) = lt
      If CQ4Len(lt) > 0 Then
        Break
      End If
    End If
    k = k + 1
  End While
  Dim k2 As Integer = g_q4ScrCount - 1
  While k2 >= 0 Do
    Dim txt2 As Pointer = g_q4ScrText(k2)
    If CQ4Len(txt2) > 0 Then
      If g_q4ScrAllow(k2) = 1 Then
        Break
      End If
      Dim rt As Pointer = CQ4Rstrip(ByRef a, txt2)
      g_q4ScrText(k2) = rt
      If CQ4Len(rt) > 0 Then
        Break
      End If
    End If
    k2 = k2 - 1
  End While
  ' the think block goes to the MAIN pool; the content block stays in
  ' scratch until after it (the reference extends the segment list with
  ' the content block after the think block)
  g_q4ScrOn = 0
  ' Every historical assistant turn has exactly one tight think block.
  Dim rtext As Pointer = ""
  If skipReasoning = 0 Then
    Dim reasoningId As Integer = JsonGet(ByRef doc, msgId, "reasoning_content")
    If reasoningId < 0 Then
      reasoningId = JsonGet(ByRef doc, msgId, "reasoning")
    End If
    rtext = CQ4ReasoningText(ByRef a, doc, reasoningId)
  End If
  rtext = CQ4Strip(ByRef a, rtext)
  If g_q4Failed = 1 Then
    g_q4ScrOn = 0
    Return
  End If
  CQ4Sp(ByRef a, "<think>", 0, "asst/think")
  CQ4Dt(ByRef a, rtext, 1, "asst/think")
  Dim thinkCloseTrain As Integer = 1
  If (thinkingOff = 1) And (CQ4Len(rtext) = 0) Then
    thinkCloseTrain = 0
  End If
  CQ4Sp(ByRef a, "</think>", thinkCloseTrain, "asst/think")
  ' the content block goes after the think block, then the calls
  CQ4FlushScratch()
  Dim callsId As Integer = JsonGet(ByRef doc, msgId, "tool_calls")
  If (callsId >= 0) And (JsonKindOf(ByRef doc, callsId) = 6) Then
    Dim tc As Integer = JsonFirst(ByRef doc, callsId)
    While tc >= 0 Do
      CQ4ToolCallSegs(ByRef a, doc, tc, 1)
      If g_q4Failed = 1 Then
        Return
      End If
      tc = JsonNext(ByRef doc, tc)
    End While
  End If
  CQ4Sp(ByRef a, "<|im_end|>", 1, "asst/role")
  CQ4Sp(ByRef a, "\n", 0, "asst/role")
End Sub

' =============================================================================
' CQ4Encode — the whole conversation
' =============================================================================

Public Function CQ4Encode(ByRef a As Arena, doc As JsonDoc, msgsId As Integer, toolsId As Integer, addGen As Integer, enableThinking As Integer, reasoningEffort As Pointer, preserveThinking As Integer) As Integer
  ' --- reset ---
  g_q4Failed = 0
  g_q4ErrCode = 0
  g_q4SegCount = 0
  g_q4ScrCount = 0
  g_q4ScrOn = 0
  g_q4MsgCount = 0
  g_q4CallCount = 0
  g_q4PairCount = 0
  g_q4PlainCount = 0
  g_q4CutCount = 0
  Dim zi As Integer = 0
  While zi < 512 Do
    g_q4Err(zi) = 0
    zi = zi + 1
  End While

  ' --- thinking controls (normalize_thinking_controls) ---
  If (enableThinking <> -1) And (enableThinking <> 0) And (enableThinking <> 1) Then
    CQ4Fail(CQ4_ERR_THINK, "unsupported enable_thinking value: expected true, false, or unset")
    Return g_q4ErrCode
  End If
  If Not IsNull(reasoningEffort) Then
    If Not ((StrEq(reasoningEffort, "xhigh")) Or (StrEq(reasoningEffort, "high")) Or (StrEq(reasoningEffort, "low")) Or (StrEq(reasoningEffort, "off"))) Then
      CQ4Fail(CQ4_ERR_THINK, "unsupported reasoning_effort value: expected xhigh, high, low or off")
      Return g_q4ErrCode
    End If
  End If
  If (preserveThinking <> -1) And (preserveThinking <> 0) And (preserveThinking <> 1) Then
    CQ4Fail(CQ4_ERR_THINK, "unsupported preserve_thinking value: expected true, false, or unset")
    Return g_q4ErrCode
  End If
  ' THINKING_MAPPING: (enable, effort) -> effective effort or conflict
  Dim eff As Pointer = 0
  If enableThinking = -1 Then
    If IsNull(reasoningEffort) Then
      eff = "high"
    Else
      eff = reasoningEffort
    End If
  Else
    If enableThinking = 0 Then
      If IsNull(reasoningEffort) Then
        eff = "off"
      Else
        If StrEq(reasoningEffort, "off") Then
          eff = "off"
        Else
          CQ4Fail(CQ4_ERR_THINK, "conflict thinking settings")
          Return g_q4ErrCode
        End If
      End If
    Else
      If IsNull(reasoningEffort) Then
        eff = "high"
      Else
        If StrEq(reasoningEffort, "off") Then
          CQ4Fail(CQ4_ERR_THINK, "conflict thinking settings")
          Return g_q4ErrCode
        End If
        eff = reasoningEffort
      End If
    End If
  End If
  Dim thinkingOff As Integer = 0
  If StrEq(eff, "off") Then
    thinkingOff = 1
  End If
  Dim pt As Integer = 1
  If preserveThinking = 0 Then
    pt = 0
  End If

  ' --- messages pool + role normalization ---
  If msgsId < 0 Then
    CQ4Fail(CQ4_ERR_JSON, "messages are required")
    Return g_q4ErrCode
  End If
  If JsonKindOf(ByRef doc, msgsId) <> 6 Then
    CQ4Fail(CQ4_ERR_JSON, "messages must be a list")
    Return g_q4ErrCode
  End If
  Dim mCount As Integer = JsonLen(ByRef doc, msgsId)
  If mCount > CQ4_MAX_MSGS Then
    CQ4Fail(CQ4_ERR_RANGE, "too many messages")
    Return g_q4ErrCode
  End If
  Dim mi As Integer = 0
  While mi < mCount Do
    Dim mNode As Integer = JsonAt(ByRef doc, msgsId, mi)
    If JsonKindOf(ByRef doc, mNode) <> 7 Then
      CQ4Fail(CQ4_ERR_JSON, "message must be an object")
      Return g_q4ErrCode
    End If
    g_q4MsgIds(mi) = mNode
    Dim roleNode As Integer = JsonGet(ByRef doc, mNode, "role")
    If JsonKindOf(ByRef doc, roleNode) <> 5 Then
      CQ4Fail(CQ4_ERR_ROLE, "message without a role string")
      Return g_q4ErrCode
    End If
    Dim role As Pointer = JsonAsString(ByRef doc, roleNode, "")
    ' developer renders as a system turn
    If StrEq(role, "developer") Then
      g_q4Role(mi) = CQ4_ROLE_SYSTEM
    Else
      If StrEq(role, "system") Then
        g_q4Role(mi) = CQ4_ROLE_SYSTEM
      Else
        If StrEq(role, "user") Then
          g_q4Role(mi) = CQ4_ROLE_USER
        Else
          If StrEq(role, "assistant") Then
            g_q4Role(mi) = CQ4_ROLE_ASSIST
          Else
            If StrEq(role, "tool") Then
              g_q4Role(mi) = CQ4_ROLE_TOOL
            Else
              CQ4Fail(CQ4_ERR_ROLE, "unsupported message role")
              Return g_q4ErrCode
            End If
          End If
        End If
      End If
    End If
    mi = mi + 1
  End While
  g_q4MsgCount = mCount

  ' last user turn (preserve_thinking clearing boundary)
  Dim lastUser As Integer = -1
  mi = mCount - 1
  While mi >= 0 Do
    If g_q4Role(mi) = CQ4_ROLE_USER Then
      lastUser = mi
      Break
    End If
    mi = mi - 1
  End While

  ' --- tools validation (_normalize_tools runs up front) ---
  Dim hasTools As Integer = 0
  If toolsId >= 0 Then
    If JsonKindOf(ByRef doc, toolsId) <> 6 Then
      CQ4Fail(CQ4_ERR_TOOL, "tools must be a list")
      Return g_q4ErrCode
    End If
    Dim tCount As Integer = JsonLen(ByRef doc, toolsId)
    If tCount > CQ4_MAX_TOOLS Then
      CQ4Fail(CQ4_ERR_RANGE, "too many tools")
      Return g_q4ErrCode
    End If
    hasTools = tCount
    Dim ti As Integer = 0
    While ti < tCount Do
      If JsonKindOf(ByRef doc, JsonAt(ByRef doc, toolsId, ti)) <> 7 Then
        CQ4Fail(CQ4_ERR_TOOL, "unsupported tool spec")
        Return g_q4ErrCode
      End If
      ti = ti + 1
    End While
  Else
    toolsId = -1
  End If

  ' --- the render plan: [effort system?] messages ---
  ' The effort instruction always resolves to one of the four levels, so
  ' it is always a leading system turn, and tools always target index 0
  ' (the effort turn when present, else the first system turn, else a
  ' synthesised empty one).
  Dim plan(258) As Integer
  Dim planCount As Integer = 0
  plan(planCount) = -2
  planCount = planCount + 1
  If (hasTools > 0) And (g_q4MsgCount = 0) Then
    ' no first system turn to host: the effort turn hosts the tools
  Else
    If (hasTools > 0) And (g_q4Role(0) <> CQ4_ROLE_SYSTEM) Then
      ' the synthesised empty-tools turn is unreachable: the effort turn
      ' is always plan[0] and hosts the tools
    End If
  End If
  mi = 0
  While mi < g_q4MsgCount Do
    plan(planCount) = mi
    planCount = planCount + 1
    mi = mi + 1
  End While

  ' --- effort instruction (REASONING_INSTRUCTIONS) ---
  Dim effortInstr As Pointer = StrConcat3(ByRef a, "Reasoning effort is set to ", eff, ".")
  If IsNull(effortInstr) Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return g_q4ErrCode
  End If

  ' --- render loop ---
  Dim p As Integer = 0
  While p < planCount Do
    If g_q4Failed = 1 Then
      Break
    End If
    Dim entry As Integer = plan(p)
    If entry = -2 Then
      ' the effort turn; tools ride it when present
      Dim tForEffort As Integer = -1
      If hasTools > 0 Then
        tForEffort = toolsId
      End If
      CQ4RenderSystem(ByRef a, doc, -1, effortInstr, tForEffort)
      p = p + 1
      Continue
    End If
    Dim mNode2 As Integer = g_q4MsgIds(entry)
    Dim role2 As Integer = g_q4Role(entry)
    If role2 = CQ4_ROLE_SYSTEM Then
      CQ4RenderSystem(ByRef a, doc, mNode2, 0, -1)
      p = p + 1
      Continue
    End If
    If role2 = CQ4_ROLE_USER Then
      CQ4RenderUser(ByRef a, doc, mNode2)
      p = p + 1
      Continue
    End If
    If role2 = CQ4_ROLE_ASSIST Then
      CQ4BuildCallMap(ByRef a, doc, JsonGet(ByRef doc, mNode2, "tool_calls"))
      If g_q4Failed = 1 Then
        Break
      End If
      Dim skipR As Integer = 0
      If (pt = 0) And (entry < lastUser) Then
        skipR = 1
      End If
      CQ4RenderAssistant(ByRef a, doc, mNode2, thinkingOff, skipR)
      p = p + 1
      Continue
    End If
    ' tool: collect the consecutive run, reorder to match the preceding
    ' assistant's call ids, render in that order
    g_q4RunCount = 0
    Dim unresolved As Integer = 0
    While p < planCount Do
      Dim e2 As Integer = plan(p)
      If (e2 < 0) Or (g_q4Role(e2) <> CQ4_ROLE_TOOL) Then
        Break
      End If
      If g_q4RunCount >= CQ4_MAX_MSGS Then
        CQ4Fail(CQ4_ERR_RANGE, "too many tool results")
        Break
      End If
      Dim m2 As Integer = g_q4MsgIds(e2)
      Dim cidNode As Integer = JsonGet(ByRef doc, m2, "tool_call_id")
      If cidNode < 0 Then
        cidNode = JsonGet(ByRef doc, m2, "id")
      End If
      Dim cid As Pointer = CQ4IdText(ByRef a, doc, cidNode)
      Dim posFound As Integer = -1
      If Not IsNull(cid) Then
        Dim j2 As Integer = 0
        While j2 < g_q4CallCount Do
          If StrEq(g_q4CallIds(j2), cid) Then
            posFound = g_q4CallPos(j2)
            Break
          End If
          j2 = j2 + 1
        End While
      End If
      If posFound < 0 Then
        unresolved = 1
      End If
      g_q4RunMsgs(g_q4RunCount) = e2
      g_q4RunPos(g_q4RunCount) = posFound
      g_q4RunCount = g_q4RunCount + 1
      p = p + 1
    End While
    If g_q4Failed = 1 Then
      Break
    End If
    If unresolved = 0 Then
      ' stable insertion sort by call position (ties keep original order)
      Dim si As Integer = 1
      While si < g_q4RunCount Do
        Dim keyMsg As Integer = g_q4RunMsgs(si)
        Dim keyPos As Integer = g_q4RunPos(si)
        Dim sj As Integer = si - 1
        While (sj >= 0) And (g_q4RunPos(sj) > keyPos) Do
          g_q4RunPos(sj + 1) = g_q4RunPos(sj)
          g_q4RunMsgs(sj + 1) = g_q4RunMsgs(sj)
          sj = sj - 1
        End While
        g_q4RunPos(sj + 1) = keyPos
        g_q4RunMsgs(sj + 1) = keyMsg
        si = si + 1
      End While
    End If
    Dim ri As Integer = 0
    While ri < g_q4RunCount Do
      CQ4RenderToolMsg(ByRef a, doc, g_q4MsgIds(g_q4RunMsgs(ri)))
      If g_q4Failed = 1 Then
        Break
      End If
      ri = ri + 1
    End While
  End While

  ' --- generation prompt ---
  If (g_q4Failed = 0) And (addGen = 1) Then
    CQ4Sp(ByRef a, "<|im_start|>assistant\n", 0, "gen")
    CQ4Sp(ByRef a, "<think>", 0, "gen")
    If thinkingOff = 1 Then
      CQ4Sp(ByRef a, "</think>", 0, "gen")
    End If
  End If

  If g_q4Failed = 1 Then
    Return g_q4ErrCode
  End If
  Return CQ4_OK
End Function

' =============================================================================
' CQ4RenderSpans — (prompt, plain byte spans, cut byte offsets)
' =============================================================================

' After CQ4Encode: join the segment texts; plain = the BYTE spans of the
' data segments; cuts = the boundaries between segments, minus the last
' (Python returns character spans; prompt.py converts them to these same
' bytes). Spans land in module pools; read them with the accessors.
Public Function CQ4RenderSpans(ByRef a As Arena, ByRef outPrompt As Pointer) As Integer
  outPrompt = 0
  g_q4PlainCount = 0
  g_q4CutCount = 0
  Dim total As Integer = 0
  Dim i As Integer = 0
  While i < g_q4SegCount Do
    total = total + CQ4Len(g_q4SegText(i))
    i = i + 1
  End While
  Dim buf As Pointer = ArenaAllocBytes(ByRef a, total + 1)
  If IsNull(buf) Then
    CQ4Fail(CQ4_ERR_RANGE, "prompt too large")
    Return CQ4_ERR_RANGE
  End If
  Dim pos As Integer = 0
  i = 0
  While i < g_q4SegCount Do
    Dim t As Pointer = g_q4SegText(i)
    If CQ4Len(t) > 0 Then
      If g_q4SegAllow(i) = 0 Then
        If g_q4PlainCount < CQ4_MAX_SEGS Then
          g_q4PlainStart(g_q4PlainCount) = pos
          g_q4PlainEnd(g_q4PlainCount) = pos + CQ4Len(t)
          g_q4PlainCount = g_q4PlainCount + 1
        End If
      End If
      pos = CQ4CopyTo(buf, pos, t)
      If g_q4CutCount < CQ4_MAX_SEGS Then
        g_q4Cuts(g_q4CutCount) = pos
        g_q4CutCount = g_q4CutCount + 1
      End If
    End If
    i = i + 1
  End While
  buf(pos) = 0
  ' Python: cuts[:-1] — the tokenizer restarts at every cut BETWEEN
  ' segments; the final boundary is not a cut.
  If g_q4CutCount > 0 Then
    g_q4CutCount = g_q4CutCount - 1
  End If
  outPrompt = buf
  Return CQ4_OK
End Function

Public Function CQ4PlainCount() As Integer
  Return g_q4PlainCount
End Function

Public Function CQ4PlainStart(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4PlainCount) Then
    Return 0
  End If
  Return g_q4PlainStart(i)
End Function

Public Function CQ4PlainEnd(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4PlainCount) Then
    Return 0
  End If
  Return g_q4PlainEnd(i)
End Function

Public Function CQ4CutCount() As Integer
  Return g_q4CutCount
End Function

Public Function CQ4Cut(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4CutCount) Then
    Return 0
  End If
  Return g_q4Cuts(i)
End Function