' verbose-basalt pack reader test suite (P0.4 M1).
'
' Builds a synthetic BASALTMF pack in /tmp and drives src/pack.vb against
' it (hermetic, no model file needed), plus a guarded smoke test against the
' real 32 GiB pack when it is present (only the 64 KiB header is read).

Include "pack.vb"
Include "../../verbose-lang/tests/harness.vb"

Private Static g_packPath As Pointer = "/tmp/vb_pack_test.basalt"
Private Static g_realPack As Pointer = "/home/thetrung/Documents/Forks/basalt/models/Qwen4-35B-A3B-NVFP4.basalt"

' --- pack-building helpers (little-endian writers) ---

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

' Write a name NUL-padded to exactly 64 bytes at buf[pos].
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

' Build a three-section synthetic pack. Sections sit at compact offsets (the
' reader is offset-agnostic; real packs align sections to 2 MiB for
' mmap/O_DIRECT, which this test does not need).
'   alpha: offset 512,  size 5   ("hello")
'   beta:  offset 1024, size 3   ("bye")
'   gamma: offset 2048, size 200 (200 x 'Z') — size 200 = 0xC8 has a byte
'          >= 128, so this exercises the unsigned-byte mask in PkU64
'          (VerBose Byte is i8 and would otherwise read 200 as -56).
Private Sub TBuildPack(path As Pointer)
  Dim fp As Pointer = Fopen(path, "wb")
  ' header (64 B): magic, version=2, n_sections=3, file_bytes=2248, reserved
  Dim hdr(64) As Byte
  hdr(0) = 66
  hdr(1) = 65
  hdr(2) = 83
  hdr(3) = 65
  hdr(4) = 76
  hdr(5) = 84
  hdr(6) = 77
  hdr(7) = 70
  TPutU32(AddressOf(hdr(0)), 8, 2)                          ' version
  TPutU32(AddressOf(hdr(0)), 12, 3)                         ' n_sections
  TPutU64(AddressOf(hdr(0)), 16, 2248)                      ' file_bytes
  TWriteAt(fp, 0, AddressOf(hdr(0)), 64)
  ' entry 0 at 64: name[64], offset u64, size u64, sha256[32], reserved[16]
  Dim e0(128) As Byte
  TPutName(AddressOf(e0(0)), 0, "alpha")
  TPutU64(AddressOf(e0(0)), 64, 512)
  TPutU64(AddressOf(e0(0)), 72, 5)
  TWriteAt(fp, 64, AddressOf(e0(0)), 128)
  ' entry 1 at 192
  Dim e1(128) As Byte
  TPutName(AddressOf(e1(0)), 0, "beta")
  TPutU64(AddressOf(e1(0)), 64, 1024)
  TPutU64(AddressOf(e1(0)), 72, 3)
  TWriteAt(fp, 192, AddressOf(e1(0)), 128)
  ' entry 2 at 320
  Dim e2(128) As Byte
  TPutName(AddressOf(e2(0)), 0, "gamma")
  TPutU64(AddressOf(e2(0)), 64, 2048)
  TPutU64(AddressOf(e2(0)), 72, 200)
  TWriteAt(fp, 320, AddressOf(e2(0)), 128)
  ' section data
  TWriteAt(fp, 512, "hello", 5)
  TWriteAt(fp, 1024, "bye", 3)
  Dim z(200) As Byte
  Dim zi As Integer = 0
  While zi < 200 Do
    z(zi) = 90
    zi = zi + 1
  End While
  TWriteAt(fp, 2048, AddressOf(z(0)), 200)
  fclose(fp)
End Sub

' =============================================================================

Test "pack: synthetic pack opens, lists sections, reads them back"
  TBuildPack(g_packPath)
  Assert IoFileExists(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Assert PkSectionCount() = 3
  Assert PkFileBytes() = Long(2248)
  Assert StrEq(PkSectionName(0), "alpha")
  Assert StrEq(PkSectionName(1), "beta")
  Assert StrEq(PkSectionName(2), "gamma")
  Assert PkSectionOffset(0) = Long(512)
  Assert PkSectionSize(0) = Long(5)
  Assert PkSectionOffset(1) = Long(1024)
  Assert PkSectionSize(1) = Long(3)
  ' gamma: size 200 (0xC8) — a byte >= 128 must round-trip, not read as -56
  Assert PkSectionOffset(2) = Long(2048)
  Assert PkSectionSize(2) = Long(200)
  PkClose()
End Test

Test "pack: PkFindSection locates by name, -1 when absent"
  TBuildPack(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Assert PkFindSection("alpha") = 0
  Assert PkFindSection("beta") = 1
  Assert PkFindSection("gamma") = 2
  Assert PkFindSection("delta") = -1
  Assert PkFindSection("") = -1
  PkClose()
End Test

Test "pack: PkReadSection returns exact bytes"
  TBuildPack(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Dim buf(64) As Byte
  Dim n As Long = 0
  Assert PkReadSection(0, AddressOf(buf(0)), 64, ByRef n) = PK_OK
  Assert n = Long(5)
  Assert StrEq(AddressOf(buf(0)), "hello")
  ' zero the buffer: fread does not NUL-terminate, and it still holds "hello"
  Dim z As Integer = 0
  While z < 64 Do
    buf(z) = 0
    z = z + 1
  End While
  n = 0
  Assert PkReadSection(1, AddressOf(buf(0)), 64, ByRef n) = PK_OK
  Assert n = Long(3)
  Assert StrEq(AddressOf(buf(0)), "bye")
  PkClose()
End Test

Test "pack: read guards (bad index, undersized buffer)"
  TBuildPack(g_packPath)
  Assert PkOpen(g_packPath) = PK_OK
  Dim buf(2) As Byte
  Dim n As Long = 0
  ' undersized buffer for a 5-byte section
  Assert PkReadSection(0, AddressOf(buf(0)), 2, ByRef n) = PK_ERR_BUF
  ' out-of-range index
  Assert PkReadSection(99, AddressOf(buf(0)), 64, ByRef n) = PK_ERR_NOTFOUND
  PkClose()
End Test

Test "pack: rejects wrong magic / version / missing file"
  TBuildPack(g_packPath)
  ' wrong magic: flip the first byte
  Dim fp As Pointer = Fopen(g_packPath, "r+b")
  Dim b(2) As Byte
  b(0) = 67                                ' was 66 ('B')
  fseek(fp, 0, 0)
  fwrite(AddressOf(b(0)), 1, 1, fp)
  fclose(fp)
  Assert PkOpen(g_packPath) = PK_ERR_MAGIC
  ' restore magic, then break the version (u32 at offset 8 -> 3)
  fp = Fopen(g_packPath, "r+b")
  b(0) = 66
  b(1) = 0
  fseek(fp, 0, 0)
  fwrite(AddressOf(b(0)), 1, 1, fp)
  b(0) = 3
  b(1) = 0
  fseek(fp, 8, 0)
  fwrite(AddressOf(b(0)), 1, 2, fp)
  fclose(fp)
  Assert PkOpen(g_packPath) = PK_ERR_VERSION
  ' missing file
  Assert PkOpen("/tmp/vb_pack_does_not_exist.basalt") = PK_ERR_OPEN
  PkClose()
End Test

Test "pack: real BASALTMF pack (skipped when the model file is absent)"
  If Not IoFileExists(g_realPack) Then
    ' no model on this machine — nothing to check
    Assert 1 = 1
    Return
  End If
  Assert PkOpen(g_realPack) = PK_OK
  Assert PkSectionCount() > 10
  ' the meta section is always present
  Assert PkFindSection("meta") >= 0
  ' and the tokenizer sections of the Qwen4 pack
  Dim tj As Integer = PkFindSection("tokenizer/tokenizer.json")
  If tj >= 0 Then
    Assert PkSectionSize(tj) > 0
    Dim buf(2048) As Byte
    Dim n As Long = 0
    Assert PkReadSection(tj, AddressOf(buf(0)), 2048, ByRef n) = PK_OK
    Assert n > 0
    ' tokenizer.json carries the pretokenizer name
    Assert Not IsNull(strstr(AddressOf(buf(0)), "qwen"))
  End If
  PkClose()
End Test