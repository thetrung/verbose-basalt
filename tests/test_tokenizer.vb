' verbose-basalt tokenizer test suite (P0.4 M2).
'
' Drives src/tokenizer.vb against a synthetic mini-pack (hermetic) plus a
' guarded smoke test against the real Qwen4 pack when present.
'
' Synthetic vocab (byte-alphabet probes):
'   t h e l o          -> ASCII 116 104 101 108 111
'   a-umlaut family:  U+00E6 -> byte 230 (E6), U+00BC -> 188 (BC),
'                     U+00A2 -> 162 (A2): the three together are the
'                     3-byte UTF-8 of 漢 split across tokens.
'   U+0122 -> byte 128: a stray continuation (invalid UTF-8) -> U+FFFD.

Include "tokenizer.vb"
Include "../../verbose-lang/tests/harness.vb"

Private Static g_packPath As Pointer = "/tmp/vb_tok_test.basalt"
Private Static g_realPack As Pointer = "/home/thetrung/Documents/Forks/basalt/models/Qwen4-35B-A3B-NVFP4.basalt"

' Raw UTF-8 characters in the literal: VerBose string escapes have no \u
' form (it would eat the backslash), and std/json accepts raw UTF-8.
' æ U+00E6 -> byte 230, ¼ U+00BC -> 188, ¢ U+00A2 -> 162,
' Ģ U+0122 -> byte 128 (stray continuation).
Private Static g_vjJson As Pointer = "{\"t\": 0, \"h\": 1, \"e\": 2, \"l\": 3, \"o\": 4, \"<think>\": 5, \"</think>\": 6, \"<tool_call>\": 7, \"</tool_call>\": 8, \"<|im_end|>\": 9, \"<|endoftext|>\": 10, \"æ\": 11, \"¼\": 12, \"¢\": 13, \"Ģ\": 14}"
Private Static g_tjJson As Pointer = "{\"model\": \"gpt2\", \"pre\": \"qwen4\", \"vocab_size\": 15}"

' --- pack-building helpers (same shape as test_pack.vb) ---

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
  fseek(fp, offset, 0)
  fwrite(data, 1, n, fp)
End Sub

' Build the synthetic pack: vocab.json at 512, tokenizer.json at 1024.
Private Sub TBuildPack(path As Pointer)
  Dim fp As Pointer = Fopen(path, "wb")
  Dim vjLen As Long = Long(StrLen(g_vjJson))
  Dim tjLen As Long = Long(StrLen(g_tjJson))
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
  TWriteAt(fp, 512, g_vjJson, vjLen)
  TWriteAt(fp, 1024, g_tjJson, tjLen)
  fclose(fp)
End Sub

' --- detok output helpers ---

Private Static g_tout(256) As Byte
Private Static g_tpos As Integer = 0

Private Sub TResetOut()
  g_tpos = 0
  TkDetokReset()
End Sub

' Push ids and assert the emitted byte sequence.
Private Sub TPushIds(ids() As Long, count As Integer)
  g_tpos = 0
  Dim i As Integer = 0
  While i < count Do
    TkDetokPush(ids(i), AddressOf(g_tout(0)), ByRef g_tpos, 256)
    i = i + 1
  End While
End Sub

' =============================================================================

Test "tokenizer: synthetic load resolves vocab, control and stop ids"
  TBuildPack(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Assert TkLoadFromPack() = TK_OK
  Assert TkVocabSize() = Long(15)
  Assert StrEq(TkTokenText(0), "t")
  Assert StrEq(TkTokenText(4), "o")
  ' control slots: think/think-close/call-open/call-close/im_end/endoftext
  Assert TkControlId(0) = 5
  Assert TkControlId(1) = 6
  Assert TkControlId(2) = 7
  Assert TkControlId(3) = 8
  Assert TkControlId(4) = 9
  Assert TkControlId(5) = 10
  Assert TkControlId(6) = -1
  ' stops: im_end + endoftext are stop ids, ordinary tokens are not
  Assert TkIsStopId(9)
  Assert TkIsStopId(10)
  Assert Not TkIsStopId(0)
  Assert Not TkIsStopId(5)
  ' marks: slots 0-3, stop ids carry none
  Assert TkMarkSlot(5) = 0
  Assert TkMarkSlot(6) = 1
  Assert TkMarkSlot(7) = 2
  Assert TkMarkSlot(8) = 3
  Assert TkMarkSlot(9) = -1
  TkUnload()
  PkClose()
End Test

Test "tokenizer: detok streams ASCII and holds split multi-byte characters"
  TBuildPack(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Assert TkLoadFromPack() = TK_OK
  ' "hello" = h e l l o
  Dim ids1(5) As Long
  ids1(0) = 1
  ids1(1) = 2
  ids1(2) = 3
  ids1(3) = 3
  ids1(4) = 4
  TPushIds(ids1, 5)
  Assert g_tpos = 5
  Assert (Long(g_tout(0)) And 255) = 104
  Assert (Long(g_tout(1)) And 255) = 101
  Assert (Long(g_tout(2)) And 255) = 108
  Assert (Long(g_tout(3)) And 255) = 108
  Assert (Long(g_tout(4)) And 255) = 111
  ' 漢 split across three tokens: E6 held, BC held, A2 completes
  TResetOut()
  TkDetokPush(11, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 0
  TkDetokPush(12, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 0
  TkDetokPush(13, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 3
  Assert (Long(g_tout(0)) And 255) = 230
  Assert (Long(g_tout(1)) And 255) = 188
  Assert (Long(g_tout(2)) And 255) = 162
  TkUnload()
  PkClose()
End Test

Test "tokenizer: invalid bytes and the final flush"
  TBuildPack(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Assert TkLoadFromPack() = TK_OK
  ' U+0122 -> byte 128: a stray continuation is one U+FFFD
  TResetOut()
  TkDetokPush(14, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 3
  Assert (Long(g_tout(0)) And 255) = 239
  Assert (Long(g_tout(1)) And 255) = 191
  Assert (Long(g_tout(2)) And 255) = 189
  ' an incomplete lead held at the end flushes as one U+FFFD
  TResetOut()
  TkDetokPush(11, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 0
  TkDetokFinal(AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 3
  Assert (Long(g_tout(0)) And 255) = 239
  TkUnload()
  PkClose()
End Test

Test "tokenizer: mark ids cut held characters and emit their mark"
  TBuildPack(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Assert TkLoadFromPack() = TK_OK
  ' held E6 + <think> mark: FFFD then F3 B0 B8 81
  TResetOut()
  TkDetokPush(11, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  TkDetokPush(5, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 7
  Assert (Long(g_tout(0)) And 255) = 239
  Assert (Long(g_tout(1)) And 255) = 191
  Assert (Long(g_tout(2)) And 255) = 189
  Assert (Long(g_tout(3)) And 255) = 243
  Assert (Long(g_tout(4)) And 255) = 176
  Assert (Long(g_tout(5)) And 255) = 184
  Assert (Long(g_tout(6)) And 255) = 129
  ' </tool_call> mark alone: F3 B0 B8 87
  TResetOut()
  TkDetokPush(8, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 4
  Assert (Long(g_tout(0)) And 255) = 243
  Assert (Long(g_tout(3)) And 255) = 135
  TkUnload()
  PkClose()
End Test

Test "tokenizer: batch decode and error guards"
  TBuildPack(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Assert TkLoadFromPack() = TK_OK
  Dim ids(3) As Long
  ids(0) = 11
  ids(1) = 12
  ids(2) = 13
  TResetOut()
  Assert TkDecodeIds(AddressOf(ids(0)), 3, AddressOf(g_tout(0)), ByRef g_tpos, 256) = TK_OK
  Assert g_tpos = 3
  Assert (Long(g_tout(0)) And 255) = 230
  ' out-of-range id is a loud error, never a crash
  TResetOut()
  Assert TkDetokPush(99, AddressOf(g_tout(0)), ByRef g_tpos, 256) = TK_ERR_ID
  Assert IsNull(TkTokenText(99))
  Assert IsNull(TkTokenText(-1))
  TkUnload()
  PkClose()
End Test

Test "tokenizer: real Qwen4 pack (skipped when the model file is absent)"
  If Not IoFileExists(g_realPack) Then
    Assert 1 = 1
    Return
  End If
  Assert PkOpen(g_realPack) = PK_OK
  Assert TkLoadFromPack() = TK_OK
  Assert TkVocabSize() = Long(248320)
  ' id 0 is "!" (byte 33)
  Assert StrEq(TkTokenText(0), "!")
  TResetOut()
  TkDetokPush(0, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 1
  Assert (Long(g_tout(0)) And 255) = 33
  ' the six control literals resolve to their known ids
  Assert TkControlId(0) = 248068
  Assert TkControlId(1) = 248069
  Assert TkControlId(2) = 248058
  Assert TkControlId(3) = 248059
  Assert TkControlId(4) = 248046
  Assert TkControlId(5) = 248044
  ' <think> emits its mark
  TResetOut()
  TkDetokPush(248068, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 4
  Assert (Long(g_tout(0)) And 255) = 243
  Assert (Long(g_tout(1)) And 255) = 176
  Assert (Long(g_tout(2)) And 255) = 184
  Assert (Long(g_tout(3)) And 255) = 129
  ' <think> is a mark id, <|im_end|> a stop id; neither is ordinary text
  Assert TkMarkSlot(248068) = 0
  Assert TkIsStopId(248046)
  Assert TkIsStopId(248044)
  ' <|im_end|> and <|endoftext|> are stop ids: they emit no text at all
  ' (Python's token loop breaks before the detokenizer, so the stop token
  ' never reaches the parser)
  TResetOut()
  TkDetokPush(248046, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 0
  TkDetokPush(248044, AddressOf(g_tout(0)), ByRef g_tpos, 256)
  Assert g_tpos = 0
  TkUnload()
  PkClose()
End Test