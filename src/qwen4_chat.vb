' verbose-basalt src/qwen4_chat.vb — P0.4 M3: the Qwen4 chat encoder (M3a)
' and the reply parser (M3b, see the section below).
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

' Sanity bounds for the fixed pools below. Python caps nothing; MaxBody
' (16 MiB) bounds the input, so these only guard the static arrays — a
' session would need ~65K messages (or ~262K text segments) to hit them.
' The old 256-message cap refused a real long-running agent session
' mid-edit ("too many messages"); the pools now scale with it.
Public Static CQ4_MAX_SEGS As Integer = 262144
Public Static CQ4_MAX_MSGS As Integer = 65536
' consecutive tool results in one turn (the run pools are (256))
Public Static CQ4_MAX_TOOLRUN As Integer = 256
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
Private Static g_q4SegText(262144) As Pointer
Private Static g_q4SegAllow(262144) As Integer
Private Static g_q4SegTrain(262144) As Integer
Private Static g_q4SegTag(262144) As Pointer
Private Static g_q4SegCount As Integer = 0

' --- scratch segment pool: the assistant content block is rendered here
' first and flushed after the think block (Python renders it into a local
' list and extends the segment list after the think block) ---
Private Static g_q4ScrText(262144) As Pointer
Private Static g_q4ScrAllow(262144) As Integer
Private Static g_q4ScrTrain(262144) As Integer
Private Static g_q4ScrTag(262144) As Pointer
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
Private Static g_q4MsgIds(65536) As Integer
Private Static g_q4Role(65536) As Integer
Private Static g_q4Plan(65538) As Integer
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
    ' the temp arena is sized off the string: JsonParse pre-allocates its
    ' node pool (~36x the text), so a fixed arena OOM-exits the server on
    ' a big argument
    Dim pa As Arena = ArenaCreate(Long(StrLen(stripped)) * 48 + 65536)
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
  Dim planCount As Integer = 0
  g_q4Plan(planCount) = -2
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
    g_q4Plan(planCount) = mi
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
    Dim entry As Integer = g_q4Plan(p)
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
      Dim e2 As Integer = g_q4Plan(p)
      If (e2 < 0) Or (g_q4Role(e2) <> CQ4_ROLE_TOOL) Then
        Break
      End If
      If g_q4RunCount >= CQ4_MAX_TOOLRUN Then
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

' The span pools themselves (Integer arrays), for a caller that hands them
' to another module (engine.vb's EngGenOpts reads them through a Pointer).
Public Function CQ4PlainStartsPtr() As Pointer
  Return AddressOf(g_q4PlainStart(0))
End Function

Public Function CQ4PlainEndsPtr() As Pointer
  Return AddressOf(g_q4PlainEnd(0))
End Function

Public Function CQ4CutsPtr() As Pointer
  Return AddressOf(g_q4Cuts(0))
End Function

Public Function CQ4Cut(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4CutCount) Then
    Return 0
  End If
  Return g_q4Cuts(i)
End Function

' =============================================================================
' M3b: the reply parser (frontend.py OutputParser, Qwen4Parser dialect)
' =============================================================================
'
' The reply as the Detokenizer writes it: the four control tokens are
' their private-use marks (UTF-8 of U+F0E01/F0E02/F0E08/F0E07:
' F3 B0 B8 81/82/88/87), text that merely spells a tag is ordinary text.
' by_id semantics (no mention detection for the tags), Qwen4Parser's
' trim_newlines=False: newlines after </think> and before a call are the
' answer's text; newlines after a call are never.
'
' Single pass with final=True semantics over the whole reply: every
' streaming hold (a partial tag, a name not yet arrived, an undecided
' close) resolves once the full text is here, and the combined result of
' feed-in-chunks + finish equals one pass over the whole reply (the
' fixture's cut-invariance contract). Event kinds collapse into the
' three outputs the contract compares: reasoning text, content text,
' and tool calls in order.
'
' A call the model writes inside its thinking ends the thinking (the
' text up to its </think> is reasoning, the answer after is content),
' but only at the start of a line, outside code, with <function= behind
' it; anywhere else the opener is reasoning text. A call that does not
' parse is text: the tags go back as their text. An unterminated call
' becomes content (at finish the state is "call", which is neither
' reasoning nor content-with-think_open).
'
' parse_tool_call/param_end/_text_kinds/_decode_param are ported
' faithfully (structural close, quoted-call heuristics, reopened
' parameters); the union-schema paths of _text_kinds/_tool_properties
' degrade to "not text" (values JSON-decoded) — documented divergence.
' Marks inside parsed JSON values are not unmarked (the server's
' _as_text recurses into them; no fixture case holds one).
'
' json.loads parity note: NaN/Infinity are not accepted (strict RFC
' 8259); such values stay text.

' --- marks (shared F3 B0 B8 prefix; last byte per token) ---
Private Static CQ4P_MK_THINK_OPEN As Integer = 129
Private Static CQ4P_MK_THINK_CLOSE As Integer = 130
Private Static CQ4P_MK_CALL_OPEN As Integer = 136
Private Static CQ4P_MK_CALL_CLOSE As Integer = 135

' --- states ---
Private Static CQ4P_ST_REASONING As Integer = 0
Private Static CQ4P_ST_CONTENT As Integer = 1
Private Static CQ4P_ST_CALL As Integer = 2

' --- parse state ---
Private Static g_q4pAlive As Integer = 0
Private Static g_q4pArena As Arena
Private Static g_q4pArenaCap As Long = 1048576
Private Static g_q4pToolsDoc As JsonDoc
Private Static g_q4pToolsId As Integer = -1
Private Static g_q4pText As Pointer = 0
Private Static g_q4pPos As Integer = 0
Private Static g_q4pLen As Integer = 0
Private Static g_q4pReasonBuf As Pointer = 0
Private Static g_q4pReasonCap As Integer = 0
Private Static g_q4pReasonLen As Integer = 0
Private Static g_q4pContentBuf As Pointer = 0
Private Static g_q4pContentCap As Integer = 0
Private Static g_q4pContentLen As Integer = 0
Private Static g_q4pState As Integer = 0
Private Static g_q4pThinkOpen As Integer = 0
Private Static g_q4pLead As Integer = 0

' --- code tracker (CodeTracker port; dquotes skipped: the by_id path
' never reads them) ---
Private Static g_q4pFence(16) As Byte
Private Static g_q4pFenceLen As Integer = 0
Private Static g_q4pLine(4096) As Byte
Private Static g_q4pLineLen As Integer = 0
Private Static g_q4pTmpLine(8192) As Byte
Private Static g_q4pParRuns As Integer = 0
Private Static g_q4pParOpen As Integer = 0
Private Static g_q4pPrevBlank As Integer = 0
Private Static g_q4pIndented As Integer = 0
Private Static g_q4pFenceInh As Integer = 0
Private Static g_q4pBlockCont As Integer = 0
' snap/restore slots
Private Static g_q4pSnapFenceLen As Integer = 0
Private Static g_q4pSnapLineLen As Integer = 0
Private Static g_q4pSnapLine(4096) As Byte
Private Static g_q4pSnapParRuns As Integer = 0
Private Static g_q4pSnapParOpen As Integer = 0
Private Static g_q4pSnapPrevBlank As Integer = 0
Private Static g_q4pSnapIndented As Integer = 0
Private Static g_q4pSnapFenceInh As Integer = 0
Private Static g_q4pSnapBlockCont As Integer = 0

' --- calls ---
Private Static CQ4P_MAX_CALLS2 As Integer = 64
Private Static CQ4P_MAX_ARGS2 As Integer = 512
Private Static g_q4pCallName(64) As Pointer
Private Static g_q4pCallArgStart(64) As Integer
Private Static g_q4pCallArgCnt(64) As Integer
Private Static g_q4pCallCount As Integer = 0
Private Static g_q4pArgKey(512) As Pointer
Private Static g_q4pArgKind(512) As Integer
Private Static g_q4pArgStr(512) As Pointer
Private Static g_q4pArgDoc(512) As JsonDoc
Private Static g_q4pArgNode(512) As Integer
Private Static g_q4pArgCount As Integer = 0

' =============================================================================
' low-level helpers
' =============================================================================

Private Function CQ4PFind(tag As Pointer, text As Pointer, from As Integer, to As Integer) As Integer
  Dim tl As Integer = StrLen(tag)
  If tl = 0 Then
    Return from
  End If
  If (from + tl) > to Then
    Return -1
  End If
  Dim i As Integer = from
  While (i + tl) <= to Do
    Dim j As Integer = 0
    Dim ok As Integer = 1
    While j < tl Do
      If (Long(text(i + j)) And 255) <> (Long(tag(j)) And 255) Then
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

Private Function CQ4PFindMark(last As Integer, text As Pointer, from As Integer, to As Integer) As Integer
  If (from + 4) > to Then
    Return -1
  End If
  Dim i As Integer = from
  While (i + 4) <= to Do
    If (Long(text(i)) And 255) = 243 And (Long(text(i + 1)) And 255) = 176 And (Long(text(i + 2)) And 255) = 184 And (Long(text(i + 3)) And 255) = Long(last) Then
      Return i
    End If
    i = i + 1
  End While
  Return -1
End Function

Private Function CQ4PCountSub(tag As Pointer, text As Pointer, from As Integer, to As Integer) As Integer
  Dim tl As Integer = StrLen(tag)
  Dim cnt As Integer = 0
  If tl = 0 Then
    Return 0
  End If
  Dim at As Integer = CQ4PFind(tag, text, from, to)
  While at >= 0 Do
    cnt = cnt + 1
    at = CQ4PFind(tag, text, at + tl, to)
  End While
  Return cnt
End Function

Private Function CQ4PStartsWith(s As Pointer, tag As Pointer) As Boolean
  Dim i As Integer = 0
  Dim tl As Integer = StrLen(tag)
  While i < tl Do
    If (Long(s(i)) And 255) <> (Long(tag(i)) And 255) Then
      Return False
    End If
    i = i + 1
  End While
  Return True
End Function

' Does s start with 3 of the same character (``` / ~~~ forms)?
Private Function CQ4PTripleAt(s As Pointer) As Integer
  Dim c As Integer = Long(s(0)) And 255
  If (c <> 96) And (c <> 126) Then
    Return 0
  End If
  If (Long(s(1)) And 255) <> Long(c) Then
    Return 0
  End If
  If (Long(s(2)) And 255) <> Long(c) Then
    Return 0
  End If
  Return c
End Function

Private Function CQ4PRunOf(s As Pointer, from As Integer, to As Integer, c As Integer) As Integer
  Dim k As Integer = from
  While k < to Do
    If (Long(s(k)) And 255) <> Long(c) Then
      Break
    End If
    k = k + 1
  End While
  Return k - from
End Function

' Is text[from:to] all ASCII whitespace (or empty)?
Private Function CQ4PBlank(text As Pointer, from As Integer, to As Integer) As Boolean
  Dim k As Integer = from
  While k < to Do
    If Not CQ4IsWs(Long(text(k)) And 255) Then
      Return False
    End If
    k = k + 1
  End While
  Return True
End Function

Private Function CQ4PCopyN(src As Pointer, n As Integer) As Pointer
  ' QUIRK (2026-12-13 arena-OOM incident): the IsNull backstop below is
  ' dead code — VerBose's runtime exits on arena OOM instead of returning
  ' null — so check the remaining capacity FIRST and fail the request
  ' gracefully; one degenerate reply must not take the whole server down.
  If ArenaRemaining(ByRef g_q4pArena) < Long(n) + 1 Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return 0
  End If
  Dim buf As Pointer = ArenaAllocBytes(ByRef g_q4pArena, n + 1)
  If IsNull(buf) Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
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

' =============================================================================
' code tracker
' =============================================================================

Private Sub CQ4PResetTrack()
  g_q4pFenceLen = 0
  g_q4pFenceInh = 0
  g_q4pLineLen = 0
  g_q4pParRuns = 0
  g_q4pParOpen = 0
  g_q4pPrevBlank = 0
  g_q4pIndented = 0
  g_q4pBlockCont = 0
End Sub

Private Sub CQ4PResetTrackKeepFence()
  If g_q4pFenceLen > 0 Then
    g_q4pFenceInh = 1
  Else
    g_q4pFenceInh = 0
  End If
  g_q4pLineLen = 0
  g_q4pParRuns = 0
  g_q4pParOpen = 0
  g_q4pPrevBlank = 0
  g_q4pIndented = 0
  g_q4pBlockCont = 0
End Sub

Private Sub CQ4PSnapTrack()
  g_q4pSnapFenceLen = g_q4pFenceLen
  g_q4pSnapLineLen = g_q4pLineLen
  Dim k As Integer = 0
  While k < g_q4pLineLen Do
    g_q4pSnapLine(k) = g_q4pLine(k)
    k = k + 1
  End While
  g_q4pSnapParRuns = g_q4pParRuns
  g_q4pSnapParOpen = g_q4pParOpen
  g_q4pSnapPrevBlank = g_q4pPrevBlank
  g_q4pSnapIndented = g_q4pIndented
  g_q4pSnapFenceInh = g_q4pFenceInh
  g_q4pSnapBlockCont = g_q4pBlockCont
End Sub

Private Sub CQ4PRestoreTrack()
  g_q4pFenceLen = g_q4pSnapFenceLen
  g_q4pLineLen = g_q4pSnapLineLen
  Dim k As Integer = 0
  While k < g_q4pLineLen Do
    g_q4pLine(k) = g_q4pSnapLine(k)
    k = k + 1
  End While
  g_q4pParRuns = g_q4pSnapParRuns
  g_q4pParOpen = g_q4pSnapParOpen
  g_q4pPrevBlank = g_q4pSnapPrevBlank
  g_q4pIndented = g_q4pSnapIndented
  g_q4pFenceInh = g_q4pSnapFenceInh
  g_q4pBlockCont = g_q4pSnapBlockCont
End Sub

Private Function CQ4PBacktickRuns(line As Pointer, lineLen As Integer) As Integer
  Dim runs As Integer = 0
  Dim inRun As Integer = 0
  Dim k As Integer = 0
  While k < lineLen Do
    If (Long(line(k)) And 255) = 96 Then
      If inRun = 0 Then
        runs = runs + 1
        inRun = 1
      End If
    Else
      inRun = 0
    End If
    k = k + 1
  End While
  Return runs
End Function

' Does the line start with four spaces or a tab?
Private Function CQ4PLineIndented(line As Pointer, lineLen As Integer) As Boolean
  If lineLen < 1 Then
    Return False
  End If
  If (Long(line(0)) And 255) = 9 Then
    Return True
  End If
  If lineLen < 4 Then
    Return False
  End If
  If (Long(line(0)) And 255) = 32 And (Long(line(1)) And 255) = 32 And (Long(line(2)) And 255) = 32 And (Long(line(3)) And 255) = 32 Then
    Return True
  End If
  Return False
End Function

Private Function CQ4PInIndentedBlock() As Boolean
  If (g_q4pPrevBlank = 0) And (g_q4pIndented = 0) Then
    Return False
  End If
  Return CQ4PLineIndented(AddressOf(g_q4pLine(0)), g_q4pLineLen)
End Function

Private Function CQ4PInCode() As Boolean
  If (g_q4pFenceLen > 0) And (g_q4pFenceInh = 0) Then
    Return True
  End If
  If CQ4PInIndentedBlock() Then
    Return True
  End If
  Dim lineRuns As Integer = CQ4PBacktickRuns(AddressOf(g_q4pLine(0)), g_q4pLineLen)
  If (g_q4pParRuns Mod 2) = 1 And (g_q4pParOpen = 1) Then
    If (lineRuns Mod 2) = 0 Then
      Return True
    End If
    Return False
  End If
  If (lineRuns Mod 2) = 1 Then
    Return True
  End If
  Return False
End Function

' One finished line (CodeTracker._track's per-line body).
Private Sub CQ4PTrackLine(line As Pointer, lineLen As Integer)
  ' s = line.lstrip()
  Dim st As Integer = 0
  While st < lineLen Do
    If Not CQ4IsWs(Long(line(st)) And 255) Then
      Break
    End If
    st = st + 1
  End While
  Dim sLen As Integer = lineLen - st
  Dim wasFenced As Integer = 0
  If g_q4pFenceLen > 0 Then
    wasFenced = 1
  End If
  If g_q4pFenceLen > 0 Then
    ' a fence closes only against a line of at least as many of the same
    ' character, with no trailing non-whitespace text
    Dim fc As Integer = Long(g_q4pFence(0)) And 255
    Dim run As Integer = CQ4PRunOf(line, st, lineLen, fc)
    Dim closes As Integer = 0
    If run >= g_q4pFenceLen Then
      If CQ4PBlank(line, st + run, lineLen) Then
        closes = 1
      End If
    End If
    If (closes = 1) And ((g_q4pFenceInh = 0) Or (g_q4pBlockCont = 1)) Then
      g_q4pFenceLen = 0
      g_q4pFenceInh = 0
    Else
      If sLen >= 3 Then
        If CQ4PTripleAt(AddressOf(line(st))) <> 0 Then
          ' the answer opens a block of its own
          Dim sc As Integer = Long(line(st)) And 255
          Dim opener As Integer = CQ4PRunOf(line, st, lineLen, sc)
          If CQ4PTripleIn(line, st + opener, lineLen, sc) < 0 Then
            If opener > 16 Then
              opener = 16
            End If
            CQ4PSetFence(sc, opener)
            g_q4pFenceInh = 0
          End If
        End If
      End If
    End If
  Else
    Dim tripleHit As Integer = 0
    If sLen >= 3 Then
      If CQ4PTripleAt(AddressOf(line(st))) <> 0 Then
        tripleHit = 1
        Dim sc2 As Integer = Long(line(st)) And 255
        Dim run2 As Integer = CQ4PRunOf(line, st, lineLen, sc2)
        If CQ4PTripleIn(line, st + run2, lineLen, sc2) < 0 Then
          If run2 > 16 Then
            run2 = 16
          End If
          CQ4PSetFence(sc2, run2)
          g_q4pFenceInh = 0
        End If
      End If
    End If
    If tripleHit = 0 Then
      If sLen = 0 Then
        ' a paragraph ends here
        g_q4pParRuns = 0
        g_q4pParOpen = 0
      Else
        Dim runs As Integer = CQ4PBacktickRuns(line, lineLen)
        g_q4pParRuns = g_q4pParRuns + runs
        If runs > 0 Then
          If (Long(line(lineLen - 1)) And 255) = 96 Then
            g_q4pParOpen = 1
          Else
            g_q4pParOpen = 0
          End If
        End If
      End If
    End If
  End If
  If (g_q4pFenceInh = 1) And (sLen > 0) Then
    If CQ4IsWs(Long(line(0)) And 255) Then
      g_q4pBlockCont = 1
    Else
      g_q4pBlockCont = 0
    End If
  End If
  If (wasFenced = 1) Or (g_q4pFenceLen > 0) Then
    g_q4pPrevBlank = 0
    g_q4pIndented = 0
  Else
    If sLen = 0 Then
      g_q4pPrevBlank = 1
    Else
      If CQ4PLineIndented(line, lineLen) Then
        If (g_q4pPrevBlank = 1) Or (g_q4pIndented = 1) Then
          g_q4pIndented = 1
        Else
          g_q4pIndented = 0
        End If
        g_q4pPrevBlank = 0
      Else
        g_q4pPrevBlank = 0
        g_q4pIndented = 0
      End If
    End If
  End If
End Sub

Private Sub CQ4PSetFence(c As Integer, n As Integer)
  Dim k As Integer = 0
  While k < n Do
    g_q4pFence(k) = Byte(c)
    k = k + 1
  End While
  g_q4pFenceLen = n
End Sub

' Is there a run of 3+ of character c in line[from:to]?
Private Function CQ4PTripleIn(line As Pointer, from As Integer, to As Integer, c As Integer) As Integer
  Dim k As Integer = from
  While (k + 3) <= to Do
    If (Long(line(k)) And 255) = Long(c) And (Long(line(k + 1)) And 255) = Long(c) And (Long(line(k + 2)) And 255) = Long(c) Then
      Return k
    End If
    k = k + 1
  End While
  Return -1
End Function

Private Sub CQ4PTrack(s As Pointer, from As Integer, to As Integer)
  Dim segStart As Integer = from
  Dim i As Integer = from
  While i < to Do
    If (Long(s(i)) And 255) = 10 Then
      ' a finished line: g_q4pLine + s[segStart:i]
      Dim tl2 As Integer = g_q4pLineLen + (i - segStart)
      If tl2 > 8192 Then
        tl2 = 8192
      End If
      Dim k As Integer = 0
      While k < g_q4pLineLen Do
        g_q4pTmpLine(k) = g_q4pLine(k)
        k = k + 1
      End While
      Dim k2 As Integer = segStart
      While k2 < i Do
        If g_q4pLineLen + (k2 - segStart) < 8192 Then
          g_q4pTmpLine(g_q4pLineLen + (k2 - segStart)) = s(k2)
        End If
        k2 = k2 + 1
      End While
      CQ4PTrackLine(AddressOf(g_q4pTmpLine(0)), tl2)
      g_q4pLineLen = 0
      segStart = i + 1
    End If
    i = i + 1
  End While
  ' the incomplete tail joins the current line
  Dim k3 As Integer = segStart
  While k3 < to Do
    If g_q4pLineLen < 4096 Then
      g_q4pLine(g_q4pLineLen) = s(k3)
      g_q4pLineLen = g_q4pLineLen + 1
    End If
    k3 = k3 + 1
  End While
End Sub

' =============================================================================
' emission
' =============================================================================

' Emit s[from:to] as reasoning (which=0) or content (which=1), tracked.
Private Sub CQ4PEmitRange(which As Integer, s As Pointer, from As Integer, to As Integer)
  If to <= from Then
    Return
  End If
  CQ4PTrack(s, from, to)
  Dim n As Integer = to - from
  If which = 0 Then
    If (g_q4pReasonLen + n) <= g_q4pReasonCap Then
      Dim k As Integer = 0
      While k < n Do
        g_q4pReasonBuf(g_q4pReasonLen + k) = s(from + k)
        k = k + 1
      End While
      g_q4pReasonLen = g_q4pReasonLen + n
    End If
  Else
    If (g_q4pContentLen + n) <= g_q4pContentCap Then
      Dim k As Integer = 0
      While k < n Do
        g_q4pContentBuf(g_q4pContentLen + k) = s(from + k)
        k = k + 1
      End While
      g_q4pContentLen = g_q4pContentLen + n
    End If
  End If
End Sub

' Emit raw text without tracking (the server's failed-call event is a
' direct Event append) and without bounds drama: small pieces only.
Private Sub CQ4PEmitRaw(which As Integer, s As Pointer, n As Integer)
  If which = 0 Then
    If (g_q4pReasonLen + n) <= g_q4pReasonCap Then
      Dim k As Integer = 0
      While k < n Do
        g_q4pReasonBuf(g_q4pReasonLen + k) = s(k)
        k = k + 1
      End While
      g_q4pReasonLen = g_q4pReasonLen + n
    End If
  Else
    If (g_q4pContentLen + n) <= g_q4pContentCap Then
      Dim k As Integer = 0
      While k < n Do
        g_q4pContentBuf(g_q4pContentLen + k) = s(k)
        k = k + 1
      End While
      g_q4pContentLen = g_q4pContentLen + n
    End If
  End If
End Sub

Private Sub CQ4PEmitMarkRaw(which As Integer, last As Integer)
  Dim m(5) As Byte
  m(0) = 243
  m(1) = 176
  m(2) = 184
  m(3) = Byte(last)
  m(4) = 0
  CQ4PEmitRaw(which, AddressOf(m(0)), 4)
End Sub

' Marks back as the tags they are (the server's _event_text).
Private Function CQ4PUnmark(src As Pointer, srclen As Integer) As Pointer
  ' QUIRK (2026-12-13): guard before the alloc — the runtime exits on
  ' arena OOM, so the IsNull backstop is dead code; fail the request
  ' instead (full note in CQ4PCopyN).
  If ArenaRemaining(ByRef g_q4pArena) < (Long(srclen) * 3) + 16 Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return 0
  End If
  Dim buf As Pointer = ArenaAllocBytes(ByRef g_q4pArena, (srclen * 3) + 16)
  If IsNull(buf) Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return 0
  End If
  Dim pos As Integer = 0
  Dim i As Integer = 0
  While i < srclen Do
    Dim isMark As Integer = 0
    If (Long(src(i)) And 255) = 243 And ((i + 4) <= srclen) Then
      If (Long(src(i + 1)) And 255) = 176 And (Long(src(i + 2)) And 255) = 184 Then
        Dim last As Integer = Long(src(i + 3)) And 255
        If last = 129 Then
          pos = CQ4CopyTo(buf, pos, "<think>")
          isMark = 1
        Else
          If last = 130 Then
            pos = CQ4CopyTo(buf, pos, "</think>")
            isMark = 1
          Else
            If last = 136 Then
              pos = CQ4CopyTo(buf, pos, "<tool_call>")
              isMark = 1
            Else
              If last = 135 Then
                pos = CQ4CopyTo(buf, pos, "</tool_call>")
                isMark = 1
              End If
            End If
          End If
        End If
      End If
    End If
    If isMark = 1 Then
      i = i + 4
      Continue
    End If
    buf(pos) = src(i)
    pos = pos + 1
    i = i + 1
  End While
  buf(pos) = 0
  Return buf
End Function

' =============================================================================
' schema access (_tool_properties/_text_kinds; union paths degrade)
' =============================================================================

Private Function CQ4PToolByName(name As Pointer) As Integer
  If g_q4pToolsId < 0 Then
    Return -1
  End If
  If JsonKindOf(ByRef g_q4pToolsDoc, g_q4pToolsId) <> 6 Then
    Return -1
  End If
  Dim t As Integer = JsonFirst(ByRef g_q4pToolsDoc, g_q4pToolsId)
  While t >= 0 Do
    If JsonKindOf(ByRef g_q4pToolsDoc, t) = 7 Then
      Dim nNode As Integer = JsonGet(ByRef g_q4pToolsDoc, t, "name")
      If JsonIsString(ByRef g_q4pToolsDoc, nNode) Then
        If StrEq(JsonAsString(ByRef g_q4pToolsDoc, nNode, ""), name) Then
          Return t
        End If
      End If
    End If
    t = JsonNext(ByRef g_q4pToolsDoc, t)
  End While
  Return -1
End Function

' The parameters properties object of a tool (-1: none).
Private Function CQ4PToolProps(schemaId As Integer) As Integer
  If schemaId < 0 Then
    Return -1
  End If
  Dim paramsId As Integer = JsonGet(ByRef g_q4pToolsDoc, schemaId, "parameters")
  If JsonKindOf(ByRef g_q4pToolsDoc, paramsId) <> 7 Then
    Return -1
  End If
  Dim propsId As Integer = JsonGet(ByRef g_q4pToolsDoc, paramsId, "properties")
  If JsonKindOf(ByRef g_q4pToolsDoc, propsId) = 7 Then
    If JsonLen(ByRef g_q4pToolsDoc, propsId) > 0 Then
      Return propsId
    End If
  End If
  Return -1
End Function

Private Function CQ4PPropFor(propsId As Integer, pname As Pointer) As Integer
  If propsId < 0 Then
    Return -1
  End If
  Dim m As Integer = JsonFirst(ByRef g_q4pToolsDoc, propsId)
  While m >= 0 Do
    If StrEq(JsonKey(ByRef g_q4pToolsDoc, m), pname) Then
      Return m
    End If
    m = JsonNext(ByRef g_q4pToolsDoc, m)
  End While
  Return -1
End Function

' _text_kinds: bit 0 = text, bit 1 = null.
Private Function CQ4PTextKinds(schemaId As Integer) As Integer
  If schemaId < 0 Then
    Return 0
  End If
  If JsonKindOf(ByRef g_q4pToolsDoc, schemaId) <> 7 Then
    Return 0
  End If
  Dim enumId As Integer = JsonGet(ByRef g_q4pToolsDoc, schemaId, "enum")
  If JsonKindOf(ByRef g_q4pToolsDoc, enumId) = 6 Then
    If JsonLen(ByRef g_q4pToolsDoc, enumId) > 0 Then
      Dim allStr As Integer = 1
      Dim e As Integer = JsonFirst(ByRef g_q4pToolsDoc, enumId)
      While e >= 0 Do
        If JsonKindOf(ByRef g_q4pToolsDoc, e) <> 5 Then
          allStr = 0
          Break
        End If
        e = JsonNext(ByRef g_q4pToolsDoc, e)
      End While
      If allStr = 1 Then
        Return 1
      End If
      Return 0
    End If
  End If
  Dim tId As Integer = JsonGet(ByRef g_q4pToolsDoc, schemaId, "type")
  If JsonKindOf(ByRef g_q4pToolsDoc, tId) = 5 Then
    Dim tv As Pointer = JsonAsString(ByRef g_q4pToolsDoc, tId, "")
    If StrEq(tv, "string") Then
      Return 1
    End If
    If StrEq(tv, "null") Then
      Return 2
    End If
    Return 0
  End If
  If JsonKindOf(ByRef g_q4pToolsDoc, tId) = 6 Then
    Dim hasStr As Integer = 0
    Dim hasNull As Integer = 0
    Dim e2 As Integer = JsonFirst(ByRef g_q4pToolsDoc, tId)
    While e2 >= 0 Do
      If JsonIsString(ByRef g_q4pToolsDoc, e2) Then
        Dim ev As Pointer = JsonAsString(ByRef g_q4pToolsDoc, e2, "")
        If StrEq(ev, "string") Then
          hasStr = 1
        End If
        If StrEq(ev, "null") Then
          hasNull = 1
        End If
      End If
      e2 = JsonNext(ByRef g_q4pToolsDoc, e2)
    End While
    If hasStr = 1 Then
      If hasNull = 1 Then
        Return 3
      End If
      Return 1
    End If
    If hasNull = 1 Then
      Return 2
    End If
    Return 0
  End If
  If (tId >= 0) And (Not JsonIsNull(ByRef g_q4pToolsDoc, tId)) Then
    Return 0
  End If
  ' union paths degrade to "not text" (documented divergence)
  Return 0
End Function

' _decode_param: append the decoded value of a raw parameter value.
Private Sub CQ4PDecodeParam(pname As Pointer, value As Pointer, valueLen As Integer, propId As Integer)
  If g_q4pArgCount >= CQ4P_MAX_ARGS2 Then
    CQ4Fail(CQ4_ERR_RANGE, "too many arguments")
    Return
  End If
  g_q4pArgKey(g_q4pArgCount) = pname
  g_q4pArgKind(g_q4pArgCount) = 5
  g_q4pArgStr(g_q4pArgCount) = 0
  g_q4pArgNode(g_q4pArgCount) = -1
  Dim kinds As Integer = CQ4PTextKinds(propId)
  Dim textKind As Integer = 0
  Dim nullKind As Integer = 0
  If (kinds And 1) <> 0 Then
    textKind = 1
  End If
  If (kinds And 2) <> 0 Then
    nullKind = 1
  End If
  If textKind = 1 Then
    If nullKind = 1 Then
      Dim vstrip As Pointer = CQ4Strip(ByRef g_q4pArena, value)
      If StrEq(vstrip, "null") Then
        g_q4pArgKind(g_q4pArgCount) = 1
        g_q4pArgCount = g_q4pArgCount + 1
        Return
      End If
    End If
    g_q4pArgStr(g_q4pArgCount) = CQ4PCopyN(value, valueLen)
    g_q4pArgCount = g_q4pArgCount + 1
    Return
  End If
  ' JSON-decode when it parses, else keep the text
  Dim vcopy As Pointer = CQ4PCopyN(value, valueLen)
  If IsNull(vcopy) Then
    Return
  End If
  Dim vdoc As JsonDoc = JsonParse(ByRef g_q4pArena, vcopy)
  If vdoc.ok And (vdoc.root >= 0) Then
    g_q4pArgKind(g_q4pArgCount) = JsonKindOf(ByRef vdoc, vdoc.root)
    g_q4pArgDoc(g_q4pArgCount) = vdoc
    g_q4pArgNode(g_q4pArgCount) = vdoc.root
    g_q4pArgCount = g_q4pArgCount + 1
    Return
  End If
  g_q4pArgStr(g_q4pArgCount) = vcopy
  g_q4pArgCount = g_q4pArgCount + 1
End Sub

' =============================================================================
' param_end family (parse_tool_call's structural close finder)
' =============================================================================

' The index just past the </function> and </tool_call> that follow the
' </parameter> at `at`, or -1.
Private Function CQ4PFullCloseEnd(text As Pointer, at As Integer, totalLen As Integer) As Integer
  Dim st As Integer = at + 12
  While st < totalLen Do
    If Not CQ4IsWs(Long(text(st)) And 255) Then
      Break
    End If
    st = st + 1
  End While
  If CQ4PFind("</function>", text, st, totalLen) <> st Then
    Return -1
  End If
  st = st + 11
  While st < totalLen Do
    If Not CQ4IsWs(Long(text(st)) And 255) Then
      Break
    End If
    st = st + 1
  End While
  If CQ4PFind("</tool_call>", text, st, totalLen) = st Then
    Return st + 11
  End If
  Return -1
End Function

' True when the output after a whole </parameter></function></tool_call>
' reaches another whole close before any <tool_call> opens.
Private Function CQ4PClosesAgain(text As Pointer, from As Integer, totalLen As Integer) As Integer
  If CQ4PBlank(text, from, totalLen) Then
    Return 0
  End If
  Dim opens As Integer = CQ4PFind("<tool_call>", text, from, totalLen)
  Dim at As Integer = CQ4PFind("</parameter>", text, from, totalLen)
  While (at >= 0) And ((opens < 0) Or (at < opens)) Do
    If CQ4PFullCloseEnd(text, at, totalLen) >= 0 Then
      Return 1
    End If
    at = CQ4PFind("</parameter>", text, at + 12, totalLen)
  End While
  Return 0
End Function

' Count <function=[^<>\s]+>\s*(?:<parameter=|</function>) matches inside
' text[from:to] (the _QUOTED_OPEN regex).
Private Function CQ4PQuotedOpenCount(text As Pointer, from As Integer, to As Integer) As Integer
  Dim cnt As Integer = 0
  Dim i As Integer = from
  While i < to Do
    Dim f As Integer = CQ4PFind("<function=", text, i, to)
    If f < 0 Then
      Break
    End If
    Dim j As Integer = f + 10
    Dim k As Integer = j
    While k < to Do
      Dim c As Integer = Long(text(k)) And 255
      If (c = 60) Or (c = 62) Or CQ4IsWs(c) Then
        Break
      End If
      k = k + 1
    End While
    If k = j Then
      i = f + 1
      Continue
    End If
    If (k >= to) Or ((Long(text(k)) And 255) <> 62) Then
      i = f + 1
      Continue
    End If
    k = k + 1
    While k < to Do
      If Not CQ4IsWs(Long(text(k)) And 255) Then
        Break
      End If
      k = k + 1
    End While
    If (k + 11) <= to Then
      If CQ4PStartsWith(AddressOf(text(k)), "<parameter=") Then
        cnt = cnt + 1
        i = k + 11
        Continue
      End If
      If CQ4PStartsWith(AddressOf(text(k)), "</function>") Then
        cnt = cnt + 1
        i = k + 11
        Continue
      End If
    End If
    i = f + 1
  End While
  Return cnt
End Function

' Is text[start:] a (proper, non-empty) prefix of tag?
Private Function CQ4PTagPrefixStarts(text As Pointer, start As Integer, totalLen As Integer, tag As Pointer) As Boolean
  Dim tl As Integer = StrLen(tag)
  If start >= totalLen Then
    Return False
  End If
  Dim avail As Integer = totalLen - start
  If avail >= tl Then
    Return False
  End If
  Dim k As Integer = 0
  While k < avail Do
    If (Long(text(start + k)) And 255) <> (Long(tag(k)) And 255) Then
      Return False
    End If
    k = k + 1
  End While
  Return True
End Function

' param_end (final=True): the structural </parameter> close for a value.
Private Function CQ4PparamEnd(text As Pointer, totalLen As Integer, nameParam As Pointer) As Integer
  Dim at As Integer = CQ4PFind("</parameter>", text, 0, totalLen)
  Dim fallback As Integer = -1
  While at >= 0 Do
    ' after = text[at+12:].lstrip()
    Dim st As Integer = at + 12
    While st < totalLen Do
      If Not CQ4IsWs(Long(text(st)) And 255) Then
        Break
      End If
      st = st + 1
    End While
    Dim candidate As Integer = -1
    If CQ4PFind("<parameter=", text, st, totalLen) = st Then
      Dim gt As Integer = CQ4PFind(">", text, st + 11, totalLen)
      If gt < 0 Then
        candidate = at
      Else
        If IsNull(nameParam) Then
          candidate = at
        Else
          Dim seg As Pointer = CQ4PCopyN(AddressOf(text(st + 11)), gt - (st + 11))
          If Not IsNull(seg) Then
            Dim nm As Pointer = CQ4Strip(ByRef g_q4pArena, seg)
            If Not StrEq(nm, nameParam) Then
              candidate = at
            End If
          End If
        End If
      End If
    Else
      If CQ4PFind("</function>", text, st, totalLen) = st Then
        Dim fce As Integer = CQ4PFullCloseEnd(text, at, totalLen)
        If fce >= 0 Then
          Dim again As Integer = CQ4PClosesAgain(text, fce, totalLen)
          If again = 1 Then
            candidate = -1
          Else
            candidate = at
          End If
        Else
          candidate = at
        End If
      Else
        If CQ4PBlank(text, st, totalLen) Then
          candidate = at
        Else
          If CQ4PTagPrefixStarts(text, st, totalLen, "<parameter=") Then
            candidate = at
          Else
            If CQ4PTagPrefixStarts(text, st, totalLen, "</function>") Then
              candidate = at
            End If
          End If
        End If
      End If
    End If
    If candidate <> -1 Then
      If CQ4PQuotedOpenCount(text, 0, at) <= CQ4PCountSub("</function>", text, 0, at) Then
        Return at
      End If
      If fallback < 0 Then
        fallback = at
      End If
    End If
    at = CQ4PFind("</parameter>", text, at + 12, totalLen)
  End While
  Return fallback
End Function

' =============================================================================
' parse_tool_call
' =============================================================================

Private Function CQ4PparseToolCall(body As Pointer, bodyLen As Integer, schemaId As Integer) As Integer
  Dim s As Pointer = CQ4Strip(ByRef g_q4pArena, body)
  Dim sl As Integer = StrLen(s)
  If sl < 10 Then
    Return -1
  End If
  If Not CQ4PStartsWith(s, "<function=") Then
    Return -1
  End If
  Dim gt As Integer = CQ4PFind(">", s, 10, sl)
  If gt < 0 Then
    Return -1
  End If
  If g_q4pCallCount >= CQ4P_MAX_CALLS2 Then
    CQ4Fail(CQ4_ERR_RANGE, "too many tool calls")
    Return -1
  End If
  Dim nameStr As Pointer = CQ4PCopyN(AddressOf(s(10)), gt - 10)
  Dim argBase As Integer = g_q4pArgCount
  Dim propsId As Integer = CQ4PToolProps(schemaId)
  ' rest walks from gt+1; Python slices it each iteration
  Dim restOff As Integer = gt + 1
  While True Do
    Dim p As Integer = CQ4PFind("<parameter=", s, restOff, sl)
    If p < 0 Then
      ' success: commit the call
      g_q4pCallName(g_q4pCallCount) = nameStr
      g_q4pCallArgStart(g_q4pCallCount) = argBase
      g_q4pCallArgCnt(g_q4pCallCount) = g_q4pArgCount - argBase
      g_q4pCallCount = g_q4pCallCount + 1
      Return 0
    End If
    Dim pgt As Integer = CQ4PFind(">", s, p + 11, sl)
    If pgt < 0 Then
      g_q4pArgCount = argBase
      Return -1
    End If
    Dim pname As Pointer = CQ4PCopyN(AddressOf(s(p + 11)), pgt - (p + 11))
    restOff = pgt + 1
    Dim propId As Integer = CQ4PPropFor(propsId, pname)
    Dim keepReopen As Integer = 0
    If propId < 0 Then
      keepReopen = 1
    Else
      If (CQ4PTextKinds(propId) And 1) <> 0 Then
        keepReopen = 1
      End If
    End If
    ' concat = rest + "\n" + </tool_call>
    Dim oldOff As Integer = restOff
    Dim curLen As Integer = sl - restOff
    ' QUIRK (2026-12-13): capacity guard before the alloc — the runtime
    ' exits on arena OOM, IsNull is a dead backstop (full note in
    ' CQ4PCopyN).
    If ArenaRemaining(ByRef g_q4pArena) < Long(curLen) + 14 Then
      g_q4pArgCount = argBase
      CQ4Fail(CQ4_ERR_RANGE, "out of memory")
      Return -1
    End If
    Dim concat As Pointer = ArenaAllocBytes(ByRef g_q4pArena, curLen + 14)
    If IsNull(concat) Then
      g_q4pArgCount = argBase
      CQ4Fail(CQ4_ERR_RANGE, "out of memory")
      Return -1
    End If
    Dim k As Integer = 0
    While k < curLen Do
      concat(k) = s(oldOff + k)
      k = k + 1
    End While
    concat(curLen) = 10
    Dim closeTag As Pointer = "</tool_call>"
    k = 0
    While k < 11 Do
      concat(curLen + 1 + k) = closeTag(k)
      k = k + 1
    End While
    concat(curLen + 12) = 0
    Dim nameParam As Pointer = 0
    If keepReopen = 1 Then
      nameParam = CQ4Strip(ByRef g_q4pArena, pname)
    End If
    Dim endAt As Integer = CQ4PparamEnd(concat, curLen + 12, nameParam)
    If endAt >= curLen Then
      endAt = -1
    End If
    Dim valueLen As Integer = 0
    If endAt >= 0 Then
      valueLen = endAt
      restOff = oldOff + endAt + 12
    Else
      valueLen = curLen
      restOff = oldOff + curLen
    End If
    ' strip one leading and one trailing newline from the value
    Dim vStart As Integer = oldOff
    If valueLen > 0 Then
      If (Long(s(vStart)) And 255) = 10 Then
        vStart = vStart + 1
        valueLen = valueLen - 1
      End If
    End If
    If valueLen > 0 Then
      If (Long(s(vStart + valueLen - 1)) And 255) = 10 Then
        valueLen = valueLen - 1
      End If
    End If
    CQ4PDecodeParam(pname, PtrAdd(s, vStart), valueLen, propId)
    If g_q4Failed = 1 Then
      g_q4pArgCount = argBase
      Return -1
    End If
  End While
End Function

' =============================================================================
' the reply parse
' =============================================================================

Public Sub CQ4ParseReset(thinking As Integer, toolsDoc As JsonDoc, toolsId As Integer)
  If g_q4pAlive = 1 Then
    ArenaDestroy(ByRef g_q4pArena)
    g_q4pAlive = 0
  End If
  g_q4pArenaCap = 1048576
  g_q4pArena = ArenaCreate(1048576)
  g_q4pAlive = 1
  g_q4pToolsDoc = toolsDoc
  g_q4pToolsId = toolsId
  g_q4pState = CQ4P_ST_REASONING
  If thinking = 0 Then
    g_q4pState = CQ4P_ST_CONTENT
  End If
  g_q4pThinkOpen = 0
  g_q4pLead = 0
  g_q4pCallCount = 0
  g_q4pArgCount = 0
  g_q4pReasonLen = 0
  g_q4pContentLen = 0
  CQ4PResetTrack()
End Sub

Public Function CQ4ParseReply(text As Pointer) As Integer
  If (g_q4pAlive = 0) Or IsNull(text) Then
    Return CQ4_ERR_RANGE
  End If
  g_q4Failed = 0
  ' the reason/content buffers below are each textLen+64 and the mark
  ' machinery allocates a few more textLen-sized blocks: a reply over
  ' ~500 KiB would OOM the 1 MiB default arena — and the runtime exits on
  ' an arena OOM — so grow the arena off the reply first.
  ' QUIRK (2026-12-13 incident): x8+256K was calibrated on normal prose;
  ' a degenerate 300 s reply (benchmark task abc338_f, 131072-token cap)
  ' overflowed it and the runtime's exit took the whole server down.
  ' x16+512K plus the ArenaRemaining guards in CQ4PCopyN / CQ4PUnmark /
  ' CQ4PparseToolCall turn that failure mode into a failed request.
  ' Residual exposure: std JsonParse internals allocate unguarded — the
  ' margin covers realistic tool-argument JSON until TryArenaAlloc lands.
  Dim q4Need As Long = Long(StrLen(text)) * 16 + 524288
  If q4Need > g_q4pArenaCap Then
    ArenaDestroy(ByRef g_q4pArena)
    g_q4pArenaCap = q4Need
    g_q4pArena = ArenaCreate(q4Need)
  End If
  g_q4pText = text
  g_q4pLen = StrLen(text)
  g_q4pPos = 0
  g_q4pReasonCap = g_q4pLen + 64
  g_q4pContentCap = g_q4pLen + 64
  g_q4pReasonBuf = ArenaAllocBytes(ByRef g_q4pArena, g_q4pReasonCap + 1)
  g_q4pContentBuf = ArenaAllocBytes(ByRef g_q4pArena, g_q4pContentCap + 1)
  If IsNull(g_q4pReasonBuf) Or IsNull(g_q4pContentBuf) Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return g_q4ErrCode
  End If
  g_q4pReasonLen = 0
  g_q4pContentLen = 0

  While g_q4pPos < g_q4pLen Do
    If (g_q4pState = CQ4P_ST_REASONING) Or ((g_q4pState = CQ4P_ST_CONTENT) And (g_q4pThinkOpen = 1)) Then
      ' --- reasoning branch ---
      If g_q4pLead = 1 Then
        g_q4pLead = 0
        While g_q4pPos < g_q4pLen Do
          If (Long(g_q4pText(g_q4pPos)) And 255) <> 10 Then
            Break
          End If
          g_q4pPos = g_q4pPos + 1
        End While
      End If
      Dim i As Integer = CQ4PFindMark(CQ4P_MK_THINK_CLOSE, g_q4pText, g_q4pPos, g_q4pLen)
      Dim c As Integer = CQ4PFindMark(CQ4P_MK_CALL_OPEN, g_q4pText, g_q4pPos, g_q4pLen)
      If (c >= 0) And ((i < 0) Or (c < i)) Then
        ' a call opener inside the thinking: is it the model's call?
        CQ4PSnapTrack()
        If c > g_q4pPos Then
          CQ4PTrack(g_q4pText, g_q4pPos, c)
        End If
        Dim opens As Integer = 0
        If (Not CQ4PInCode()) Then
          If CQ4PBlank(AddressOf(g_q4pLine(0)), 0, g_q4pLineLen) Then
            opens = 1
          End If
        End If
        CQ4PRestoreTrack()
        If opens = 1 Then
          ' rest = text[c+4:].lstrip()
          Dim rs As Integer = c + 4
          While rs < g_q4pLen Do
            If Not CQ4IsWs(Long(g_q4pText(rs)) And 255) Then
              Break
            End If
            rs = rs + 1
          End While
          If (g_q4pLen - rs) < 10 Then
            ' the name has not arrived: with final text it never can —
            ' the opener is text the model writes about
            CQ4PEmitRange(0, g_q4pText, g_q4pPos, c + 4)
            g_q4pPos = c + 4
            Continue
          End If
          If Not CQ4PStartsWith(PtrAdd(g_q4pText, rs), "<function=") Then
            CQ4PEmitRange(0, g_q4pText, g_q4pPos, c + 4)
            g_q4pPos = c + 4
            Continue
          End If
          If c > g_q4pPos Then
            CQ4PEmitRange(0, g_q4pText, g_q4pPos, c)
          End If
          g_q4pThinkOpen = 1
          g_q4pLead = 0
          CQ4PResetTrack()
          g_q4pPos = c + 4
          g_q4pState = CQ4P_ST_CALL
          Continue
        End If
        ' not a call: the opener is reasoning text
        CQ4PEmitRange(0, g_q4pText, g_q4pPos, c + 4)
        g_q4pPos = c + 4
        Continue
      End If
      If i < 0 Then
        ' no more tags: the rest is reasoning (the loop condition ends
        ' the pass: g_q4pPos is at the end)
        CQ4PEmitRange(0, g_q4pText, g_q4pPos, g_q4pLen)
        g_q4pPos = g_q4pLen
      Else
        ' by_id: a think close is never a quoted mention
        If i > g_q4pPos Then
          CQ4PEmitRange(0, g_q4pText, g_q4pPos, i)
        End If
        g_q4pPos = i + 4
        g_q4pState = CQ4P_ST_CONTENT
        g_q4pLead = 0
        g_q4pThinkOpen = 0
        Dim nl(2) As Byte
        nl(0) = 10
        CQ4PTrack(AddressOf(nl(0)), 0, 1)
        CQ4PResetTrackKeepFence()
      End If
      Continue
    End If

    If g_q4pState = CQ4P_ST_CONTENT Then
      ' --- content branch ---
      If g_q4pLead = 1 Then
        g_q4pLead = 0
        While g_q4pPos < g_q4pLen Do
          If (Long(g_q4pText(g_q4pPos)) And 255) <> 10 Then
            Break
          End If
          g_q4pPos = g_q4pPos + 1
        End While
      End If
      Dim i2 As Integer = CQ4PFindMark(CQ4P_MK_CALL_OPEN, g_q4pText, g_q4pPos, g_q4pLen)
      If i2 < 0 Then
        CQ4PEmitRange(1, g_q4pText, g_q4pPos, g_q4pLen)
        g_q4pPos = g_q4pLen
      Else
        If i2 > g_q4pPos Then
          CQ4PEmitRange(1, g_q4pText, g_q4pPos, i2)
        End If
        g_q4pPos = i2 + 4
        g_q4pState = CQ4P_ST_CALL
      End If
      Continue
    End If

    ' --- call branch ---
    Dim i3 As Integer = CQ4PFindMark(CQ4P_MK_CALL_CLOSE, g_q4pText, g_q4pPos, g_q4pLen)
    If i3 < 0 Then
      ' an unterminated call becomes content: the opener mark + the body
      CQ4PEmitMarkRaw(1, CQ4P_MK_CALL_OPEN)
      CQ4PEmitRange(1, g_q4pText, g_q4pPos, g_q4pLen)
      g_q4pPos = g_q4pLen
      Continue
    End If
    Dim bodyStart As Integer = g_q4pPos
    Dim bodyLen As Integer = i3 - bodyStart
    g_q4pPos = i3 + 4
    ' the body is a slice of the input text: copy it to an exact
    ' NUL-terminated arena string before any length-based operation
    Dim bodyStr As Pointer = CQ4PCopyN(PtrAdd(g_q4pText, bodyStart), bodyLen)
    If IsNull(bodyStr) Then
      CQ4Fail(CQ4_ERR_RANGE, "out of memory")
      Return g_q4ErrCode
    End If
    ' the name for the schema lookup: body.strip()[10:] up to ">"
    Dim bs As Pointer = CQ4Strip(ByRef g_q4pArena, bodyStr)
    Dim schemaId As Integer = -1
    If StrLen(bs) >= 10 Then
      Dim gt2 As Integer = CQ4PFind(">", bs, 10, StrLen(bs))
      If gt2 >= 0 Then
        schemaId = CQ4PToolByName(CQ4PCopyN(AddressOf(bs(10)), gt2 - 10))
      Else
        schemaId = CQ4PToolByName(CQ4PCopyN(AddressOf(bs(10)), StrLen(bs) - 10))
      End If
    Else
      schemaId = CQ4PToolByName("")
    End If
    If CQ4PparseToolCall(bodyStr, bodyLen, schemaId) <> 0 Then
      ' a call that does not parse is text: the tags go back as their text
      Dim whichKind As Integer = 1
      If g_q4pThinkOpen = 1 Then
        whichKind = 0
      End If
      CQ4PEmitMarkRaw(whichKind, CQ4P_MK_CALL_OPEN)
      CQ4PEmitRaw(whichKind, PtrAdd(g_q4pText, bodyStart), bodyLen)
      CQ4PEmitMarkRaw(whichKind, CQ4P_MK_CALL_CLOSE)
      g_q4pState = CQ4P_ST_CONTENT
      g_q4pLead = 1
      Continue
    End If
    g_q4pState = CQ4P_ST_CONTENT
    g_q4pLead = 1
  End While

  If g_q4Failed = 1 Then
    Return g_q4ErrCode
  End If

  ' marks back as tags in the outputs
  Dim rtext As Pointer = CQ4PUnmark(g_q4pReasonBuf, g_q4pReasonLen)
  If IsNull(rtext) Then
    Return g_q4ErrCode
  End If
  g_q4pReasonBuf = rtext
  Dim ctext As Pointer = CQ4PUnmark(g_q4pContentBuf, g_q4pContentLen)
  If IsNull(ctext) Then
    Return g_q4ErrCode
  End If
  g_q4pContentBuf = ctext
  ' and in the call names / string arguments
  Dim ci As Integer = 0
  While ci < g_q4pCallCount Do
    If Not IsNull(g_q4pCallName(ci)) Then
      Dim nm As Pointer = CQ4PUnmark(g_q4pCallName(ci), StrLen(g_q4pCallName(ci)))
      If Not IsNull(nm) Then
        g_q4pCallName(ci) = nm
      End If
    End If
    Dim aj As Integer = g_q4pCallArgStart(ci)
    Dim kend As Integer = aj + g_q4pCallArgCnt(ci)
    While aj < kend Do
      If g_q4pArgKind(aj) = 5 Then
        If Not IsNull(g_q4pArgStr(aj)) Then
          Dim av As Pointer = CQ4PUnmark(g_q4pArgStr(aj), StrLen(g_q4pArgStr(aj)))
          If Not IsNull(av) Then
            g_q4pArgStr(aj) = av
          End If
        End If
      End If
      aj = aj + 1
    End While
    ci = ci + 1
  End While
  Return CQ4_OK
End Function

Public Function CQ4ParseReasoning() As Pointer
  If g_q4pReasonLen = 0 Then
    Return ""
  End If
  Return g_q4pReasonBuf
End Function

Public Function CQ4ParseContent() As Pointer
  If g_q4pContentLen = 0 Then
    Return ""
  End If
  Return g_q4pContentBuf
End Function

Public Function CQ4ParseCallCount() As Integer
  Return g_q4pCallCount
End Function

Public Function CQ4ParseCallName(i As Integer) As Pointer
  If (i < 0) Or (i >= g_q4pCallCount) Then
    Return 0
  End If
  Return g_q4pCallName(i)
End Function

Public Function CQ4ParseCallArgCount(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4pCallCount) Then
    Return 0
  End If
  Return g_q4pCallArgCnt(i)
End Function

Private Function CQ4PArgAt(i As Integer, j As Integer) As Integer
  If (i < 0) Or (i >= g_q4pCallCount) Then
    Return -1
  End If
  If j < 0 Then
    Return -1
  End If
  Dim at As Integer = g_q4pCallArgStart(i) + j
  If at >= (g_q4pCallArgStart(i) + g_q4pCallArgCnt(i)) Then
    Return -1
  End If
  Return at
End Function

Public Function CQ4ParseCallArgKey(i As Integer, j As Integer) As Pointer
  Dim at As Integer = CQ4PArgAt(i, j)
  If at < 0 Then
    Return 0
  End If
  Return g_q4pArgKey(at)
End Function

Public Function CQ4ParseCallArgKind(i As Integer, j As Integer) As Integer
  Dim at As Integer = CQ4PArgAt(i, j)
  If at < 0 Then
    Return 0
  End If
  Return g_q4pArgKind(at)
End Function

Public Function CQ4ParseCallArgStr(i As Integer, j As Integer) As Pointer
  Dim at As Integer = CQ4PArgAt(i, j)
  If at < 0 Then
    Return 0
  End If
  Return g_q4pArgStr(at)
End Function

Public Function CQ4ParseCallArgDoc(i As Integer, j As Integer) As JsonDoc
  Dim emptyDoc As JsonDoc
  Dim at As Integer = CQ4PArgAt(i, j)
  If at < 0 Then
    Return emptyDoc
  End If
  Return g_q4pArgDoc(at)
End Function

Public Function CQ4ParseCallArgNode(i As Integer, j As Integer) As Integer
  Dim at As Integer = CQ4PArgAt(i, j)
  If at < 0 Then
    Return -1
  End If
  Return g_q4pArgNode(at)
End Function

Public Sub CQ4ParseDestroy()
  If g_q4pAlive = 1 Then
    ArenaDestroy(ByRef g_q4pArena)
    g_q4pAlive = 0
  End If
End Sub

' =============================================================================
' M2d: the incremental feed parser (Qwen4Parser.feed parity, by_id dialect)
' =============================================================================
'
' The same reply parsed as it streams: CQ4StreamFeed takes the Detokenizer's
' output chunk by chunk, queues the events the SSE layer writes as deltas
' (reasoning text, content text, a completed tool call), and holds back what
' is not decided yet — a call opener inside the thinking whose name has not
' arrived. CQ4StreamFeed(final=1) resolves the holds with the single pass's
' semantics and flushes what is left (an unterminated call becomes content;
' the flush text is the opener mark + the body, unmarked like the server's).
' The combined events of any cut of the reply equal the single pass's three
' outputs — the fixture's cut-invariance contract.
'
' The marks are the Detokenizer's characters, pushed atomically (tokenizer.vb
' TkDetokPush): a partial mark never reaches the buffer, so the by_id tag
' hold is vacuous and mark-less text goes out whole.
'
' Divergence from Python's stream_tools=True: a call is emitted whole at its
' close mark — no tool_start/tool_args pieces — so the _scan/_close_scan
' machinery is not ported. The joined arguments and the final call match;
' Python's stream_tools=False behaves the same way.
'
' Events are drained by the caller (CQ4StreamEventsClear); the text they
' point at is parser-arena memory, so the driver rewinds the arena to its
' mark (CQ4StreamMark/CQ4StreamRewind) once the events are written.

Private Static g_q4sAlive As Integer = 0
Private Static g_q4sBuf As Pointer = 0          ' the unconsumed bytes
Private Static g_q4sBufLen As Integer = 0
Private Static g_q4sBufCap As Integer = 0
Private Static g_q4sState As Integer = 0
Private Static g_q4sLead As Integer = 0
Private Static g_q4sThinkOpen As Integer = 0
Private Static g_q4sTail(4) As Byte             ' a cut inside a character:
Private Static g_q4sTailN As Integer = 0        ' its held first bytes
Private Static g_q4sEvN As Integer = 0
Private Static g_q4sEvCap As Integer = 0
Private Static g_q4sEvKind As Pointer = 0       ' Integer[]
Private Static g_q4sEvText As Pointer = 0       ' Pointer[]
Private Static g_q4sEvCall As Pointer = 0       ' Integer[]

Private Static CQ4S_EV_REASONING As Integer = 0
Private Static CQ4S_EV_CONTENT As Integer = 1
Private Static CQ4S_EV_TOOL As Integer = 2

Public Function CQ4StreamEventCount() As Integer
  Return g_q4sEvN
End Function

Public Function CQ4StreamEventKind(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4sEvN) Then
    Return -1
  End If
  Return PtrRead(PtrAdd(g_q4sEvKind, Long(i) * Long(SizeOf(Integer))), Integer)
End Function

' The event's text (kinds REASONING/CONTENT): parser-arena, NUL-terminated.
Public Function CQ4StreamEventText(i As Integer) As Pointer
  If (i < 0) Or (i >= g_q4sEvN) Then
    Return 0
  End If
  Return PtrRead(PtrAdd(g_q4sEvText, Long(i) * Long(SizeOf(Pointer))), Pointer)
End Function

' The event's call pool index (kind TOOL): read via the CQ4ParseCall* pool.
Public Function CQ4StreamEventCall(i As Integer) As Integer
  If (i < 0) Or (i >= g_q4sEvN) Then
    Return -1
  End If
  Return PtrRead(PtrAdd(g_q4sEvCall, Long(i) * Long(SizeOf(Integer))), Integer)
End Function

Public Sub CQ4StreamEventsClear()
  g_q4sEvN = 0
End Sub

' The parser arena's mark/rewind: the driver rewinds after the events are
' written, so a long stream's arena stays one tick's worth.
Public Function CQ4StreamMark() As Long
  Return ArenaMark(ByRef g_q4pArena)
End Function

Public Sub CQ4StreamRewind(mark As Long)
  ArenaRewind(ByRef g_q4pArena, mark)
End Sub

' Python counts the thinking tokens by checking parser.state == "reasoning"
' before feeding each token; the driver asks this per id, before the feed.
Public Function CQ4StreamInReasoning() As Integer
  If (g_q4sAlive = 0) Then
    Return 0
  End If
  If g_q4sState = CQ4P_ST_REASONING Then
    Return 1
  End If
  Return 0
End Function

' 1 when the parser holds bytes back (a cut inside a character, or an
' opener whose name has not arrived): the stream is not at a clean point
' (Python's parser.buf in the guard checks).
Public Function CQ4StreamHeld() As Integer
  If (g_q4sAlive = 0) Then
    Return 0
  End If
  If (g_q4sBufLen > 0) Or (g_q4sTailN > 0) Then
    Return 1
  End If
  Return 0
End Function

Public Function CQ4StreamReset(thinking As Integer, toolsDoc As JsonDoc, toolsId As Integer) As Integer
  CQ4ParseReset(thinking, toolsDoc, toolsId)
  g_q4Failed = 0
  g_q4sAlive = 1
  g_q4sBufCap = 8192
  g_q4sBuf = Malloc(g_q4sBufCap)
  If IsNull(g_q4sBuf) Then
    g_q4sAlive = 0
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return g_q4ErrCode
  End If
  g_q4sBufLen = 0
  g_q4sTailN = 0
  g_q4sState = g_q4pState
  g_q4sLead = 0
  g_q4sThinkOpen = 0
  g_q4sEvN = 0
  g_q4sEvCap = 64
  g_q4sEvKind = Malloc(Long(g_q4sEvCap) * Long(SizeOf(Integer)))
  g_q4sEvText = Malloc(Long(g_q4sEvCap) * Long(SizeOf(Pointer)))
  g_q4sEvCall = Malloc(Long(g_q4sEvCap) * Long(SizeOf(Integer)))
  If IsNull(g_q4sEvKind) Or IsNull(g_q4sEvText) Or IsNull(g_q4sEvCall) Then
    g_q4sAlive = 0
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return g_q4ErrCode
  End If
  Return CQ4_OK
End Function

Public Sub CQ4StreamDestroy()
  If Not IsNull(g_q4sBuf) Then
    Free(g_q4sBuf)
  End If
  If Not IsNull(g_q4sEvKind) Then
    Free(g_q4sEvKind)
  End If
  If Not IsNull(g_q4sEvText) Then
    Free(g_q4sEvText)
  End If
  If Not IsNull(g_q4sEvCall) Then
    Free(g_q4sEvCall)
  End If
  g_q4sBuf = 0
  g_q4sBufLen = 0
  g_q4sBufCap = 0
  g_q4sTailN = 0
  g_q4sEvKind = 0
  g_q4sEvText = 0
  g_q4sEvCall = 0
  g_q4sEvN = 0
  g_q4sEvCap = 0
  g_q4sAlive = 0
  CQ4ParseDestroy()
End Sub

' --- buffer helpers ---

Private Function CQ4SGrowBuf(need As Integer) As Integer
  If need <= g_q4sBufCap Then
    Return 1
  End If
  Dim newCap As Integer = g_q4sBufCap
  If newCap < 8192 Then
    newCap = 8192
  End If
  While newCap < need Do
    newCap = newCap * 2
  End While
  Dim nb As Pointer = Malloc(newCap)
  If IsNull(nb) Then
    Return 0
  End If
  Dim i As Integer = 0
  While i < g_q4sBufLen Do
    nb(i) = g_q4sBuf(i)
    i = i + 1
  End While
  Free(g_q4sBuf)
  g_q4sBuf = nb
  g_q4sBufCap = newCap
  Return 1
End Function

Private Sub CQ4SConsume(n As Integer)
  If n <= 0 Then
    Return
  End If
  Dim i As Integer = 0
  While i < (g_q4sBufLen - n) Do
    g_q4sBuf(i) = g_q4sBuf(i + n)
    i = i + 1
  End While
  g_q4sBufLen = g_q4sBufLen - n
End Sub

Private Function CQ4SGrowEvs(need As Integer) As Integer
  If need <= g_q4sEvCap Then
    Return 1
  End If
  Dim newCap As Integer = g_q4sEvCap
  If newCap < 64 Then
    newCap = 64
  End If
  While newCap < need Do
    newCap = newCap * 2
  End While
  Dim nk As Pointer = Malloc(Long(newCap) * Long(SizeOf(Integer)))
  Dim nt As Pointer = Malloc(Long(newCap) * Long(SizeOf(Pointer)))
  Dim nc As Pointer = Malloc(Long(newCap) * Long(SizeOf(Integer)))
  If IsNull(nk) Or IsNull(nt) Or IsNull(nc) Then
    If Not IsNull(nk) Then
      Free(nk)
    End If
    If Not IsNull(nt) Then
      Free(nt)
    End If
    If Not IsNull(nc) Then
      Free(nc)
    End If
    Return 0
  End If
  Dim i As Integer = 0
  While i < g_q4sEvN Do
    Dim ok As Integer = PtrRead(PtrAdd(g_q4sEvKind, Long(i) * Long(SizeOf(Integer))), Integer)
    Dim ot As Pointer = PtrRead(PtrAdd(g_q4sEvText, Long(i) * Long(SizeOf(Pointer))), Pointer)
    Dim oc As Integer = PtrRead(PtrAdd(g_q4sEvCall, Long(i) * Long(SizeOf(Integer))), Integer)
    PtrWrite(PtrAdd(nk, Long(i) * Long(SizeOf(Integer))), Integer, ok)
    PtrWrite(PtrAdd(nt, Long(i) * Long(SizeOf(Pointer))), Pointer, ot)
    PtrWrite(PtrAdd(nc, Long(i) * Long(SizeOf(Integer))), Integer, oc)
    i = i + 1
  End While
  Free(g_q4sEvKind)
  Free(g_q4sEvText)
  Free(g_q4sEvCall)
  g_q4sEvKind = nk
  g_q4sEvText = nt
  g_q4sEvCall = nc
  g_q4sEvCap = newCap
  Return 1
End Function

' Queue one event. src/text: the raw bytes (marks included); the event
' carries the unmarked text (the server's _event_text). track=1 updates the
' code tracker (the server's _reasoning/_track); the failed-call text does
' not track (its Event append is direct).
Private Sub CQ4SEmit(kind As Integer, src As Pointer, srcLen As Integer, track As Integer)
  If IsNull(src) Then
    Return
  End If
  If (track = 1) And (srcLen > 0) Then
    CQ4PTrack(src, 0, srcLen)
  End If
  Dim u As Pointer = CQ4PUnmark(src, srcLen)
  If IsNull(u) Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return
  End If
  If CQ4SGrowEvs(g_q4sEvN + 1) = 0 Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return
  End If
  PtrWrite(PtrAdd(g_q4sEvKind, Long(g_q4sEvN) * Long(SizeOf(Integer))), Integer, kind)
  PtrWrite(PtrAdd(g_q4sEvText, Long(g_q4sEvN) * Long(SizeOf(Pointer))), Pointer, u)
  PtrWrite(PtrAdd(g_q4sEvCall, Long(g_q4sEvN) * Long(SizeOf(Integer))), Integer, -1)
  g_q4sEvN = g_q4sEvN + 1
End Sub

' Queue a completed-call event (the call pool's index ci).
Private Sub CQ4SEmitCall(ci As Integer)
  If CQ4SGrowEvs(g_q4sEvN + 1) = 0 Then
    CQ4Fail(CQ4_ERR_RANGE, "out of memory")
    Return
  End If
  PtrWrite(PtrAdd(g_q4sEvKind, Long(g_q4sEvN) * Long(SizeOf(Integer))), Integer, CQ4S_EV_TOOL)
  PtrWrite(PtrAdd(g_q4sEvText, Long(g_q4sEvN) * Long(SizeOf(Pointer))), Pointer, 0)
  PtrWrite(PtrAdd(g_q4sEvCall, Long(g_q4sEvN) * Long(SizeOf(Integer))), Integer, ci)
  g_q4sEvN = g_q4sEvN + 1
End Sub

' The call's name and kind-5 string arguments with their marks back as tags
' (the single pass does this over all calls at the end of the reply).
Private Sub CQ4SUnmarkCall(ci As Integer)
  If (ci < 0) Or (ci >= g_q4pCallCount) Then
    Return
  End If
  If Not IsNull(g_q4pCallName(ci)) Then
    Dim nm As Pointer = CQ4PUnmark(g_q4pCallName(ci), StrLen(g_q4pCallName(ci)))
    If Not IsNull(nm) Then
      g_q4pCallName(ci) = nm
    End If
  End If
  Dim aj As Integer = g_q4pCallArgStart(ci)
  Dim kend As Integer = aj + g_q4pCallArgCnt(ci)
  While aj < kend Do
    If g_q4pArgKind(aj) = 5 Then
      If Not IsNull(g_q4pArgStr(aj)) Then
        Dim av As Pointer = CQ4PUnmark(g_q4pArgStr(aj), StrLen(g_q4pArgStr(aj)))
        If Not IsNull(av) Then
          g_q4pArgStr(aj) = av
        End If
      End If
    End If
    aj = aj + 1
  End While
End Sub

' The unterminated-call flush text: the opener mark + what is held, raw.
Private Function CQ4SOpenCallText(heldLen As Integer) As Pointer
  Dim buf As Pointer = Malloc(heldLen + 5)
  If IsNull(buf) Then
    Return 0
  End If
  buf(0) = 243
  buf(1) = 176
  buf(2) = 184
  buf(3) = 136  ' <tool_call>
  Dim i As Integer = 0
  While i < heldLen Do
    buf(4 + i) = g_q4sBuf(i)
    i = i + 1
  End While
  Return buf
End Function

' The trailing bytes of an incomplete UTF-8 sequence (0..3): a feed cut
' inside a character holds them for the next one. A stray run without a
' lead is not held (the Detokenizer would have replaced it already).
Private Function CQ4STailIncomplete() As Integer
  Dim n As Integer = g_q4sBufLen
  If n = 0 Then
    Return 0
  End If
  Dim limit As Integer = n - 4
  If limit < 0 Then
    limit = 0
  End If
  Dim i As Integer = n - 1
  Dim cont As Integer = 0
  While (i >= limit) And ((Long(g_q4sBuf(i)) And 255) >= 128) And ((Long(g_q4sBuf(i)) And 255) < 192) Do
    cont = cont + 1
    i = i - 1
  End While
  If (i < limit) Or (i < 0) Then
    Return 0
  End If
  Dim lead As Integer = Long(g_q4sBuf(i)) And 255
  If lead < 192 Then
    Return 0
  End If
  Dim need As Integer = 2
  If lead >= 240 Then
    need = 4
  Else
    If lead >= 224 Then
      need = 3
    End If
  End If
  If (cont + 1) < need Then
    Return cont + 1
  End If
  Return 0
End Function

' Feed the reply's next bytes. final=1: this is the end of the reply — the
' holds resolve with the single pass's semantics and the rest flushes.
Public Function CQ4StreamFeed(text As Pointer, textLen As Integer, final As Integer) As Integer
  If g_q4sAlive = 0 Then
    Return CQ4_ERR_RANGE
  End If
  g_q4Failed = 0
  ' the held tail (a cut inside a character) goes back after the held bytes
  ' and before the new text (it WAS the buffer's trailing bytes)
  If g_q4sTailN > 0 Then
    If CQ4SGrowBuf(g_q4sBufLen + g_q4sTailN + textLen) = 0 Then
      CQ4Fail(CQ4_ERR_RANGE, "out of memory")
      Return g_q4ErrCode
    End If
    Dim si As Integer = 0
    While si < g_q4sTailN Do
      g_q4sBuf(g_q4sBufLen + si) = g_q4sTail(si)
      si = si + 1
    End While
    g_q4sBufLen = g_q4sBufLen + g_q4sTailN
    g_q4sTailN = 0
  End If
  If (textLen > 0) And (Not IsNull(text)) Then
    If CQ4SGrowBuf(g_q4sBufLen + textLen) = 0 Then
      CQ4Fail(CQ4_ERR_RANGE, "out of memory")
      Return g_q4ErrCode
    End If
    Dim ai As Integer = 0
    While ai < textLen Do
      g_q4sBuf(g_q4sBufLen + ai) = text(ai)
      ai = ai + 1
    End While
    g_q4sBufLen = g_q4sBufLen + textLen
  End If
  ' a cut inside a character: hold its first bytes for the next feed (the
  ' final feed lets them go — the real Detokenizer never splits one)
  If final = 0 Then
    Dim tailN As Integer = CQ4STailIncomplete()
    If tailN > 0 Then
      Dim ti As Integer = 0
      While ti < tailN Do
        g_q4sTail(ti) = g_q4sBuf(g_q4sBufLen - tailN + ti)
        ti = ti + 1
      End While
      g_q4sTailN = tailN
      g_q4sBufLen = g_q4sBufLen - tailN
    End If
  End If

  Dim hold As Integer = 0
  While (g_q4sBufLen > 0) And (hold = 0) Do
    If (g_q4sState = CQ4P_ST_REASONING) Or ((g_q4sState = CQ4P_ST_CONTENT) And (g_q4sThinkOpen = 1)) Then
      ' --- reasoning branch ---
      If g_q4sLead = 1 Then
        g_q4sLead = 0
        While (g_q4sBufLen > 0) And ((Long(g_q4sBuf(0)) And 255) = 10) Do
          CQ4SConsume(1)
        End While
      End If
      Dim i As Integer = CQ4PFindMark(CQ4P_MK_THINK_CLOSE, g_q4sBuf, 0, g_q4sBufLen)
      Dim c As Integer = CQ4PFindMark(CQ4P_MK_CALL_OPEN, g_q4sBuf, 0, g_q4sBufLen)
      If (c >= 0) And ((i < 0) Or (c < i)) Then
        ' a call opener inside the thinking: the model's call, or text?
        CQ4PSnapTrack()
        If c > 0 Then
          CQ4PTrack(g_q4sBuf, 0, c)
        End If
        Dim opens As Integer = 0
        If Not CQ4PInCode() Then
          If CQ4PBlank(AddressOf(g_q4pLine(0)), 0, g_q4pLineLen) Then
            opens = 1
          End If
        End If
        CQ4PRestoreTrack()
        If opens = 1 Then
          Dim rs As Integer = c + 4
          While rs < g_q4sBufLen Do
            If Not CQ4IsWs(Long(g_q4sBuf(rs)) And 255) Then
              Break
            End If
            rs = rs + 1
          End While
          If (g_q4sBufLen - rs) < 10 Then
            If final = 1 Then
              ' the name can never arrive now: the opener is text
              CQ4SEmit(CQ4S_EV_REASONING, g_q4sBuf, c + 4, 1)
              CQ4SConsume(c + 4)
              Continue
            End If
            hold = 1  ' the name has not arrived: hold until it does
          Else
            If Not CQ4PStartsWith(PtrAdd(g_q4sBuf, rs), "<function=") Then
              CQ4SEmit(CQ4S_EV_REASONING, g_q4sBuf, c + 4, 1)
              CQ4SConsume(c + 4)
              Continue
            End If
            If c > 0 Then
              CQ4SEmit(CQ4S_EV_REASONING, g_q4sBuf, c, 1)
            End If
            CQ4SConsume(c + 4)
            g_q4sThinkOpen = 1
            g_q4sLead = 0
            CQ4PResetTrack()
            g_q4sState = CQ4P_ST_CALL
            Continue
          End If
        Else
          ' not a call: the opener is reasoning text
          CQ4SEmit(CQ4S_EV_REASONING, g_q4sBuf, c + 4, 1)
          CQ4SConsume(c + 4)
          Continue
        End If
      End If
      If hold = 1 Then
        Break
      End If
      If i < 0 Then
        ' no more tags: the rest is reasoning (by_id holds nothing back)
        CQ4SEmit(CQ4S_EV_REASONING, g_q4sBuf, g_q4sBufLen, 1)
        CQ4SConsume(g_q4sBufLen)
        Break
      End If
      ' a think close (by_id: never a quoted mention)
      If i > 0 Then
        CQ4SEmit(CQ4S_EV_REASONING, g_q4sBuf, i, 1)
      End If
      CQ4SConsume(i + 4)
      g_q4sState = CQ4P_ST_CONTENT
      g_q4sLead = 0  ' Qwen4Parser: trim_newlines=False
      g_q4sThinkOpen = 0
      Dim nl(2) As Byte
      nl(0) = 10
      CQ4PTrack(AddressOf(nl(0)), 0, 1)
      CQ4PResetTrackKeepFence()
      Continue
    End If

    If g_q4sState = CQ4P_ST_CONTENT Then
      ' --- content branch ---
      If g_q4sLead = 1 Then
        g_q4sLead = 0
        While (g_q4sBufLen > 0) And ((Long(g_q4sBuf(0)) And 255) = 10) Do
          CQ4SConsume(1)
        End While
      End If
      Dim i2 As Integer = CQ4PFindMark(CQ4P_MK_CALL_OPEN, g_q4sBuf, 0, g_q4sBufLen)
      If i2 < 0 Then
        CQ4SEmit(CQ4S_EV_CONTENT, g_q4sBuf, g_q4sBufLen, 1)
        CQ4SConsume(g_q4sBufLen)
        Break
      End If
      ' by_id: an opener in the answer always opens the call
      If i2 > 0 Then
        CQ4SEmit(CQ4S_EV_CONTENT, g_q4sBuf, i2, 1)
      End If
      CQ4SConsume(i2 + 4)
      g_q4sState = CQ4P_ST_CALL
      Continue
    End If

    ' --- call branch ---
    Dim i3 As Integer = CQ4PFindMark(CQ4P_MK_CALL_CLOSE, g_q4sBuf, 0, g_q4sBufLen)
    If i3 < 0 Then
      hold = 1  ' the close has not arrived (final: the flush closes it)
      Break
    End If
    Dim bodyLen As Integer = i3
    Dim bodyStr As Pointer = CQ4PCopyN(g_q4sBuf, bodyLen)
    If IsNull(bodyStr) Then
      CQ4Fail(CQ4_ERR_RANGE, "out of memory")
      Return g_q4ErrCode
    End If
    ' the name for the schema lookup: body.strip()[10:] up to ">"
    Dim bs As Pointer = CQ4Strip(ByRef g_q4pArena, bodyStr)
    Dim schemaId As Integer = -1
    If StrLen(bs) >= 10 Then
      Dim gt2 As Integer = CQ4PFind(">", bs, 10, StrLen(bs))
      If gt2 >= 0 Then
        schemaId = CQ4PToolByName(CQ4PCopyN(AddressOf(bs(10)), gt2 - 10))
      Else
        schemaId = CQ4PToolByName(CQ4PCopyN(AddressOf(bs(10)), StrLen(bs) - 10))
      End If
    Else
      schemaId = CQ4PToolByName("")
    End If
    CQ4SConsume(bodyLen + 4)
    If CQ4PparseToolCall(bodyStr, bodyLen, schemaId) <> 0 Then
      ' a call that does not parse is text: the tags go back as their text
      Dim raw As Pointer = Malloc(bodyLen + 9)
      If IsNull(raw) Then
        CQ4Fail(CQ4_ERR_RANGE, "out of memory")
        Return g_q4ErrCode
      End If
      raw(0) = 243
      raw(1) = 176
      raw(2) = 184
      raw(3) = 136  ' <tool_call>
      Dim k As Integer = 0
      While k < bodyLen Do
        raw(4 + k) = bodyStr(k)
        k = k + 1
      End While
      raw(4 + bodyLen) = 243
      raw(5 + bodyLen) = 176
      raw(6 + bodyLen) = 184
      raw(7 + bodyLen) = 135  ' </tool_call>
      Dim whichKind As Integer = CQ4S_EV_CONTENT
      If g_q4sThinkOpen = 1 Then
        whichKind = CQ4S_EV_REASONING
      End If
      CQ4SEmit(whichKind, raw, bodyLen + 8, 0)
      Free(raw)
      g_q4sState = CQ4P_ST_CONTENT
      g_q4sLead = 1
      Continue
    End If
    ' the completed call: unmark its name and string values, queue it
    Dim ci As Integer = g_q4pCallCount - 1
    CQ4SUnmarkCall(ci)
    CQ4SEmitCall(ci)
    g_q4sState = CQ4P_ST_CONTENT
    g_q4sLead = 1
    Continue
  End While

  If g_q4Failed = 1 Then
    Return g_q4ErrCode
  End If

  If final = 1 Then
    Dim thinks As Integer = 0
    If (g_q4sState = CQ4P_ST_REASONING) Or ((g_q4sState = CQ4P_ST_CONTENT) And (g_q4sThinkOpen = 1)) Then
      thinks = 1
    End If
    Dim isTC As Integer = 0
    If g_q4sBufLen = 4 Then
      If (Long(g_q4sBuf(0)) And 255) = 243 Then
        If (Long(g_q4sBuf(1)) And 255) = 176 Then
          If (Long(g_q4sBuf(2)) And 255) = 184 Then
            If (Long(g_q4sBuf(3)) And 255) = 130 Then
              isTC = 1
            End If
          End If
        End If
      End If
    End If
    If (thinks = 1) And (isTC = 1) Then
      ' the output ends on the held tag: the thinking's end
      g_q4sBufLen = 0
      g_q4sState = CQ4P_ST_CONTENT
      g_q4sThinkOpen = 0
    End If
    If g_q4sBufLen > 0 Then
      If g_q4sState = CQ4P_ST_CALL Then
        ' an unterminated call becomes content: the opener + the body
        Dim raw2 As Pointer = CQ4SOpenCallText(g_q4sBufLen)
        If IsNull(raw2) Then
          CQ4Fail(CQ4_ERR_RANGE, "out of memory")
          Return g_q4ErrCode
        End If
        CQ4SEmit(CQ4S_EV_CONTENT, raw2, g_q4sBufLen + 4, 0)
        Free(raw2)
      Else
        Dim kindE As Integer = CQ4S_EV_CONTENT
        If thinks = 1 Then
          kindE = CQ4S_EV_REASONING
        End If
        CQ4SEmit(kindE, g_q4sBuf, g_q4sBufLen, 0)
      End If
      g_q4sBufLen = 0
    End If
  End If

  If g_q4Failed = 1 Then
    Return g_q4ErrCode
  End If
  Return CQ4_OK
End Function
