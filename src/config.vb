' verbose-basalt src/config.vb — P0.3: basalt_config.json (v2) parsing,
' engine argv building, and engine-flag validation through the binary's
' own --list-flags.
'
' Ported from Forks/basalt/serve/config.py (CONFIG_VERSION = 2):
'
'   {"version": 2, "server": {...}, "engine": {...}, "models": [{...}]}
'
' - Top-level keys are limited to version/server/engine/models.
' - A missing "version" means 2; a newer file is refused; an older one
'   (or one carrying the v1 "v" marker, or no "models") demands the
'   migration tool.
' - "server" holds shared server options. The P0.3 known set is port and
'   host (the set grows with P0.5/P0.6; unknown keys are errors).
' - "engine" holds settings shared by every model: engine-flag keys
'   become engine words. Model/entry options are refused here in P0.3 —
'   set them in the model entry (Python allows them shared; a later
'   milestone may relax this).
' - Each "models[i]" needs "model" (a file; relative paths resolve
'   against the config file's directory, a leading ~ expands to $HOME).
'   "alias" stays server-side. Model options wired in P0.3: gpu,
'   gpu-mode, gpu-share (forwarded as engine words), max-running,
'   kv-pool (false -> "--kv-pool off"). Other MODEL_OPTIONS keys are
'   stored as flat server-option words (CfgServerOption*) for
'   P0.5/P0.6 to consume; entry keys win over "engine"'s for the same
'   flag (a shared word whose key the entry also sets is dropped).
' - engine_words mapping (config.py engine_words): key normalization is
'   strip / lowercase / "_" -> "-" / one leading "--" removed; true ->
'   bare switch, false -> nothing; string or number -> [flag, value].
'   Floats format with 6 decimals (Python's repr differs; numeric flags
'   re-parse to the same value).
' - "api-key*" keys anywhere are refused: keys are a command-line
'   concern (config.py: "api-key can't be set in a config file").
'
' Flag validation: CfgEngineFlags runs the engine binary's own
' --list-flags (one flag per line, touches no GPU), splits stdout on
' whitespace, and keeps "--" words. CfgValidateModel then refuses any
' config-derived engine word the binary does not list. A binary that
' cannot run (missing, not executable, or silent for 30 s) skips
' validation — Python parity: engine_flags_of returns None. A binary
' that runs but lists nothing is an error ("rebuild the engine").
'
' Message wording follows config.py where it matters, with single
' quotes instead of Python repr's double quotes.

Include "json.vb"
Include "io.vb"
Include "strings.vb"
Include "process.vb"
Include "env.vb"

Public Static CFG_VERSION As Integer = 2

' CfgLoad result codes
Public Static CFG_OK As Integer = 0
Public Static CFG_ERR_READ As Integer = -1    ' cannot open/read the file
Public Static CFG_ERR_JSON As Integer = -2    ' not valid JSON / wrong root
Public Static CFG_ERR_SHAPE As Integer = -3   ' wrong shape or unknown key
Public Static CFG_ERR_VALUE As Integer = -4   ' bad value for a known key
Public Static CFG_ERR_FLAG As Integer = -5    ' unknown engine flag

' CfgEngineFlags result codes
Public Static CFG_FLAGS_OK As Integer = 0
Public Static CFG_FLAGS_UNRUNNABLE As Integer = 1   ' skip validation
Public Static CFG_FLAGS_BAD As Integer = 2          ' ran, listed nothing

' --- limits ---
Private Static CFG_MAX_MODELS As Integer = 8
Private Static CFG_MAX_WORDS As Integer = 64     ' engine words per model
Private Static CFG_MAX_KEYS As Integer = 32      ' keys per section scan
Private Static CFG_MAX_FLAGS As Integer = 512    ' --list-flags words kept

' --- parsed-config state (static pools; CfgLoad resets everything) ---
Private Static g_cfgErr(512) As Byte
Private Static g_cfgPort As Integer = 8080
Private Static g_cfgHostPtr As Pointer = 0
Private Static g_cfgHostPool(128) As Byte
Private Static g_cfgModelCount As Integer = 0

Private Static g_cfgPathPool(8192) As Byte       ' CFG_MAX_MODELS x 1024
Private Static g_cfgAliasPool(1024) As Byte      ' CFG_MAX_MODELS x 128
Private Static g_cfgWords(512) As Pointer        ' CFG_MAX_MODELS x CFG_MAX_WORDS
Private Static g_cfgWordCnt(8) As Integer
Private Static g_cfgWordPool(32768) As Byte      ' engine-word strings
Private Static g_strCursor As Integer = 0

' shared "engine" section keys (phase 1: name + value node id)
Private Static g_shNames(2048) As Byte           ' CFG_MAX_KEYS x 64
Private Static g_shValIds(32) As Integer
Private Static g_shCount As Integer = 0

' current model entry's engine-word keys (phase 1 names, phase 2 words)
Private Static g_entNames(2048) As Byte          ' CFG_MAX_KEYS x 64
Private Static g_entValIds(32) As Integer
Private Static g_entCount As Integer = 0

' current model's option memory (value node ids; -1 = absent)
Private Static g_mGpuValId(3) As Integer
Private Static g_mMaxRunningId As Integer = -1
Private Static g_mKvPoolId As Integer = -1
Private Static g_mKvPoolSet As Integer = 0
Private Static g_mModelSeen As Integer = 0

' server-option words (MODEL_OPTIONS not wired into argv in P0.3)
Private Static g_srvWords(64) As Pointer
Private Static g_srvWordCnt As Integer = 0
Private Static g_srvPool(4096) As Byte
Private Static g_srvCursor As Integer = 0

' the model entry's sampling defaults (P0.6), one slot per key in the
' merge order: 0 temperature, 1 top-p, 2 top-k, 3 min-p, 4 presence-
' penalty, 5 frequency-penalty, 6 repetition-penalty, 7 penalty-last-n,
' 8 seed. set[i] = 1 when the entry sets the key; val[i] the number (the
' int keys hold whole numbers). main.vb pushes these into chat.vb.
Private Static g_sampSet(9) As Integer
Private Static g_sampVal(9) As Double

' scratch
Private Static g_joinBuf(256) As Byte            ' gpu list join
Private Static g_flagNameBuf(128) As Byte        ' "--" + name
Private Static g_resBuf(2048) As Byte            ' resolved model path

' --list-flags capture
Private Static g_flagBuf(65536) As Byte
Private Static g_flagCount As Integer = 0

' No raw libc FFI left in this module (the std migration): io.vb
' (IoFd*/IoPoll*), env.vb (GetEnv), process.vb (fork/dup2/execvp/_exit/
' kill), strings.vb (StrFmt{,2}/IntToStr for the CfgErr messages).

' =============================================================================
' accessors
' =============================================================================

Public Function CfgErr() As Pointer
  Return AddressOf(g_cfgErr(0))
End Function

Public Function CfgPort() As Integer
  Return g_cfgPort
End Function

' The listen host; "127.0.0.1" when the config does not set one.
Public Function CfgHost() As Pointer
  If IsNull(g_cfgHostPtr) Then
    Return "127.0.0.1"
  End If
  Return g_cfgHostPtr
End Function

Public Function CfgModelCount() As Integer
  Return g_cfgModelCount
End Function

' The resolved (absolute) model file path of model i.
Public Function CfgModelPath(i As Integer) As Pointer
  If (i < 0) Or (i >= g_cfgModelCount) Then
    Return 0
  End If
  Return PtrAdd(AddressOf(g_cfgPathPool(0)), Integer(i * 1024))
End Function

' The server-side alias of model i, 0 when unset.
Public Function CfgModelAlias(i As Integer) As Pointer
  If (i < 0) Or (i >= g_cfgModelCount) Then
    Return 0
  End If
  Dim p As Pointer = PtrAdd(AddressOf(g_cfgAliasPool(0)), Integer(i * 128))
  If p(0) = 0 Then
    Return 0
  End If
  Return p
End Function

Public Function CfgModelWordCount(i As Integer) As Integer
  If (i < 0) Or (i >= g_cfgModelCount) Then
    Return 0
  End If
  Return g_cfgWordCnt(i)
End Function

' One engine word of model i (flag or value), 0 out of range.
Public Function CfgModelWord(i As Integer, j As Integer) As Pointer
  If (i < 0) Or (i >= g_cfgModelCount) Then
    Return 0
  End If
  If (j < 0) Or (j >= g_cfgWordCnt(i)) Then
    Return 0
  End If
  Return g_cfgWords(i * CFG_MAX_WORDS + j)
End Function

' Server-option words (flat, NULL-terminated list) for MODEL_OPTIONS
' keys P0.3 does not wire into the engine argv yet.
Public Function CfgServerOptionCount() As Integer
  Return g_srvWordCnt
End Function

Public Function CfgServerOptionWord(j As Integer) As Pointer
  If (j < 0) Or (j >= g_srvWordCnt) Then
    Return 0
  End If
  Return g_srvWords(j)
End Function

' The model entry's sampling default for key k (P0.6): 1 when the entry
' sets it, else 0. k is the merge-order index (0 temperature ... 8 seed);
' out of range reads as unset.
Public Function CfgSampDefaultSet(k As Integer) As Integer
  If (k < 0) Or (k >= 9) Then
    Return 0
  End If
  Return g_sampSet(k)
End Function

' The model entry's sampling default value for key k (P0.6). Out of range
' or unset reads as 0.0.
Public Function CfgSampDefaultVal(k As Integer) As Double
  If (k < 0) Or (k >= 9) Then
    Return 0.0
  End If
  Return g_sampVal(k)
End Function

' =============================================================================
' small helpers
' =============================================================================

Private Sub CfgSetErr(msg As Pointer)
  Dim i As Integer = 0
  While i < 511 Do
    Dim c As Integer = msg(i)
    If c = 0 Then
      Break
    End If
    g_cfgErr(i) = c
    i = i + 1
  End While
  g_cfgErr(i) = 0
End Sub

' --- error formatting: std/strings {} templates, no raw snprintf ---
' Each helper builds the message with StrFmt{,2} in a small throwaway
' arena, then rides it into the fixed CfgErr buffer via CfgSetErr (the
' 511-cap + NUL parity of the old snprintf 512). Config errors are
' load-time-only and rare, so create/destroy per line beats threading an
' arena through every parse site. Variants by argument shape: F =
' string(s), I = integer(s) (IntToStr inside, in template order), IS =
' integer then string. Quirk: {} templates escape literal braces as
' {{ }} — none of these messages contains a brace.
Private Sub CfgErrFmt(fmt As Pointer, s1 As Pointer)
  Dim a As Arena = ArenaCreate(2048)
  CfgSetErr(StrFmt1(ByRef a, fmt, s1))
  ArenaDestroy(ByRef a)
End Sub

Private Sub CfgErrFmt2(fmt As Pointer, s1 As Pointer, s2 As Pointer)
  Dim a As Arena = ArenaCreate(2048)
  CfgSetErr(StrFmt2(ByRef a, fmt, s1, s2))
  ArenaDestroy(ByRef a)
End Sub

Private Sub CfgErrFmtI(fmt As Pointer, i1 As Integer)
  Dim a As Arena = ArenaCreate(2048)
  CfgSetErr(StrFmt1(ByRef a, fmt, IntToStr(ByRef a, i1)))
  ArenaDestroy(ByRef a)
End Sub

Private Sub CfgErrFmtI2(fmt As Pointer, i1 As Integer, i2 As Integer)
  Dim a As Arena = ArenaCreate(2048)
  Dim t1 As Pointer = IntToStr(ByRef a, i1)
  Dim t2 As Pointer = IntToStr(ByRef a, i2)
  CfgSetErr(StrFmt2(ByRef a, fmt, t1, t2))
  ArenaDestroy(ByRef a)
End Sub

Private Sub CfgErrFmtIS(fmt As Pointer, i1 As Integer, s1 As Pointer)
  Dim a As Arena = ArenaCreate(2048)
  Dim t1 As Pointer = IntToStr(ByRef a, i1)
  CfgSetErr(StrFmt2(ByRef a, fmt, t1, s1))
  ArenaDestroy(ByRef a)
End Sub

' Normalize a config key the way config.py config_name does: strip,
' lowercase, "_" -> "-", one leading "--" removed. NUL-terminated in
' outBuf; returns the length.
Private Function CfgNormKey(src As Pointer, outBuf() As Byte) As Integer
  Dim i As Integer = 0
  Dim c As Integer = src(0)
  While (c = 32) Or (c = 9) Or (c = 13) Or (c = 10) Do
    i = i + 1
    c = src(i)
    If c = 0 Then
      Break
    End If
  End While
  Dim j As Integer = i
  While src(j) <> 0 Do
    j = j + 1
  End While
  Dim endPos As Integer = j - 1
  While endPos >= i Do
    Dim tc As Integer = src(endPos)
    If (tc = 32) Or (tc = 9) Or (tc = 13) Or (tc = 10) Then
      endPos = endPos - 1
    Else
      Break
    End If
  End While
  Dim n As Integer = 0
  Dim k As Integer = i
  While (k <= endPos) And (n < 63) Do
    Dim ch As Integer = src(k)
    If (ch >= 65) And (ch <= 90) Then
      ch = ch + 32
    End If
    If ch = 95 Then
      ch = 45
    End If
    outBuf(n) = ch
    n = n + 1
    k = k + 1
  End While
  Dim start As Integer = 0
  If (n >= 2) And (outBuf(0) = 45) And (outBuf(1) = 45) Then
    start = 2
  End If
  Dim m As Integer = 0
  Dim k2 As Integer = start
  While k2 < n Do
    outBuf(m) = outBuf(k2)
    m = m + 1
    k2 = k2 + 1
  End While
  outBuf(m) = 0
  Return m
End Function

' Python: re.sub(r"[^a-z]", "", key.lower()).startswith("apikey")
Private Function CfgIsApiKey(key As Pointer) As Boolean
  Dim buf(32) As Byte
  Dim n As Integer = 0
  Dim i As Integer = 0
  While i < 31 Do
    Dim c As Integer = key(i)
    If c = 0 Then
      Break
    End If
    If (c >= 65) And (c <= 90) Then
      c = c + 32
    End If
    If (c >= 97) And (c <= 122) Then
      buf(n) = c
      n = n + 1
    End If
    i = i + 1
  End While
  If n < 6 Then
    Return False
  End If
  Return (buf(0) = 97) And (buf(1) = 112) And (buf(2) = 105) And (buf(3) = 107) And (buf(4) = 101) And (buf(5) = 121)
End Function

Private Static g_modelOpts(29) As Pointer
Private Static g_modelOptsInit As Integer = 0

Private Sub CfgInitModelOpts()
  If g_modelOptsInit = 0 Then
    g_modelOpts(0) = "gpu"
    g_modelOpts(1) = "gpu-mode"
    g_modelOpts(2) = "gpu-share"
    g_modelOpts(3) = "vision"
    g_modelOpts(4) = "vision-exe"
    g_modelOpts(5) = "media-cache"
    g_modelOpts(6) = "max-running"
    g_modelOpts(7) = "kv-pool"
    g_modelOpts(8) = "idle-sleep"
    g_modelOpts(9) = "idle-unload"
    g_modelOpts(10) = "min-free-vram-mib"
    g_modelOpts(11) = "fit-max-tokens"
    g_modelOpts(12) = "grammar"
    g_modelOpts(13) = "reasoning-effort"
    g_modelOpts(14) = "reasoning-budget-tokens"
    g_modelOpts(15) = "thinking-loop-tokens"
    g_modelOpts(16) = "thinking-max-codeblocks"
    g_modelOpts(17) = "answer-room"
    g_modelOpts(18) = "temperature"
    g_modelOpts(19) = "top-p"
    g_modelOpts(20) = "top-k"
    g_modelOpts(21) = "min-p"
    g_modelOpts(22) = "presence-penalty"
    g_modelOpts(23) = "frequency-penalty"
    g_modelOpts(24) = "repetition-penalty"
    g_modelOpts(25) = "penalty-last-n"
    g_modelOpts(26) = "seed"
    g_modelOpts(27) = "video-max-tokens"
    g_modelOpts(28) = "thinking-loop-block"
    g_modelOptsInit = 1
  End If
End Sub

Private Function CfgIsEntryOption(name As Pointer) As Boolean
  Return (StrEq(name, "model")) Or (StrEq(name, "alias"))
End Function

Private Function CfgIsModelOption(name As Pointer) As Boolean
  CfgInitModelOpts()
  Dim i As Integer = 0
  While i < 29 Do
    If StrEq(name, g_modelOpts(i)) Then
      Return True
    End If
    i = i + 1
  End While
  Return False
End Function

' The P0.3 known server-option set (grows with P0.5/P0.6).
Private Function CfgIsServerOption(name As Pointer) As Boolean
  Return (StrEq(name, "port")) Or (StrEq(name, "host"))
End Function

' Text for a scalar config value: strings verbatim, integers decimal,
' floats with 6 decimals. 0 for bool/array/object. The Arena MUST be
' ByRef (allocating through a copy would desync the allocator).
Private Function CfgScalarText(doc As JsonDoc, id As Integer, ByRef a As Arena) As Pointer
  If JsonIsString(ByRef doc, id) Then
    Return JsonAsString(ByRef doc, id, 0)
  End If
  If JsonIsInt(ByRef doc, id) Then
    Return LongToStr(ByRef a, JsonAsLong(ByRef doc, id, 0))
  End If
  If JsonIsFloat(ByRef doc, id) Then
    Return DoubleToStr(ByRef a, JsonAsDouble(ByRef doc, id, 0.0), 6)
  End If
  Return 0
End Function

' "--" + name into the flag scratch buffer; returns the pointer.
Private Function CfgMakeFlag(name As Pointer) As Pointer
  Dim p As Pointer = AddressOf(g_flagNameBuf(0))
  p(0) = 45
  p(1) = 45
  Dim i As Integer = 0
  Dim n As Integer = 0
  While n < 120 Do
    Dim c As Integer = name(i)
    If c = 0 Then
      Break
    End If
    p(2 + n) = c
    n = n + 1
    i = i + 1
  End While
  p(2 + n) = 0
  Return p
End Function

' The directory a config file's relative paths resolve against
' (config.py config_dir: where the file is named). No "/" in the path
' -> "." (equivalent to the CWD the abspath would pick up).
Private Sub CfgDirname(path As Pointer, outBuf() As Byte)
  Dim lastSlash As Integer = -1
  Dim i As Integer = 0
  While path(i) <> 0 Do
    If path(i) = 47 Then
      lastSlash = i
    End If
    i = i + 1
  End While
  Dim n As Integer = 0
  If lastSlash < 0 Then
    outBuf(0) = 46
    outBuf(1) = 0
    Return
  End If
  If lastSlash = 0 Then
    outBuf(0) = 47
    outBuf(1) = 0
    Return
  End If
  Dim endPos As Integer = lastSlash - 1
  While (endPos >= 0) And (path(endPos) = 47) Do
    endPos = endPos - 1
  End While
  i = 0
  While (i <= endPos) And (n < 1023) Do
    outBuf(n) = path(i)
    n = n + 1
    i = i + 1
  End While
  outBuf(n) = 0
End Sub

' =============================================================================
' word pools
' =============================================================================

' Copy a NUL-terminated string into the engine-word pool; 0 on overflow.
Private Function CfgDupStr(s As Pointer) As Pointer
  Dim n As Integer = StrLen(s)
  If (g_strCursor + n + 1) > 32768 Then
    Return 0
  End If
  Dim base As Pointer = AddressOf(g_cfgWordPool(0))
  Dim p As Pointer = PtrAdd(base, Integer(g_strCursor))
  Dim i As Integer = 0
  While i <= n Do
    p(i) = s(i)
    i = i + 1
  End While
  g_strCursor = g_strCursor + n + 1
  Return p
End Function

' Push one word onto model i's list; 0 ok, -1 error (message set).
Private Function CfgPushWord(i As Integer, w As Pointer) As Integer
  If g_cfgWordCnt(i) >= CFG_MAX_WORDS Then
    CfgSetErr("too many engine words for one model")
    Return -1
  End If
  Dim dup As Pointer = CfgDupStr(w)
  If IsNull(dup) Then
    CfgSetErr("engine-word pool exhausted")
    Return -1
  End If
  g_cfgWords(i * CFG_MAX_WORDS + g_cfgWordCnt(i)) = dup
  g_cfgWordCnt(i) = g_cfgWordCnt(i) + 1
  Return 0
End Function

' Push one word onto the server-option list; 0 ok, -1 error.
Private Function CfgPushSrvWord(w As Pointer) As Integer
  If g_srvWordCnt >= 64 Then
    CfgSetErr("too many server-option words")
    Return -1
  End If
  Dim n As Integer = StrLen(w)
  If (g_srvCursor + n + 1) > 4096 Then
    CfgSetErr("server-option pool exhausted")
    Return -1
  End If
  Dim base As Pointer = AddressOf(g_srvPool(0))
  Dim p As Pointer = PtrAdd(base, Integer(g_srvCursor))
  Dim i As Integer = 0
  While i <= n Do
    p(i) = w(i)
    i = i + 1
  End While
  g_srvCursor = g_srvCursor + n + 1
  g_srvWords(g_srvWordCnt) = p
  g_srvWordCnt = g_srvWordCnt + 1
  Return 0
End Function

' An array of numbers joined with commas (config.py option_words: the
' gpu/gpu-share list form). Result in g_joinBuf; 0 on overflow/bools.
Private Function CfgJoinNumbers(doc As JsonDoc, valId As Integer, ByRef a As Arena) As Pointer
  Dim n As Integer = JsonLen(ByRef doc, valId)
  If (n < 1) Or (n > 16) Then
    Return 0
  End If
  Dim pos As Integer = 0
  Dim k As Integer = 0
  While k < n Do
    Dim elemId As Integer = JsonAt(ByRef doc, valId, k)
    Dim t As Pointer = CfgScalarText(doc, elemId, ByRef a)
    If IsNull(t) Then
      Return 0
    End If
    Dim tl As Integer = StrLen(t)
    If (pos + tl) > 254 Then
      Return 0
    End If
    If k > 0 Then
      g_joinBuf(pos) = 44
      pos = pos + 1
    End If
    Dim ti As Integer = 0
    While ti < tl Do
      g_joinBuf(pos) = t(ti)
      pos = pos + 1
      ti = ti + 1
    End While
    k = k + 1
  End While
  g_joinBuf(pos) = 0
  Return AddressOf(g_joinBuf(0))
End Function

' =============================================================================
' engine/server word builders
' =============================================================================

' Append engine words for one (flag, value-node) pair to model i's list:
' bool true -> [flag], false -> []; scalar -> [flag, text]. 0 ok, -1 error.
Private Function CfgAppendEngWords(i As Integer, flag As Pointer, valId As Integer, doc As JsonDoc, ByRef a As Arena) As Integer
  If JsonIsBool(ByRef doc, valId) Then
    If JsonAsBool(ByRef doc, valId, False) Then
      Return CfgPushWord(i, flag)
    End If
    Return 0
  End If
  Dim txt As Pointer = CfgScalarText(doc, valId, ByRef a)
  If IsNull(txt) Then
    CfgSetErr("expected a string or number, or true/false for a switch")
    Return -1
  End If
  Dim rc As Integer = CfgPushWord(i, flag)
  If rc <> 0 Then
    Return -1
  End If
  rc = CfgPushWord(i, txt)
  Return rc
End Function

' Append a wired model-option value to model i's list: scalars ->
' [flag, text]; arrays -> [flag, comma-joined]; bool true -> [flag].
Private Function CfgAppendOptWords(i As Integer, flag As Pointer, valId As Integer, doc As JsonDoc, ByRef a As Arena) As Integer
  If JsonIsBool(ByRef doc, valId) Then
    If JsonAsBool(ByRef doc, valId, False) Then
      Return CfgPushWord(i, flag)
    End If
    Return 0
  End If
  If JsonIsArray(ByRef doc, valId) Then
    Dim joined As Pointer = CfgJoinNumbers(doc, valId, ByRef a)
    If IsNull(joined) Then
      CfgSetErr("expected a number, a list of numbers or a string")
      Return -1
    End If
    Dim rc As Integer = CfgPushWord(i, flag)
    If rc <> 0 Then
      Return -1
    End If
    Return CfgPushWord(i, joined)
  End If
  Return CfgAppendEngWords(i, flag, valId, doc, ByRef a)
End Function

' The sampling-default slot of a model-entry key (P0.6): 0 temperature,
' 1 top-p, 2 top-k, 3 min-p, 4 presence-penalty, 5 frequency-penalty,
' 6 repetition-penalty, 7 penalty-last-n, 8 seed; -1 when the key is not
' a sampling key.
Private Function CfgSampKeyIndex(name As Pointer) As Integer
  If StrEq(name, "temperature") Then
    Return 0
  Else
    If StrEq(name, "top-p") Then
      Return 1
    Else
      If StrEq(name, "top-k") Then
        Return 2
      Else
        If StrEq(name, "min-p") Then
          Return 3
        Else
          If StrEq(name, "presence-penalty") Then
            Return 4
          Else
            If StrEq(name, "frequency-penalty") Then
              Return 5
            Else
              If StrEq(name, "repetition-penalty") Then
                Return 6
              Else
                If StrEq(name, "penalty-last-n") Then
                  Return 7
                Else
                  If StrEq(name, "seed") Then
                    Return 8
                  End If
                End If
              End If
            End If
          End If
        End If
      End If
    End If
  End If
  Return -1
End Function

' Record one sampling default (P0.6) from the model entry's JSON value.
' Only numbers are stored (a bool/array is left to CfgAppendSrvWords,
' which refuses a list); an int key keeps its whole number as a double.
' Quirk: no range check here — python's SAMPLING_KEYS would refuse an
' out-of-range value at load, vb sends what the entry gives.
Private Sub CfgStoreSampDefault(k As Integer, valId As Integer, doc As JsonDoc)
  If JsonIsInt(ByRef doc, valId) Then
    g_sampSet(k) = 1
    g_sampVal(k) = Double(JsonAsLong(ByRef doc, valId, 0))
  Else
    If JsonIsFloat(ByRef doc, valId) Then
      g_sampSet(k) = 1
      g_sampVal(k) = JsonAsDouble(ByRef doc, valId, 0.0)
    End If
  End If
End Sub

' Append a server-option word pair (MODEL_OPTIONS not wired into argv):
' bool true -> [flag], false -> []; scalar -> [flag, text].
Private Function CfgAppendSrvWords(flag As Pointer, valId As Integer, doc As JsonDoc, ByRef a As Arena) As Integer
  If JsonIsBool(ByRef doc, valId) Then
    If JsonAsBool(ByRef doc, valId, False) Then
      Return CfgPushSrvWord(flag)
    End If
    Return 0
  End If
  If JsonIsArray(ByRef doc, valId) Then
    CfgSetErr("one value, not a list")
    Return -1
  End If
  Dim txt As Pointer = CfgScalarText(doc, valId, ByRef a)
  If IsNull(txt) Then
    CfgSetErr("expected a string or number, not a switch value")
    Return -1
  End If
  Dim rc As Integer = CfgPushSrvWord(flag)
  If rc <> 0 Then
    Return -1
  End If
  rc = CfgPushSrvWord(txt)
  Return rc
End Function

' =============================================================================
' CfgLoad
' =============================================================================

Public Function CfgLoad(path As Pointer) As Integer
  ' --- reset state ---
  Dim i As Integer = 0
  While i < 512 Do
    g_cfgErr(i) = 0
    i = i + 1
  End While
  g_cfgPort = 8080
  g_cfgHostPtr = 0
  g_cfgModelCount = 0
  g_strCursor = 0
  g_srvWordCnt = 0
  g_srvCursor = 0
  g_shCount = 0
  g_entCount = 0
  i = 0
  While i < 8 Do
    g_cfgWordCnt(i) = 0
    i = i + 1
  End While
  i = 0
  While i < 9 Do
    g_sampSet(i) = 0
    g_sampVal(i) = 0.0
    i = i + 1
  End While

  If IsNull(path) Then
    CfgSetErr("config path is null")
    Return CFG_ERR_READ
  End If
  If StrLen(path) > 1000 Then
    CfgSetErr("config path too long")
    Return CFG_ERR_READ
  End If
  Dim fsz As Long = IoFileSize(path)
  If fsz <= 0 Then
    CfgErrFmt("cannot read config file: {}", path)
    Return CFG_ERR_READ
  End If
  If fsz > 2097152 Then
    CfgSetErr("config file too large (> 2 MiB)")
    Return CFG_ERR_READ
  End If

  Dim a As Arena = ArenaCreate(fsz * 48 + 262144)
  Dim bufRes As IoBuf = IoReadFile(ByRef a, path)
  If Not bufRes.ok Then
    CfgErrFmt("cannot read config file: {}", path)
    ArenaDestroy(ByRef a)
    Return CFG_ERR_READ
  End If

  Dim rc As Integer = CfgParseDoc(path, ByRef a, bufRes.data)
  ArenaDestroy(ByRef a)
  Return rc
End Function

' The actual document walk (needs the arena + raw file text).
Private Function CfgParseDoc(path As Pointer, ByRef a As Arena, src As Pointer) As Integer
  Dim doc As JsonDoc = JsonParse(ByRef a, src)
  If Not doc.ok Then
    CfgSetErr("not valid JSON")
    Return CFG_ERR_JSON
  End If
  If Not JsonIsObject(ByRef doc, doc.root) Then
    CfgSetErr("config root must be an object: version/server/engine/models")
    Return CFG_ERR_JSON
  End If

  ' --- version ---
  Dim verId As Integer = JsonGet(ByRef doc, doc.root, "version")
  Dim version As Integer = CFG_VERSION
  If verId >= 0 Then
    If Not JsonIsInt(ByRef doc, verId) Then
      CfgSetErr("'version' must be a whole number")
      Return CFG_ERR_SHAPE
    End If
    version = JsonAsInt(ByRef doc, verId, CFG_VERSION)
  End If
  If version > CFG_VERSION Then
    CfgErrFmtI2("this is a v{} config; this server reads v{}", Integer(version), Integer(CFG_VERSION))
    Return CFG_ERR_SHAPE
  End If
  Dim mdlId As Integer = JsonGet(ByRef doc, doc.root, "models")
  Dim vMark As Integer = JsonGet(ByRef doc, doc.root, "v")
  If (version < CFG_VERSION) Or (mdlId < 0) Or (vMark >= 0) Then
    CfgErrFmtI("Basalt requires v{} config, please upgrade (migration tool)", Integer(CFG_VERSION))
    Return CFG_ERR_SHAPE
  End If

  ' --- top-level keys ---
  Dim child As Integer = JsonFirst(ByRef doc, doc.root)
  While child >= 0 Do
    Dim k As Pointer = JsonKey(ByRef doc, child)
    If CfgIsApiKey(k) Then
      CfgSetErr("api-key can't be set in a config file; pass --api-key on the command line")
      Return CFG_ERR_SHAPE
    End If
    If Not ((StrEq(k, "version")) Or (StrEq(k, "server")) Or (StrEq(k, "engine")) Or (StrEq(k, "models"))) Then
      CfgErrFmt("unexpected key '{}'", k)
      Return CFG_ERR_SHAPE
    End If
    child = JsonNext(ByRef doc, child)
  End While

  ' --- server section ---
  Dim srvId As Integer = JsonGet(ByRef doc, doc.root, "server")
  If srvId >= 0 Then
    If Not JsonIsObject(ByRef doc, srvId) Then
      CfgSetErr("'server' must be an object")
      Return CFG_ERR_SHAPE
    End If
    Dim sc As Integer = JsonFirst(ByRef doc, srvId)
    While sc >= 0 Do
      Dim k As Pointer = JsonKey(ByRef doc, sc)
      If CfgIsApiKey(k) Then
        CfgSetErr("api-key can't be set in a config file; pass --api-key on the command line")
        Return CFG_ERR_SHAPE
      End If
      Dim nbuf(64) As Byte
      CfgNormKey(k, nbuf)
      Dim nname As Pointer = AddressOf(nbuf(0))
      Dim vid As Integer = JsonGet(ByRef doc, srvId, k)
      If StrEq(nname, "engine-bin") Then
        CfgSetErr("server.engine-bin: engine-bin is set by basalt serve")
        Return CFG_ERR_SHAPE
      End If
      If CfgIsEntryOption(nname) Or CfgIsModelOption(nname) Then
        CfgErrFmt2("server.{}: a model setting, set it under 'engine' or in a model entry", nname, nname)
        Return CFG_ERR_SHAPE
      End If
      If Not CfgIsServerOption(nname) Then
        CfgErrFmt2("server.{}: not a server option (engine flags go under 'engine')", nname, nname)
        Return CFG_ERR_SHAPE
      End If
      If StrEq(nname, "port") Then
        If Not JsonIsInt(ByRef doc, vid) Then
          CfgSetErr("server.port: expected a whole number")
          Return CFG_ERR_VALUE
        End If
        Dim p As Integer = JsonAsInt(ByRef doc, vid, 0)
        If (p < 1) Or (p > 65535) Then
          CfgSetErr("server.port: port must be 1-65535")
          Return CFG_ERR_VALUE
        End If
        g_cfgPort = p
      End If
      If StrEq(nname, "host") Then
        If Not JsonIsString(ByRef doc, vid) Then
          CfgSetErr("server.host: expected a string")
          Return CFG_ERR_VALUE
        End If
        Dim hs As Pointer = JsonAsString(ByRef doc, vid, 0)
        If StrLen(hs) > 120 Then
          CfgSetErr("server.host: too long")
          Return CFG_ERR_VALUE
        End If
        Dim hp As Pointer = AddressOf(g_cfgHostPool(0))
        Dim hi As Integer = 0
        While hi <= StrLen(hs) Do
          hp(hi) = hs(hi)
          hi = hi + 1
        End While
        g_cfgHostPtr = hp
      End If
      sc = JsonNext(ByRef doc, sc)
    End While
  End If

  ' --- engine section (shared engine words) ---
  Dim engId As Integer = JsonGet(ByRef doc, doc.root, "engine")
  If engId >= 0 Then
    If Not JsonIsObject(ByRef doc, engId) Then
      CfgSetErr("'engine' must be an object")
      Return CFG_ERR_SHAPE
    End If
    Dim ec As Integer = JsonFirst(ByRef doc, engId)
    While ec >= 0 Do
      Dim k As Pointer = JsonKey(ByRef doc, ec)
      If CfgIsApiKey(k) Then
        CfgSetErr("api-key can't be set in a config file; pass --api-key on the command line")
        Return CFG_ERR_SHAPE
      End If
      Dim nbuf(64) As Byte
      CfgNormKey(k, nbuf)
      Dim nname As Pointer = AddressOf(nbuf(0))
      If CfgIsEntryOption(nname) Then
        CfgErrFmt2("engine.{}: set it in a model entry", nname, nname)
        Return CFG_ERR_SHAPE
      End If
      If CfgIsModelOption(nname) Then
        CfgErrFmt2("engine.{}: P0.3 — set model options in the model entry", nname, nname)
        Return CFG_ERR_SHAPE
      End If
      If CfgIsServerOption(nname) Then
        CfgErrFmt2("engine.{}: a server option, set it under 'server'", nname, nname)
        Return CFG_ERR_SHAPE
      End If
      If g_shCount >= CFG_MAX_KEYS Then
        CfgSetErr("too many keys in the engine section")
        Return CFG_ERR_SHAPE
      End If
      Dim nb As Pointer = PtrAdd(AddressOf(g_shNames(0)), Integer(g_shCount * 64))
      Dim ni As Integer = 0
      While ni < 64 Do
        nb(ni) = nbuf(ni)
        ni = ni + 1
      End While
      g_shValIds(g_shCount) = JsonGet(ByRef doc, engId, k)
      g_shCount = g_shCount + 1
      ec = JsonNext(ByRef doc, ec)
    End While
  End If

  ' --- models ---
  If Not JsonIsArray(ByRef doc, mdlId) Then
    CfgSetErr("'models' must be a list of at least one {model: FILE, ...}")
    Return CFG_ERR_SHAPE
  End If
  Dim mCount As Integer = JsonLen(ByRef doc, mdlId)
  If mCount < 1 Then
    CfgSetErr("'models' must be a list of at least one {model: FILE, ...}")
    Return CFG_ERR_SHAPE
  End If
  If mCount > CFG_MAX_MODELS Then
    CfgErrFmtI2("too many models ({}; P0.3 supports {})", Integer(mCount), Integer(CFG_MAX_MODELS))
    Return CFG_ERR_SHAPE
  End If

  ' the config file's directory (relative paths resolve against it)
  Dim dirBuf(1024) As Byte
  CfgDirname(path, dirBuf)

  Dim mi As Integer = 0
  While mi < mCount Do
    Dim entryId As Integer = JsonAt(ByRef doc, mdlId, mi)
    If Not JsonIsObject(ByRef doc, entryId) Then
      CfgErrFmtI("'models[{}]' must be an object", Integer(mi))
      Return CFG_ERR_SHAPE
    End If

    ' per-model reset
    g_entCount = 0
    g_mGpuValId(0) = -1
    g_mGpuValId(1) = -1
    g_mGpuValId(2) = -1
    g_mMaxRunningId = -1
    g_mKvPoolId = -1
    g_mKvPoolSet = 0
    g_mModelSeen = 0

    ' --- phase 1: scan the entry's keys ---
    Dim kc As Integer = JsonFirst(ByRef doc, entryId)
    While kc >= 0 Do
      Dim k As Pointer = JsonKey(ByRef doc, kc)
      If CfgIsApiKey(k) Then
        CfgSetErr("api-key can't be set in a config file; pass --api-key on the command line")
        Return CFG_ERR_SHAPE
      End If
      Dim nbuf(64) As Byte
      CfgNormKey(k, nbuf)
      Dim nname As Pointer = AddressOf(nbuf(0))
      Dim vid As Integer = JsonGet(ByRef doc, entryId, k)

      If StrEq(nname, "model") Then
        If Not JsonIsString(ByRef doc, vid) Then
          CfgErrFmtI("'models[{}]': 'model' names the model file", Integer(mi))
          Return CFG_ERR_VALUE
        End If
        Dim mraw As Pointer = JsonAsString(ByRef doc, vid, 0)
        If StrLen(mraw) = 0 Then
          CfgErrFmtI("'models[{}]': 'model' names the model file", Integer(mi))
          Return CFG_ERR_VALUE
        End If
        ' expanduser: a leading ~ becomes $HOME
        Dim rp As Pointer = AddressOf(g_resBuf(0))
        Dim rpos As Integer = 0
        ' bound BEFORE copying: the longest join is dir + "/" + mraw
        ' (the ~ join bounds itself against $HOME below)
        Dim mlen As Integer = StrLen(mraw)
        If mraw(0) <> 126 Then
          Dim dlen As Integer = StrLen(AddressOf(dirBuf(0)))
          If (dlen + 1 + mlen) > 2000 Then
            CfgSetErr("model path too long")
            Return CFG_ERR_VALUE
          End If
        End If
        If mraw(0) = 126 Then
          Dim home As Pointer = GetEnv("HOME")
          If Not IsNull(home) Then
            Dim hlen As Integer = StrLen(home)
            If (hlen + StrLen(mraw)) > 2000 Then
              CfgSetErr("model path too long")
              Return CFG_ERR_VALUE
            End If
            Dim hj As Integer = 0
            While hj < hlen Do
              rp(rpos) = home(hj)
              rpos = rpos + 1
              hj = hj + 1
            End While
          Else
            rp(rpos) = mraw(0)
            rpos = rpos + 1
          End If
          Dim mj As Integer = 1
          While mraw(mj) <> 0 Do
            rp(rpos) = mraw(mj)
            rpos = rpos + 1
            mj = mj + 1
          End While
        Else
          If mraw(0) = 47 Then
            ' absolute: verbatim
            Dim aj As Integer = 0
            While mraw(aj) <> 0 Do
              rp(rpos) = mraw(aj)
              rpos = rpos + 1
              aj = aj + 1
            End While
          Else
            ' relative: join with the config directory
            Dim dj As Integer = 0
            While dirBuf(dj) <> 0 Do
              rp(rpos) = dirBuf(dj)
              rpos = rpos + 1
              dj = dj + 1
            End While
            Dim needSlash As Integer = 1
            If (rpos > 0) And (rp(rpos - 1) = 47) Then
              needSlash = 0
            End If
            If needSlash = 1 Then
              rp(rpos) = 47
              rpos = rpos + 1
            End If
            Dim bj As Integer = 0
            While mraw(bj) <> 0 Do
              rp(rpos) = mraw(bj)
              rpos = rpos + 1
              bj = bj + 1
            End While
          End If
        End If
        If rpos >= 2000 Then
          CfgSetErr("model path too long")
          Return CFG_ERR_VALUE
        End If
        If rpos > 1023 Then
          CfgSetErr("model path too long (max 1023)")
          Return CFG_ERR_VALUE
        End If
        rp(rpos) = 0
        ' copy into the model's path slot
        Dim pp As Pointer = PtrAdd(AddressOf(g_cfgPathPool(0)), Integer(mi * 1024))
        Dim pi As Integer = 0
        While pi <= rpos Do
          pp(pi) = rp(pi)
          pi = pi + 1
        End While
        g_mModelSeen = 1
        kc = JsonNext(ByRef doc, kc)
        Continue
      End If

      If StrEq(nname, "alias") Then
        If Not JsonIsString(ByRef doc, vid) Then
          CfgErrFmtI("'models[{}].alias: expected a string", Integer(mi))
          Return CFG_ERR_VALUE
        End If
        Dim als As Pointer = JsonAsString(ByRef doc, vid, 0)
        If StrLen(als) > 120 Then
          CfgErrFmtI("'models[{}].alias: too long", Integer(mi))
          Return CFG_ERR_VALUE
        End If
        Dim ap As Pointer = PtrAdd(AddressOf(g_cfgAliasPool(0)), Integer(mi * 128))
        Dim ai As Integer = 0
        While ai <= StrLen(als) Do
          ap(ai) = als(ai)
          ai = ai + 1
        End While
        kc = JsonNext(ByRef doc, kc)
        Continue
      End If

      If CfgIsModelOption(nname) Then
        If StrEq(nname, "gpu") Then
          g_mGpuValId(0) = vid
        Else
          If StrEq(nname, "gpu-mode") Then
            g_mGpuValId(1) = vid
          Else
            If StrEq(nname, "gpu-share") Then
              g_mGpuValId(2) = vid
            Else
              If StrEq(nname, "max-running") Then
                g_mMaxRunningId = vid
              Else
                If StrEq(nname, "kv-pool") Then
                  g_mKvPoolId = vid
                  g_mKvPoolSet = 1
                Else
                  ' P0.6: a sampling key also lands in typed storage for the
                  ' per-request merge (it still rides the server-option words)
                  Dim sk As Integer = CfgSampKeyIndex(nname)
                  If sk >= 0 Then
                    CfgStoreSampDefault(sk, vid, doc)
                  End If
                  ' not wired into argv in P0.3: store as a server option
                  Dim fl As Pointer = CfgMakeFlag(nname)
                  Dim rcS As Integer = CfgAppendSrvWords(fl, vid, doc, ByRef a)
                  If rcS <> 0 Then
                    Return CFG_ERR_VALUE
                  End If
                End If
              End If
            End If
          End If
        End If
        kc = JsonNext(ByRef doc, kc)
        Continue
      End If

      If CfgIsServerOption(nname) Then
        CfgErrFmtIS("'models[{}].{}: a server option, set it under 'server'", Integer(mi), nname)
        Return CFG_ERR_SHAPE
      End If

      ' an engine-flag key: recorded now, worded in phase 2
      If g_entCount >= CFG_MAX_KEYS Then
        CfgSetErr("too many keys in a model entry")
        Return CFG_ERR_SHAPE
      End If
      Dim eb As Pointer = PtrAdd(AddressOf(g_entNames(0)), Integer(g_entCount * 64))
      Dim ei2 As Integer = 0
      While ei2 < 64 Do
        eb(ei2) = nbuf(ei2)
        ei2 = ei2 + 1
      End While
      g_entValIds(g_entCount) = vid
      g_entCount = g_entCount + 1
      kc = JsonNext(ByRef doc, kc)
    End While

    ' every entry must name its model file
    If g_mModelSeen = 0 Then
      CfgErrFmtI("'models[{}]: 'model' names the model file", Integer(mi))
      Return CFG_ERR_VALUE
    End If

    ' --- phase 2: emit the model's engine words ---
    ' shared "engine" words the entry does not override
    Dim si As Integer = 0
    While si < g_shCount Do
      Dim over As Integer = 0
      Dim ej As Integer = 0
      While ej < g_entCount Do
        Dim shName As Pointer = PtrAdd(AddressOf(g_shNames(0)), Integer(si * 64))
        Dim enName As Pointer = PtrAdd(AddressOf(g_entNames(0)), Integer(ej * 64))
        If StrEq(shName, enName) Then
          over = 1
          Break
        End If
        ej = ej + 1
      End While
      If over = 0 Then
        Dim shName2 As Pointer = PtrAdd(AddressOf(g_shNames(0)), Integer(si * 64))
        Dim fl2 As Pointer = CfgMakeFlag(shName2)
        Dim rcE As Integer = CfgAppendEngWords(mi, fl2, g_shValIds(si), doc, ByRef a)
        If rcE <> 0 Then
          Return CFG_ERR_VALUE
        End If
      End If
      si = si + 1
    End While
    ' the entry's own engine words (JSON order)
    Dim ei3 As Integer = 0
    While ei3 < g_entCount Do
      Dim enName2 As Pointer = PtrAdd(AddressOf(g_entNames(0)), Integer(ei3 * 64))
      Dim fl3 As Pointer = CfgMakeFlag(enName2)
      Dim rcE2 As Integer = CfgAppendEngWords(mi, fl3, g_entValIds(ei3), doc, ByRef a)
      If rcE2 <> 0 Then
        Return CFG_ERR_VALUE
      End If
      ei3 = ei3 + 1
    End While
    ' gpu family
    Dim gi As Integer = 0
    While gi < 3 Do
      If g_mGpuValId(gi) >= 0 Then
        Dim gf As Pointer = 0
        If gi = 0 Then
          gf = "--gpu"
        Else
          If gi = 1 Then
            gf = "--gpu-mode"
          Else
            gf = "--gpu-share"
          End If
        End If
        Dim rcG As Integer = CfgAppendOptWords(mi, gf, g_mGpuValId(gi), doc, ByRef a)
        If rcG <> 0 Then
          Return CFG_ERR_VALUE
        End If
      End If
      gi = gi + 1
    End While
    ' max-running
    If g_mMaxRunningId >= 0 Then
      If Not JsonIsInt(ByRef doc, g_mMaxRunningId) Then
        CfgSetErr("max-running: expected a whole number")
        Return CFG_ERR_VALUE
      End If
      Dim rcM As Integer = CfgPushWord(mi, "--max-running")
      If rcM <> 0 Then
        Return CFG_ERR_VALUE
      End If
      rcM = CfgPushWord(mi, LongToStr(ByRef a, JsonAsLong(ByRef doc, g_mMaxRunningId, 0)))
      If rcM <> 0 Then
        Return CFG_ERR_VALUE
      End If
    End If
    ' kv-pool (false -> "--kv-pool off"; true -> nothing)
    If g_mKvPoolSet = 1 Then
      If Not JsonIsBool(ByRef doc, g_mKvPoolId) Then
        CfgSetErr("kv-pool: expected true or false")
        Return CFG_ERR_VALUE
      End If
      If Not JsonAsBool(ByRef doc, g_mKvPoolId, True) Then
        Dim rcK As Integer = CfgPushWord(mi, "--kv-pool")
        If rcK <> 0 Then
          Return CFG_ERR_VALUE
        End If
        rcK = CfgPushWord(mi, "off")
        If rcK <> 0 Then
          Return CFG_ERR_VALUE
        End If
      End If
    End If

    g_cfgModelCount = mi + 1
    mi = mi + 1
  End While

  Return CFG_OK
End Function

' =============================================================================
' --list-flags
' =============================================================================

' Run the engine binary's own --list-flags and split its stdout into
' "--" words. outBuf receives the word pointers (into the static capture
' buffer), outCount the number kept. Results:
'   CFG_FLAGS_OK          the binary listed its flags
'   CFG_FLAGS_UNRUNNABLE  it cannot be run (missing, not executable, or
'                         silent for 30 s) — skip validation (Python
'                         parity: engine_flags_of -> None)
'   CFG_FLAGS_BAD         it ran but listed nothing usable — an error
Public Function CfgEngineFlags(bin As Pointer, outBuf() As Pointer, maxFlags As Integer, ByRef outCount As Integer) As Integer
  outCount = 0
  g_flagCount = 0
  If IsNull(bin) Then
    Return CFG_FLAGS_UNRUNNABLE
  End If
  If Not ProcAccess(bin, PROC_X_OK) Then
    Return CFG_FLAGS_UNRUNNABLE
  End If

  ' pipe + fork + execvp(bin, [bin, --list-flags])
  Dim fds(4) As Integer
  If pipe(AddressOf(fds(0))) <> 0 Then
    Return CFG_FLAGS_UNRUNNABLE
  End If
  Dim prfd As Integer = fds(0)
  Dim pwfd As Integer = fds(1)
  Dim lsArgv(3) As Pointer
  lsArgv(0) = bin
  lsArgv(1) = "--list-flags"
  lsArgv(2) = 0
  Dim pid As Integer = fork()
  If pid < 0 Then
    IoFdClose(prfd)
    IoFdClose(pwfd)
    Return CFG_FLAGS_UNRUNNABLE
  End If
  If pid = 0 Then
    IoFdClose(prfd)
    dup2(pwfd, 1)
    IoFdClose(pwfd)
    execvp(bin, AddressOf(lsArgv(0)))
    _exit(PROC_EXEC_FAIL_CODE)
  End If
  IoFdClose(pwfd)

  ' read to EOF with a 30 s no-data deadline (Python timeout=30)
  Dim total As Integer = 0
  Dim ticks As Integer = 0
  Dim killed As Integer = 0
  While True Do
    Dim pf(8) As Byte
    IoPollSet(AddressOf(pf(0)), 0, prfd, IoPollIn Or IoPollErr Or IoPollHup)
    Dim pr As Integer = IoPollWait(AddressOf(pf(0)), 1, 1000)
    If pr < 0 Then
      killed = 1
      Break
    End If
    If pr = 0 Then
      ticks = ticks + 1
      If ticks > 30 Then
        killed = 1
        Break
      End If
      Continue
    End If
    If total >= 65535 Then
      Break
    End If
    Dim n As Long = IoFdRead(prfd, PtrAdd(AddressOf(g_flagBuf(0)), Integer(total)), Long(65535 - total))
    If n <= 0 Then
      Break
    End If
    total = total + Integer(n)
  End While
  IoFdClose(prfd)
  If killed = 1 Then
    kill(pid, PROC_SIGKILL)
  End If
  Dim status As Integer = 0
  waitpid(pid, AddressOf(status), 0)
  If killed = 1 Then
    Return CFG_FLAGS_UNRUNNABLE
  End If
  If Not ProcExited(status) Then
    Return CFG_FLAGS_BAD
  End If
  If ProcExitCode(status) <> 0 Then
    Return CFG_FLAGS_BAD
  End If

  ' split on whitespace; keep "--" words
  g_flagBuf(total) = 0
  g_flagCount = 0
  Dim i As Integer = 0
  While i < total Do
    Dim c As Integer = g_flagBuf(i)
    If (c = 32) Or (c = 9) Or (c = 13) Or (c = 10) Then
      i = i + 1
      Continue
    End If
    ' word start at i
    Dim wStart As Integer = i
    While i < total Do
      Dim wc As Integer = g_flagBuf(i)
      If (wc = 32) Or (wc = 9) Or (wc = 13) Or (wc = 10) Then
        Break
      End If
      i = i + 1
    End While
    g_flagBuf(i) = 0
    If (g_flagBuf(wStart) = 45) And (g_flagBuf(wStart + 1) = 45) Then
      If g_flagCount < maxFlags Then
        If g_flagCount < CFG_MAX_FLAGS Then
          outBuf(g_flagCount) = PtrAdd(AddressOf(g_flagBuf(0)), Integer(wStart))
          g_flagCount = g_flagCount + 1
        End If
      End If
    End If
    i = i + 1
  End While
  outCount = g_flagCount
  If g_flagCount = 0 Then
    Return CFG_FLAGS_BAD
  End If
  Return CFG_FLAGS_OK
End Function

' Is flag in the captured --list-flags set?
Public Function CfgFlagHas(flags() As Pointer, count As Integer, flag As Pointer) As Boolean
  Dim i As Integer = 0
  While i < count Do
    If StrEq(flags(i), flag) Then
      Return True
    End If
    i = i + 1
  End While
  Return False
End Function

' =============================================================================
' validation + argv building
' =============================================================================

' Refuse any config-derived engine word the binary does not list
' (config.py check_engine_flags). Value words are not names and pass.
' haveKnown = 0 skips the check (the binary could not be run).
Public Function CfgValidateModel(i As Integer, flags() As Pointer, flagCount As Integer, haveKnown As Integer) As Integer
  If haveKnown = 0 Then
    Return CFG_OK
  End If
  If (i < 0) Or (i >= g_cfgModelCount) Then
    CfgSetErr("model index out of range")
    Return CFG_ERR_FLAG
  End If
  Dim j As Integer = 0
  While j < g_cfgWordCnt(i) Do
    Dim w As Pointer = CfgModelWord(i, j)
    If (w(0) = 45) And (w(1) = 45) Then
      If Not CfgFlagHas(flags, flagCount, w) Then
        CfgErrFmt2("{} is not an engine flag", w, w)
        Return CFG_ERR_FLAG
      End If
    End If
    j = j + 1
  End While
  Return CFG_OK
End Function

' Assemble the engine's full argv for model i:
'   [bin, --serve, --model, <path>, <words...>, (--grammar on)?, 0]
' --grammar on rides whenever the binary lists --grammar (config.py
' grammar_words). Returns 0 ok, -1 when outBuf is too small.
Public Function CfgBuildArgv(i As Integer, bin As Pointer, flags() As Pointer, flagCount As Integer, haveKnown As Integer, maxArgv As Integer, outBuf() As Pointer, ByRef outCount As Integer) As Integer
  outCount = 0
  If IsNull(bin) Then
    Return -1
  End If
  If (i < 0) Or (i >= g_cfgModelCount) Then
    CfgSetErr("model index out of range")
    Return -1
  End If
  ' budget: bin + --serve + --model + path + words + grammar pair + NUL
  Dim need As Integer = 6 + g_cfgWordCnt(i)
  If haveKnown = 1 Then
    If CfgFlagHas(flags, flagCount, "--grammar") Then
      need = need + 2
    End If
  End If
  If need > maxArgv Then
    CfgSetErr("argv buffer too small")
    Return -1
  End If
  Dim n As Integer = 0
  outBuf(n) = bin
  n = n + 1
  outBuf(n) = "--serve"
  n = n + 1
  outBuf(n) = "--model"
  n = n + 1
  outBuf(n) = CfgModelPath(i)
  n = n + 1
  Dim j As Integer = 0
  While j < g_cfgWordCnt(i) Do
    outBuf(n) = CfgModelWord(i, j)
    n = n + 1
    j = j + 1
  End While
  If haveKnown = 1 Then
    If CfgFlagHas(flags, flagCount, "--grammar") Then
      outBuf(n) = "--grammar"
      n = n + 1
      outBuf(n) = "on"
      n = n + 1
    End If
  End If
  outBuf(n) = 0
  outCount = n
  Return 0
End Function
