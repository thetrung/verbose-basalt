' verbose-basalt src/pack.vb — P0.4 M1: BASALTMF model-pack reader.
'
' Format (Forks/basalt/tools/model_file.py + include/basalt/core/model_format.hpp):
'   header (64 B):   magic "BASALTMF"[8], version u32, n_sections u32,
'                    file_bytes u64, reserved[40]
'   entry table:     starts at offset 64, 128 B per entry, at most
'                    (65536 - 64) / 128 = 508 entries, each:
'                    name[64] (NUL-padded), offset u64, size u64,
'                    sha256[32], reserved[16]
'   sections:        start at 2 MiB multiples (mmap/O_DIRECT friendly);
'                    the table lives in the first 64 KiB
'
' The reader holds ONE open pack at a time (single-slot, like the engine
' and config modules). Only the header + table are read at open; section
' bytes are read on demand (the pack itself is 32 GiB — never slurped).

Include "io.vb"
Include "strings.vb"

Public Static PK_MAX_SECTIONS As Integer = 508
Public Static PK_HEADER_BYTES As Integer = 65536
Public Static PK_VERSION As Integer = 2

Public Static PK_OK As Integer = 0
Public Static PK_ERR_OPEN As Integer = -1      ' cannot open the file
Public Static PK_ERR_MAGIC As Integer = -2     ' not a BASALTMF pack
Public Static PK_ERR_VERSION As Integer = -3   ' wrong format version
Public Static PK_ERR_TABLE As Integer = -4     ' header/table truncated or oversized
Public Static PK_ERR_NOTFOUND As Integer = -5  ' no such section / index
Public Static PK_ERR_BUF As Integer = -6       ' caller buffer too small
Public Static PK_ERR_SEEK As Integer = -7      ' seek/read failed (truncated pack)

Private Static g_pkFp As Pointer = 0
Private Static g_pkCount As Integer = 0
Private Static g_pkFileBytes As Long = 0
Private Static g_pkOffsets(508) As Long
Private Static g_pkSizes(508) As Long
Private Static g_pkNames(32512) As Byte        ' 508 x 64
Private Static g_pkHdr(65536) As Byte          ' header-region scratch (static: 64 KiB is the whole stack budget)

' Unsigned byte at buf[pos]: VerBose Byte is i8 and Pointer indexing
' sign-extends, so a raw byte >= 128 reads back negative — mask to 0..255.
Private Function PkByte(buf As Pointer, pos As Integer) As Long
  Return Long(buf(pos)) And Long(255)
End Function

' Little-endian u64 at buf[pos].
Private Function PkU64(buf As Pointer, pos As Integer) As Long
  Return PkByte(buf, pos) + PkByte(buf, pos + 1) * Long(256) + PkByte(buf, pos + 2) * Long(65536) + PkByte(buf, pos + 3) * Long(16777216) + PkByte(buf, pos + 4) * Long(4294967296) + PkByte(buf, pos + 5) * Long(1099511627776) + PkByte(buf, pos + 6) * Long(281474976710656) + PkByte(buf, pos + 7) * Long(72057594037927936)
End Function

' Little-endian u32 at buf[pos].
Private Function PkU32(buf As Pointer, pos As Integer) As Long
  Return PkByte(buf, pos) + PkByte(buf, pos + 1) * Long(256) + PkByte(buf, pos + 2) * Long(65536) + PkByte(buf, pos + 3) * Long(16777216)
End Function

' Open a pack: read the 64 KiB header region, validate magic + version,
' parse the entry table. 0 = ok, else a PK_ERR_* code.
Public Function PkOpen(path As Pointer) As Integer
  If Not IsNull(g_pkFp) Then
    fclose(g_pkFp)
    g_pkFp = 0
  End If
  g_pkCount = 0
  g_pkFileBytes = 0
  If IsNull(path) Then
    Return PK_ERR_OPEN
  End If
  Dim fp As Pointer = Fopen(path, "rb")
  If IsNull(fp) Then
    Return PK_ERR_OPEN
  End If
  Dim nread As Long = fread(AddressOf(g_pkHdr(0)), 1, 65536, fp)
  If nread < 64 Then
    fclose(fp)
    Return PK_ERR_TABLE
  End If
  ' magic "BASALTMF"
  Dim pat(8) As Integer
  pat(0) = 66
  pat(1) = 65
  pat(2) = 83
  pat(3) = 65
  pat(4) = 76
  pat(5) = 84
  pat(6) = 77
  pat(7) = 70
  Dim i As Integer = 0
  While i < 8 Do
    Dim hc As Integer = g_pkHdr(i)
    If hc <> pat(i) Then
      fclose(fp)
      Return PK_ERR_MAGIC
    End If
    i = i + 1
  End While
  ' version
  Dim version As Long = PkU32(AddressOf(g_pkHdr(0)), 8)
  If version <> Long(PK_VERSION) Then
    fclose(fp)
    Return PK_ERR_VERSION
  End If
  Dim nSec As Long = PkU32(AddressOf(g_pkHdr(0)), 12)
  g_pkFileBytes = PkU64(AddressOf(g_pkHdr(0)), 16)
  If (nSec < 0) Or (nSec > Long(PK_MAX_SECTIONS)) Then
    fclose(fp)
    Return PK_ERR_TABLE
  End If
  ' the whole table must be inside the header region
  If nread < Long(64) + nSec * 128 Then
    fclose(fp)
    Return PK_ERR_TABLE
  End If
  ' parse entries
  Dim n As Integer = Integer(nSec)
  i = 0
  While i < n Do
    Dim base As Integer = 64 + i * 128
    ' name[64], NUL-padded
    Dim nameDst As Pointer = PtrAdd(AddressOf(g_pkNames(0)), Integer(i * 64))
    Dim k As Integer = 0
    Dim nameLen As Integer = 64
    While k < 64 Do
      nameDst(k) = g_pkHdr(base + k)
      If (g_pkHdr(base + k) = 0) And (nameLen = 64) Then
        nameLen = k
      End If
      k = k + 1
    End While
    If nameLen = 64 Then
      nameLen = 63
      nameDst(63) = 0
    End If
    g_pkOffsets(i) = PkU64(AddressOf(g_pkHdr(0)), base + 64)
    g_pkSizes(i) = PkU64(AddressOf(g_pkHdr(0)), base + 72)
    i = i + 1
  End While
  g_pkCount = n
  g_pkFp = fp
  Return PK_OK
End Function

' Close the open pack (idempotent).
Public Sub PkClose()
  If Not IsNull(g_pkFp) Then
    fclose(g_pkFp)
    g_pkFp = 0
  End If
  g_pkCount = 0
End Sub

Public Function PkSectionCount() As Integer
  Return g_pkCount
End Function

Public Function PkFileBytes() As Long
  Return g_pkFileBytes
End Function

' The i-th section's name (NUL-terminated), 0 out of range.
Public Function PkSectionName(i As Integer) As Pointer
  If (i < 0) Or (i >= g_pkCount) Then
    Return 0
  End If
  Return PtrAdd(AddressOf(g_pkNames(0)), Integer(i * 64))
End Function

Public Function PkSectionOffset(i As Integer) As Long
  If (i < 0) Or (i >= g_pkCount) Then
    Return 0
  End If
  Return g_pkOffsets(i)
End Function

Public Function PkSectionSize(i As Integer) As Long
  If (i < 0) Or (i >= g_pkCount) Then
    Return 0
  End If
  Return g_pkSizes(i)
End Function

' The index of the section named name, -1 when absent.
Public Function PkFindSection(name As Pointer) As Integer
  If IsNull(name) Then
    Return -1
  End If
  Dim i As Integer = 0
  While i < g_pkCount Do
    If StrEq(PkSectionName(i), name) Then
      Return i
    End If
    i = i + 1
  End While
  Return -1
End Function

' Read section i into the caller's buffer (cap >= size required).
Public Function PkReadSection(i As Integer, buf As Pointer, cap As Long, ByRef outN As Long) As Integer
  outN = 0
  If (i < 0) Or (i >= g_pkCount) Then
    Return PK_ERR_NOTFOUND
  End If
  If IsNull(g_pkFp) Then
    Return PK_ERR_OPEN
  End If
  If IsNull(buf) Then
    Return PK_ERR_BUF
  End If
  Dim sz As Long = g_pkSizes(i)
  If cap < sz Then
    Return PK_ERR_BUF
  End If
  If sz = 0 Then
    Return PK_OK
  End If
  If fseek(g_pkFp, g_pkOffsets(i), 0) <> 0 Then
    Return PK_ERR_SEEK
  End If
  Dim n As Long = fread(buf, 1, sz, g_pkFp)
  If n <> sz Then
    Return PK_ERR_SEEK
  End If
  outN = sz
  Return PK_OK
End Function

' Read section i into a fresh arena allocation (NUL-terminated for JSON
' convenience); the pointer stays valid until the arena is reset/destroyed.
Public Function PkReadSectionArena(i As Integer, ByRef a As Arena, ByRef outPtr As Pointer, ByRef outLen As Long) As Integer
  outPtr = 0
  outLen = 0
  If (i < 0) Or (i >= g_pkCount) Then
    Return PK_ERR_NOTFOUND
  End If
  Dim sz As Long = g_pkSizes(i)
  If sz > Long(2000000000) Then
    Return PK_ERR_BUF
  End If
  Dim p As Pointer = ArenaAllocBytes(ByRef a, sz + 1)
  If IsNull(p) Then
    Return PK_ERR_BUF
  End If
  Dim n As Long = 0
  Dim rc As Integer = PkReadSection(i, p, sz, ByRef n)
  If rc <> PK_OK Then
    Return rc
  End If
  p(sz) = 0
  outPtr = p
  outLen = sz
  Return PK_OK
End Function