' verbose-basalt src/tokenizer.vb — P0.4 M2: the server-side tokenizer face.
'
' The engine tokenizes on the text_prompt=1 path (GENT carries raw UTF-8 +
' plain=/cut= byte offsets), so the server needs NO BPE encoder — only:
'   1. the chat encoder (M3, qwen4_chat.vb), and
'   2. the detokenizer: engine token ids -> raw bytes (the GPT-2 byte
'      alphabet inverted) -> incremental UTF-8 -> text, with the dialect's
'      control tokens written as their private-use marks so the reply
'      parser can tell a token from text that merely spells it
'      (serve/util/text.py Detokenizer parity).
'
' Byte alphabet (tools/tokenizer.py bytes_to_unicode): bytes 33..126,
' 161..172, 174..255 map to themselves; the other 68 (0..32, 127..160,
' 173) shift to U+0100..U+0143 in order. Inverse:
'   c in 33..126 / 161..172 / 174..255  -> byte c
'   c in 256..288                        -> c - 256   (bytes 0..32)
'   c in 289..322                        -> c - 162   (bytes 127..160)
'   c = 323                              -> 173
'
' Control marks (frontend.py LITERAL_TAGS), as UTF-8:
'   <think>      U+F0E01 -> F3 B0 B8 81
'   </think>     U+F0E02 -> F3 B0 B8 82
'   <tool_call>  U+F0E08 -> F3 B0 B8 88
'   </tool_call> U+F0E07 -> F3 B0 B8 87
' A mark push cuts any held split character there with one U+FFFD
' (Python: inc.decode(b"", final=True) + mark).
'
' Incremental UTF-8: complete characters pass through; a valid-but-
' incomplete trailing sequence is held across pushes; an invalid byte or
' continuation emits one U+FFFD (errors="replace" parity) and resyncs;
' TkDetokFinal flushes a held sequence as one U+FFFD.
'
' Load: TkLoadFromPack reads tokenizer/vocab.json (flat {token: id},
' inverted into an id -> token-pointer array) and tokenizer/tokenizer.json
' (vocab_size) from the currently open pack. Control/stop ids are resolved
' by scanning the vocab for the six literals — the server never encodes,
' so an exact-string match stands in for Python's encode(tag,
' parse_special=True) single-id assertion.
'
' Divergences from Python (documented): token_bytes' special-literal
' fallback (a special whose text holds a character outside the byte
' alphabet decodes as its raw UTF-8) is not ported — every control literal
' of this format is ASCII and inside the alphabet, so the branch is dead
' here; an out-of-alphabet character is a loud TK_ERR_ALPHA instead.
' token_type.json is not read: the model is gpt2 (no sentencepiece
' <0xNN> tokens) and detokenization needs no types.
'
' VerBose note: Byte is i8 — every raw byte read is masked And 255
' (see pack.vb PkByte).

Include "pack.vb"
Include "strings.vb"
Include "json.vb"

Public Static TK_OK As Integer = 0
Public Static TK_ERR_NOTFOUND As Integer = -1   ' section absent / read failed
Public Static TK_ERR_JSON As Integer = -2       ' bad JSON / shape
Public Static TK_ERR_RANGE As Integer = -3      ' vocab_size out of sane range / alloc failed
Public Static TK_ERR_ID As Integer = -4         ' token id outside the vocabulary
Public Static TK_ERR_ALPHA As Integer = -5      ' character outside the byte alphabet
Public Static TK_ERR_BUF As Integer = -6        ' output buffer too small

' Control-id slots: 0 <think>, 1 </think>, 2 <tool_call>, 3 </tool_call>,
' 4 <|im_end|>, 5 <|endoftext|>. Slots 0-3 carry marks; 4-5 are stop ids.
Public Static TK_SLOT_THINK_OPEN As Integer = 0
Public Static TK_SLOT_THINK_CLOSE As Integer = 1
Public Static TK_SLOT_CALL_OPEN As Integer = 2
Public Static TK_SLOT_CALL_CLOSE As Integer = 3
Public Static TK_SLOT_IM_END As Integer = 4
Public Static TK_SLOT_END_OF_TEXT As Integer = 5

Private Static g_tkTagTab(6) As Pointer
Private Static g_tkIdTab(6) As Long
Private Static g_tkMarkTab(16) As Byte

Private Static g_tkArenaOk As Integer = 0
Private Static g_tkArena As Arena
Private Static g_tkInv As Pointer = 0
Private Static g_tkVocabSize As Long = 0

' incremental UTF-8 decoder state (held split character)
Private Static g_dtPend(4) As Byte
Private Static g_dtPendN As Integer = 0
Private Static g_dtNeed As Integer = 0
Private Static g_dtLo As Integer = 0
Private Static g_dtHi As Integer = 0

' =============================================================================
' small helpers
' =============================================================================

' Raw byte at p[pos], masked to 0..255 (VerBose Byte is i8).
Private Function TkByteAt(p As Pointer, pos As Integer) As Integer
  Return Long(p(pos)) And 255
End Function

Public Sub TkDetokReset()
  g_dtPendN = 0
  g_dtNeed = 0
  g_dtLo = 0
  g_dtHi = 0
End Sub

Public Sub TkUnload()
  If g_tkArenaOk = 1 Then
    ArenaDestroy(ByRef g_tkArena)
    g_tkArenaOk = 0
  End If
  If Not IsNull(g_tkInv) Then
    Free(g_tkInv)
    g_tkInv = 0
  End If
  g_tkVocabSize = 0
  TkDetokReset()
End Sub

' =============================================================================
' load / unload
' =============================================================================

' Load vocab + control/stop ids from the open pack. 0 = ok.
Public Function TkLoadFromPack() As Integer
  TkUnload()

  ' --- tokenizer.json -> vocab_size ---
  Dim tjIdx As Integer = PkFindSection("tokenizer/tokenizer.json")
  If tjIdx < 0 Then
    Return TK_ERR_NOTFOUND
  End If
  If PkSectionSize(tjIdx) > 8192 Then
    Return TK_ERR_RANGE
  End If
  Dim tjBuf(8200) As Byte
  Dim tn As Long = 0
  If PkReadSection(tjIdx, AddressOf(tjBuf(0)), 8192, ByRef tn) <> PK_OK Then
    Return TK_ERR_NOTFOUND
  End If
  tjBuf(tn) = 0
  Dim ta As Arena = ArenaCreate(65536)
  Dim tdoc As JsonDoc = JsonParse(ByRef ta, AddressOf(tjBuf(0)))
  If (Not tdoc.ok) Or (Not JsonIsObject(ByRef tdoc, tdoc.root)) Then
    ArenaDestroy(ByRef ta)
    Return TK_ERR_JSON
  End If
  Dim vsId As Integer = JsonGet(ByRef tdoc, tdoc.root, "vocab_size")
  If vsId < 0 Then
    ArenaDestroy(ByRef ta)
    Return TK_ERR_JSON
  End If
  If Not JsonIsInt(ByRef tdoc, vsId) Then
    ArenaDestroy(ByRef ta)
    Return TK_ERR_JSON
  End If
  Dim vocabSize As Long = JsonAsLong(ByRef tdoc, vsId, 0)
  If (vocabSize < 1) Or (vocabSize > 10000000) Then
    ArenaDestroy(ByRef ta)
    Return TK_ERR_RANGE
  End If
  ArenaDestroy(ByRef ta)

  ' --- vocab.json -> inverted vocab ---
  Dim vjIdx As Integer = PkFindSection("tokenizer/vocab.json")
  If vjIdx < 0 Then
    Return TK_ERR_NOTFOUND
  End If
  Dim vjSize As Long = PkSectionSize(vjIdx)
  If vjSize < 2 Then
    Return TK_ERR_NOTFOUND
  End If
  Dim arenaCap As Long = (vocabSize + 64) * Long(80) + vjSize * Long(4) + 262144
  g_tkArena = ArenaCreate(arenaCap)
  g_tkArenaOk = 1
  Dim p As Pointer = 0
  Dim pl As Long = 0
  If PkReadSectionArena(vjIdx, ByRef g_tkArena, ByRef p, ByRef pl) <> PK_OK Then
    TkUnload()
    Return TK_ERR_NOTFOUND
  End If
  Dim doc As JsonDoc = JsonParseWithCap(ByRef g_tkArena, p, Integer(vocabSize + 64))
  If (Not doc.ok) Or (Not JsonIsObject(ByRef doc, doc.root)) Then
    TkUnload()
    Return TK_ERR_JSON
  End If
  If JsonLen(ByRef doc, doc.root) < 1 Then
    TkUnload()
    Return TK_ERR_JSON
  End If

  ' --- inverted array: id -> token string (Calloc'd; holes read back 0) ---
  g_tkInv = Calloc(Long(1), vocabSize * Long(8))
  If IsNull(g_tkInv) Then
    TkUnload()
    Return TK_ERR_RANGE
  End If
  g_tkVocabSize = vocabSize

  ' --- tag table (control/stop literals) + mark table ---
  g_tkTagTab(0) = "<think>"
  g_tkTagTab(1) = "</think>"
  g_tkTagTab(2) = "<tool_call>"
  g_tkTagTab(3) = "</tool_call>"
  g_tkTagTab(4) = "<|im_end|>"
  g_tkTagTab(5) = "<|endoftext|>"
  Dim s As Integer = 0
  While s < 6 Do
    g_tkIdTab(s) = -1
    s = s + 1
  End While
  ' marks: F3 B0 B8 {81,82,88,87} per slot 0..3
  Dim mt As Integer = 0
  While mt < 16 Do
    g_tkMarkTab(mt) = 0
    mt = mt + 1
  End While
  g_tkMarkTab(0) = 243
  g_tkMarkTab(1) = 176
  g_tkMarkTab(2) = 184
  g_tkMarkTab(3) = 129
  g_tkMarkTab(4) = 243
  g_tkMarkTab(5) = 176
  g_tkMarkTab(6) = 184
  g_tkMarkTab(7) = 130
  g_tkMarkTab(8) = 243
  g_tkMarkTab(9) = 176
  g_tkMarkTab(10) = 184
  g_tkMarkTab(11) = 136
  g_tkMarkTab(12) = 243
  g_tkMarkTab(13) = 176
  g_tkMarkTab(14) = 184
  g_tkMarkTab(15) = 135

  ' --- one pass over the vocab: invert + resolve the six literals ---
  Dim mem As Integer = JsonFirst(ByRef doc, doc.root)
  While mem >= 0 Do
    Dim key As Pointer = JsonKey(ByRef doc, mem)
    Dim vid As Long = JsonAsLong(ByRef doc, mem, -1)
    If (vid >= 0) And (vid < vocabSize) Then
      PtrWrite(PtrAdd(g_tkInv, vid * Long(8)), Pointer, key)
    End If
    Dim t As Integer = 0
    While t < 6 Do
      If StrEq(key, g_tkTagTab(t)) Then
        g_tkIdTab(t) = vid
      End If
      t = t + 1
    End While
    mem = JsonNext(ByRef doc, mem)
  End While

  TkDetokReset()
  Return TK_OK
End Function

' =============================================================================
' accessors
' =============================================================================

Public Function TkVocabSize() As Long
  Return g_tkVocabSize
End Function

Public Function TkTokenText(id As Long) As Pointer
  If (id < 0) Or (id >= g_tkVocabSize) Then
    Return 0
  End If
  If IsNull(g_tkInv) Then
    Return 0
  End If
  Return PtrRead(PtrAdd(g_tkInv, id * Long(8)), Pointer)
End Function

' The control-id slot this token id carries a mark for, -1 when none.
Public Function TkMarkSlot(id As Long) As Integer
  If IsNull(g_tkInv) Then
    Return -1
  End If
  Dim s As Integer = 0
  While s < 4 Do
    If (g_tkIdTab(s) >= 0) And (id = g_tkIdTab(s)) Then
      Return s
    End If
    s = s + 1
  End While
  Return -1
End Function

Public Function TkIsStopId(id As Long) As Boolean
  If IsNull(g_tkInv) Then
    Return False
  End If
  Dim s As Integer = 4
  While s < 6 Do
    If (g_tkIdTab(s) >= 0) And (id = g_tkIdTab(s)) Then
      Return True
    End If
    s = s + 1
  End While
  Return False
End Function

' The id resolved for control slot s, -1 when the vocab lacks the literal.
Public Function TkControlId(slot As Integer) As Integer
  If (slot < 0) Or (slot > 5) Then
    Return -1
  End If
  If IsNull(g_tkInv) Then
    Return -1
  End If
  Return Integer(g_tkIdTab(slot))
End Function

' The 4 mark bytes the detokenizer writes for control slot s (the mark the
' reply parser splits on), null when the slot carries no mark. Slots 0..3
' are the four marks; 4..5 (im_end, end_of_text) have none.
Public Function TkMarkBytes(slot As Integer) As Pointer
  If (slot < 0) Or (slot > 3) Then
    Return 0
  End If
  Return PtrAdd(AddressOf(g_tkMarkTab(0)), Integer(slot * 4))
End Function

' 1 when the detokenizer holds an incomplete byte sequence (Python's
' Detokenizer.pending()): the stream is not at a clean point.
Public Function TkDetokPending() As Integer
  If g_dtPendN > 0 Then
    Return 1
  End If
  Return 0
End Function

' =============================================================================
' token bytes (GPT-2 alphabet inverted)
' =============================================================================

' One UTF-8 codepoint at p[pos]: cp out, pos advanced; -1 when invalid.
Private Function TkNextCp(p As Pointer, ByRef pos As Integer, ByRef cp As Integer) As Integer
  Dim b0 As Integer = TkByteAt(p, pos)
  If b0 < 128 Then
    cp = b0
    pos = pos + 1
    Return TK_OK
  End If
  If (b0 >= 194) And (b0 <= 223) Then
    Dim b1 As Integer = TkByteAt(p, pos + 1)
    If (b1 And 192) <> 128 Then
      Return -1
    End If
    cp = ((b0 And 31) * 64) + (b1 And 63)
    pos = pos + 2
    Return TK_OK
  End If
  If (b0 >= 224) And (b0 <= 239) Then
    Dim b1 As Integer = TkByteAt(p, pos + 1)
    Dim b2 As Integer = TkByteAt(p, pos + 2)
    If ((b1 And 192) <> 128) Or ((b2 And 192) <> 128) Then
      Return -1
    End If
    cp = ((b0 And 15) * 4096) + ((b1 And 63) * 64) + (b2 And 63)
    pos = pos + 3
    Return TK_OK
  End If
  If (b0 >= 240) And (b0 <= 244) Then
    Dim b1 As Integer = TkByteAt(p, pos + 1)
    Dim b2 As Integer = TkByteAt(p, pos + 2)
    Dim b3 As Integer = TkByteAt(p, pos + 3)
    If ((b1 And 192) <> 128) Or ((b2 And 192) <> 128) Or ((b3 And 192) <> 128) Then
      Return -1
    End If
    cp = ((b0 And 7) * 262144) + ((b1 And 63) * 4096) + ((b2 And 63) * 64) + (b3 And 63)
    pos = pos + 4
    Return TK_OK
  End If
  Return -1
End Function

' Byte for one codepoint under the inverted GPT-2 alphabet, -1 when the
' character is outside it (a dead branch for this format — see header).
Private Function TkAlphabetByte(cp As Integer) As Integer
  If (cp >= 33) And (cp <= 126) Then
    Return cp
  End If
  If (cp >= 161) And (cp <= 172) Then
    Return cp
  End If
  If (cp >= 174) And (cp <= 255) Then
    Return cp
  End If
  If (cp >= 256) And (cp <= 288) Then
    Return cp - 256
  End If
  If (cp >= 289) And (cp <= 322) Then
    Return cp - 162
  End If
  If cp = 323 Then
    Return 173
  End If
  Return -1
End Function

' Raw bytes of token id into buf at pos; 0 ok, TK_ERR_* on failure.
Private Function TkTokenBytes(id As Long, buf As Pointer, ByRef pos As Integer, cap As Integer) As Integer
  If (id < 0) Or (id >= g_tkVocabSize) Then
    Return TK_ERR_ID
  End If
  If IsNull(g_tkInv) Then
    Return TK_ERR_ID
  End If
  Dim tok As Pointer = PtrRead(PtrAdd(g_tkInv, id * Long(8)), Pointer)
  If IsNull(tok) Then
    Return TK_ERR_ID
  End If
  Dim i As Integer = 0
  While TkByteAt(tok, i) <> 0 Do
    Dim cp As Integer = 0
    If TkNextCp(tok, ByRef i, ByRef cp) <> 0 Then
      Return TK_ERR_ALPHA
    End If
    Dim b As Integer = TkAlphabetByte(cp)
    If b < 0 Then
      Return TK_ERR_ALPHA
    End If
    If (pos + 1) > cap Then
      Return TK_ERR_BUF
    End If
    buf(pos) = Byte(b)
    pos = pos + 1
  End While
  Return TK_OK
End Function

' =============================================================================
' incremental detokenizer
' =============================================================================

Private Function TkPutByte(b As Integer, buf As Pointer, ByRef pos As Integer, cap As Integer) As Integer
  If (pos + 1) > cap Then
    Return -1
  End If
  buf(pos) = Byte(b)
  pos = pos + 1
  Return 0
End Function

Private Function TkPutFFFD(buf As Pointer, ByRef pos As Integer, cap As Integer) As Integer
  If (pos + 3) > cap Then
    Return -1
  End If
  buf(pos) = 239
  buf(pos + 1) = 191
  buf(pos + 2) = 189
  pos = pos + 3
  Return 0
End Function

' Pass one raw byte through the incremental decoder; append complete
' characters to buf. An invalid continuation flushes the held subpart as a
' single U+FFFD and reclassifies the byte once (pass 2).
Private Function TkFeedByte(b As Integer, buf As Pointer, ByRef pos As Integer, cap As Integer) As Integer
  Dim pass As Integer = 0
  While pass < 2 Do
    pass = pass + 1
    If g_dtPendN = 0 Then
      If b < 128 Then
        If TkPutByte(b, buf, ByRef pos, cap) <> 0 Then
          Return TK_ERR_BUF
        End If
        Return TK_OK
      End If
      If (b >= 194) And (b <= 223) Then
        g_dtPend(0) = Byte(b)
        g_dtPendN = 1
        g_dtNeed = 2
        g_dtLo = 128
        g_dtHi = 191
        Return TK_OK
      End If
      If (b >= 224) And (b <= 239) Then
        g_dtPend(0) = Byte(b)
        g_dtPendN = 1
        g_dtNeed = 3
        If b = 224 Then
          g_dtLo = 160
          g_dtHi = 191
        Else
          If b = 237 Then
            g_dtLo = 128
            g_dtHi = 159
          Else
            g_dtLo = 128
            g_dtHi = 191
          End If
        End If
        Return TK_OK
      End If
      If (b >= 240) And (b <= 244) Then
        g_dtPend(0) = Byte(b)
        g_dtPendN = 1
        g_dtNeed = 4
        If b = 240 Then
          g_dtLo = 144
          g_dtHi = 191
        Else
          If b = 244 Then
            g_dtLo = 128
            g_dtHi = 143
          Else
            g_dtLo = 128
            g_dtHi = 191
          End If
        End If
        Return TK_OK
      End If
      ' Stray continuation (128..191), overlong lead (192..193) or
      ' out-of-range (245..255): one U+FFFD.
      If TkPutFFFD(buf, ByRef pos, cap) <> 0 Then
        Return TK_ERR_BUF
      End If
      Return TK_OK
    End If
    ' Holding an incomplete sequence: is b its next valid byte?
    If (b >= g_dtLo) And (b <= g_dtHi) Then
      g_dtPend(g_dtPendN) = Byte(b)
      g_dtPendN = g_dtPendN + 1
      If g_dtPendN = g_dtNeed Then
        Dim k As Integer = 0
        While k < g_dtNeed Do
          If TkPutByte(Long(g_dtPend(k)) And 255, buf, ByRef pos, cap) <> 0 Then
            Return TK_ERR_BUF
          End If
          k = k + 1
        End While
        g_dtPendN = 0
        g_dtNeed = 0
      Else
        g_dtLo = 128
        g_dtHi = 191
      End If
      Return TK_OK
    End If
    ' Invalid continuation: flush the held subpart as one U+FFFD and
    ' reclassify b from scratch (pass 2).
    If TkPutFFFD(buf, ByRef pos, cap) <> 0 Then
      Return TK_ERR_BUF
    End If
    g_dtPendN = 0
    g_dtNeed = 0
  End While
  Return TK_OK
End Function

' Push one token id: its bytes through the incremental decoder, or the
' mark when the id is a control token with one. Appends to buf at pos.
Public Function TkDetokPush(id As Long, buf As Pointer, ByRef pos As Integer, cap As Integer) As Integer
  ' The stop ids emit no text: Python's token loop breaks before the
  ' detokenizer sees them, so the stop token never reaches the parser
  ' (the finish reason comes from the engine's DONE line).
  If TkIsStopId(id) Then
    Return TK_OK
  End If
  Dim slot As Integer = TkMarkSlot(id)
  If slot >= 0 Then
    ' A split character before the mark is cut there (one U+FFFD).
    If g_dtPendN > 0 Then
      If TkPutFFFD(buf, ByRef pos, cap) <> 0 Then
        Return TK_ERR_BUF
      End If
      g_dtPendN = 0
      g_dtNeed = 0
    End If
    Dim mi As Integer = 0
    While mi < 4 Do
      If TkPutByte(Long(g_tkMarkTab(slot * 4 + mi)) And 255, buf, ByRef pos, cap) <> 0 Then
        Return TK_ERR_BUF
      End If
      mi = mi + 1
    End While
    Return TK_OK
  End If
  Dim tbuf(2048) As Byte
  Dim tn As Integer = 0
  Dim rc As Integer = TkTokenBytes(id, AddressOf(tbuf(0)), ByRef tn, 2048)
  If rc <> 0 Then
    Return rc
  End If
  Dim i As Integer = 0
  While i < tn Do
    Dim b As Integer = Long(tbuf(i)) And 255
    If TkFeedByte(b, buf, ByRef pos, cap) <> 0 Then
      Return TK_ERR_BUF
    End If
    i = i + 1
  End While
  Return TK_OK
End Function

' End of stream: a held incomplete sequence flushes as one U+FFFD.
Public Function TkDetokFinal(buf As Pointer, ByRef pos As Integer, cap As Integer) As Integer
  If g_dtPendN > 0 Then
    If TkPutFFFD(buf, ByRef pos, cap) <> 0 Then
      Return TK_ERR_BUF
    End If
    g_dtPendN = 0
    g_dtNeed = 0
  End If
  Return TK_OK
End Function

' Batch decode: ids is a pointer to an array of i64 token ids.
Public Function TkDecodeIds(ids As Pointer, count As Long, buf As Pointer, ByRef pos As Integer, cap As Integer) As Integer
  Dim i As Long = 0
  While i < count Do
    Dim id As Long = PtrRead(PtrAdd(ids, i * Long(8)), Long)
    Dim rc As Integer = TkDetokPush(id, buf, ByRef pos, cap)
    If rc <> 0 Then
      Return rc
    End If
    i = i + 1
  End While
  Return TkDetokFinal(buf, ByRef pos, cap)
End Function