' verbose-basalt config test suite (P0.3).
'
' Drives src/config.vb: v2 config parsing, engine argv building, and
' --list-flags validation (against the mock engine binary — no GPU).

Include "config.vb"
Include "../../verbose-lang/tests/harness.vb"

Private Static g_mockPath As Pointer = "tests/mock/mock_engine"
Private Static g_cfgDir As Pointer = "/tmp/vb_cfg_test"

' --- fixture helpers ---

Private Static g_pathBuf(512) As Byte

' g_cfgDir + "/" + name, into g_pathBuf.
Private Function TPath(name As Pointer) As Pointer
  Dim pos As Integer = 0
  Dim i As Integer = 0
  While g_cfgDir(i) <> 0 Do
    g_pathBuf(pos) = g_cfgDir(i)
    pos = pos + 1
    i = i + 1
  End While
  g_pathBuf(pos) = 47
  pos = pos + 1
  i = 0
  While name(i) <> 0 Do
    g_pathBuf(pos) = name(i)
    pos = pos + 1
    i = i + 1
  End While
  g_pathBuf(pos) = 0
  Return AddressOf(g_pathBuf(0))
End Function

Private Sub TWriteCfg(name As Pointer, text As Pointer)
  IoWriteText(TPath(name), text)
End Sub

Private Sub TSetup()
  system("rm -rf /tmp/vb_cfg_test && mkdir -p /tmp/vb_cfg_test/models /tmp/vb_cfg_test/cfg")
End Sub

Private Static g_joinBuf2(1024) As Byte
Private Function TJoin2(a As Pointer, b As Pointer) As Pointer
  Dim pos As Integer = 0
  Dim i As Integer = 0
  While a(i) <> 0 Do
    g_joinBuf2(pos) = a(i)
    pos = pos + 1
    i = i + 1
  End While
  i = 0
  While b(i) <> 0 Do
    g_joinBuf2(pos) = b(i)
    pos = pos + 1
    i = i + 1
  End While
  g_joinBuf2(pos) = 0
  Return AddressOf(g_joinBuf2(0))
End Function

' The checked-in Basalt config's shape, verbatim semantics.
Private Static g_minimal As Pointer = "{ \"version\": 2, \"models\": [{ \"model\": \"models/Qwen4-35B-A3B-NVFP4.basalt\", \"alias\": \"qwen4\", \"gpu\": 0, \"kv\": \"int8\", \"max-context\": 1048576 }], \"server\": { \"port\": 8080 } }"

Test "config: minimal checked-in config parses"
  TSetup()
  TWriteCfg("basalt_config.json", g_minimal)
  Assert CfgLoad(TPath("basalt_config.json")) = CFG_OK
  Assert CfgPort() = 8080
  Assert StrEq(CfgHost(), "127.0.0.1")
  Assert CfgModelCount() = 1
  Assert StrEq(CfgModelPath(0), "/tmp/vb_cfg_test/models/Qwen4-35B-A3B-NVFP4.basalt")
  Assert StrEq(CfgModelAlias(0), "qwen4")
  ' engine words: --kv int8 --max-context 1048576, then the gpu family
  ' (--gpu 0); alias stays server-side
  Assert CfgModelWordCount(0) = 6
  Assert StrEq(CfgModelWord(0, 0), "--kv")
  Assert StrEq(CfgModelWord(0, 1), "int8")
  Assert StrEq(CfgModelWord(0, 2), "--max-context")
  Assert StrEq(CfgModelWord(0, 3), "1048576")
  Assert StrEq(CfgModelWord(0, 4), "--gpu")
  Assert StrEq(CfgModelWord(0, 5), "0")
End Test

Test "config: engine argv for the minimal config"
  TSetup()
  TWriteCfg("basalt_config.json", g_minimal)
  Assert CfgLoad(TPath("basalt_config.json")) = CFG_OK
  Dim fbuf(512) As Pointer
  Dim fcnt As Integer = 0
  Assert CfgEngineFlags(g_mockPath, fbuf, 512, ByRef fcnt) = CFG_FLAGS_OK
  Assert fcnt > 0
  Assert CfgValidateModel(0, fbuf, fcnt, 1) = CFG_OK
  Dim abuf(128) As Pointer
  Dim acnt As Integer = 0
  Assert CfgBuildArgv(0, g_mockPath, fbuf, fcnt, 1, 128, abuf, ByRef acnt) = 0
  ' [mock, --serve, --model, <abs>, --kv, int8, --max-context, 1048576,
  '  --gpu, 0, --grammar, on, NULL] — the exact argv the Python server
  ' builds for the checked-in config.
  Assert acnt = 12
  Assert StrEq(abuf(0), g_mockPath)
  Assert StrEq(abuf(1), "--serve")
  Assert StrEq(abuf(2), "--model")
  Assert StrEq(abuf(3), "/tmp/vb_cfg_test/models/Qwen4-35B-A3B-NVFP4.basalt")
  Assert StrEq(abuf(4), "--kv")
  Assert StrEq(abuf(5), "int8")
  Assert StrEq(abuf(6), "--max-context")
  Assert StrEq(abuf(7), "1048576")
  Assert StrEq(abuf(8), "--gpu")
  Assert StrEq(abuf(9), "0")
  Assert StrEq(abuf(10), "--grammar")
  Assert StrEq(abuf(11), "on")
  Assert IsNull(abuf(12))
End Test

Test "config: version handling"
  TSetup()
  ' missing version = 2
  TWriteCfg("v_missing.json", "{ \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("v_missing.json")) = CFG_OK
  ' newer than this server
  TWriteCfg("v_new.json", "{ \"version\": 3, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("v_new.json")) = CFG_ERR_SHAPE
  ' older: migration required
  TWriteCfg("v_old.json", "{ \"version\": 1, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("v_old.json")) = CFG_ERR_SHAPE
  ' v1 "v" marker
  TWriteCfg("v_mark.json", "{ \"version\": 2, \"v\": 1, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("v_mark.json")) = CFG_ERR_SHAPE
  ' non-integer version
  TWriteCfg("v_bool.json", "{ \"version\": true, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("v_bool.json")) = CFG_ERR_SHAPE
End Test

Test "config: unexpected keys and api-key are refused"
  TSetup()
  TWriteCfg("extra.json", "{ \"version\": 2, \"bogus\": 1, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("extra.json")) = CFG_ERR_SHAPE
  TWriteCfg("apikey.json", "{ \"version\": 2, \"server\": { \"api-key\": \"x\" }, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("apikey.json")) = CFG_ERR_SHAPE
  ' Python's filter: non-letters removed, case folded — API_Key qualifies
  TWriteCfg("apikey2.json", "{ \"version\": 2, \"models\": [{ \"model\": \"m.basalt\", \"API_Key\": \"x\" }] }")
  Assert CfgLoad(TPath("apikey2.json")) = CFG_ERR_SHAPE
End Test

Test "config: models list validation"
  TSetup()
  TWriteCfg("empty.json", "{ \"version\": 2, \"models\": [] }")
  Assert CfgLoad(TPath("empty.json")) = CFG_ERR_SHAPE
  TWriteCfg("nomodel.json", "{ \"version\": 2, \"models\": [{ \"alias\": \"x\" }] }")
  Assert CfgLoad(TPath("nomodel.json")) = CFG_ERR_VALUE
  TWriteCfg("notobj.json", "{ \"version\": 2, \"models\": [\"m.basalt\"] }")
  Assert CfgLoad(TPath("notobj.json")) = CFG_ERR_SHAPE
  TWriteCfg("emptymodel.json", "{ \"version\": 2, \"models\": [{ \"model\": \"\" }] }")
  Assert CfgLoad(TPath("emptymodel.json")) = CFG_ERR_VALUE
End Test

Test "config: path resolution (relative, parent, absolute, ~)"
  TSetup()
  ' relative to the config file's directory; ".." stays verbatim in the
  ' joined path (Python's Path does not normalise it either)
  TWriteCfg("cfg/inner.json", "{ \"version\": 2, \"models\": [{ \"model\": \"../m.basalt\" }] }")
  Assert CfgLoad(TPath("cfg/inner.json")) = CFG_OK
  Assert StrEq(CfgModelPath(0), "/tmp/vb_cfg_test/cfg/../m.basalt")
  ' absolute stays verbatim
  TWriteCfg("cfg/abs.json", "{ \"version\": 2, \"models\": [{ \"model\": \"/opt/models/m.basalt\" }] }")
  Assert CfgLoad(TPath("cfg/abs.json")) = CFG_OK
  Assert StrEq(CfgModelPath(0), "/opt/models/m.basalt")
  ' leading ~ expands to $HOME
  TWriteCfg("cfg/tilde.json", "{ \"version\": 2, \"models\": [{ \"model\": \"~/x.basalt\" }] }")
  Assert CfgLoad(TPath("cfg/tilde.json")) = CFG_OK
  Dim home As Pointer = GetEnv("HOME")
  If Not IsNull(home) Then
    Assert StrEq(CfgModelPath(0), TJoin2(home, "/x.basalt"))
  End If
End Test

Test "config: engine section shared words, entry wins, switches"
  TSetup()
  ' shared --reproducible survives; shared --diag-rows is overridden by
  ' the entry's; order: shared first, then the entry's own words
  TWriteCfg("shared.json", "{ \"version\": 2, \"engine\": { \"reproducible\": true, \"diag-rows\": 3 }, \"models\": [{ \"model\": \"m.basalt\", \"diag-rows\": 7 }] }")
  Assert CfgLoad(TPath("shared.json")) = CFG_OK
  Assert CfgModelWordCount(0) = 3
  Assert StrEq(CfgModelWord(0, 0), "--reproducible")
  Assert StrEq(CfgModelWord(0, 1), "--diag-rows")
  Assert StrEq(CfgModelWord(0, 2), "7")
  ' a false switch adds nothing
  TWriteCfg("switch.json", "{ \"version\": 2, \"engine\": { \"reproducible\": false }, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("switch.json")) = CFG_OK
  Assert CfgModelWordCount(0) = 0
  ' model options are refused in the engine section (P0.3)
  TWriteCfg("sharedmodel.json", "{ \"version\": 2, \"engine\": { \"max-running\": 2 }, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("sharedmodel.json")) = CFG_ERR_SHAPE
End Test

Test "config: --list-flags validation"
  TSetup()
  TWriteCfg("flags.json", "{ \"version\": 2, \"models\": [{ \"model\": \"m.basalt\", \"kv\": \"int8\", \"bogus-flag\": 1 }] }")
  Assert CfgLoad(TPath("flags.json")) = CFG_OK
  Dim fbuf(512) As Pointer
  Dim fcnt As Integer = 0
  Assert CfgEngineFlags(g_mockPath, fbuf, 512, ByRef fcnt) = CFG_FLAGS_OK
  Assert CfgFlagHas(fbuf, fcnt, "--kv")
  Assert Not CfgFlagHas(fbuf, fcnt, "--bogus-flag")
  ' the unknown flag is refused ...
  Assert CfgValidateModel(0, fbuf, fcnt, 1) = CFG_ERR_FLAG
  ' ... but validation is skipped when the binary could not be run
  Assert CfgValidateModel(0, fbuf, fcnt, 0) = CFG_OK
  ' unrunnable binary -> skip-validation code (Python: engine_flags_of None)
  Assert CfgEngineFlags("/vb_nonexistent_engine_xyz", fbuf, 512, ByRef fcnt) = CFG_FLAGS_UNRUNNABLE
  ' runs but lists nothing -> bad ("rebuild the engine")
  Assert CfgEngineFlags("/bin/true", fbuf, 512, ByRef fcnt) = CFG_FLAGS_BAD
End Test

Test "config: server port/host"
  TSetup()
  TWriteCfg("srv.json", "{ \"version\": 2, \"server\": { \"port\": 9999, \"host\": \"0.0.0.0\" }, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("srv.json")) = CFG_OK
  Assert CfgPort() = 9999
  Assert StrEq(CfgHost(), "0.0.0.0")
  ' defaults when unset
  TWriteCfg("srv2.json", "{ \"version\": 2, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("srv2.json")) = CFG_OK
  Assert CfgPort() = 8080
  Assert StrEq(CfgHost(), "127.0.0.1")
  ' bad ports
  TWriteCfg("srv3.json", "{ \"version\": 2, \"server\": { \"port\": 0 }, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("srv3.json")) = CFG_ERR_VALUE
  TWriteCfg("srv4.json", "{ \"version\": 2, \"server\": { \"port\": \"x\" }, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("srv4.json")) = CFG_ERR_VALUE
  ' unknown server key
  TWriteCfg("srv5.json", "{ \"version\": 2, \"server\": { \"bogus\": 1 }, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("srv5.json")) = CFG_ERR_SHAPE
  ' engine-bin is the launcher's, not the file's
  TWriteCfg("srv6.json", "{ \"version\": 2, \"server\": { \"engine-bin\": \"x\" }, \"models\": [{ \"model\": \"m.basalt\" }] }")
  Assert CfgLoad(TPath("srv6.json")) = CFG_ERR_SHAPE
End Test

Test "config: wired model options (gpu list, max-running, kv-pool)"
  TSetup()
  TWriteCfg("opt.json", "{ \"version\": 2, \"models\": [{ \"model\": \"m.basalt\", \"gpu\": [0, 1], \"max-running\": 4, \"kv-pool\": false }] }")
  Assert CfgLoad(TPath("opt.json")) = CFG_OK
  ' words: --gpu 0,1 --max-running 4 --kv-pool off
  Assert CfgModelWordCount(0) = 6
  Assert StrEq(CfgModelWord(0, 0), "--gpu")
  Assert StrEq(CfgModelWord(0, 1), "0,1")
  Assert StrEq(CfgModelWord(0, 2), "--max-running")
  Assert StrEq(CfgModelWord(0, 3), "4")
  Assert StrEq(CfgModelWord(0, 4), "--kv-pool")
  Assert StrEq(CfgModelWord(0, 5), "off")
  ' kv-pool true adds nothing (the engine default)
  TWriteCfg("opt2.json", "{ \"version\": 2, \"models\": [{ \"model\": \"m.basalt\", \"kv-pool\": true }] }")
  Assert CfgLoad(TPath("opt2.json")) = CFG_OK
  Assert CfgModelWordCount(0) = 0
End Test

Test "config: unwired model options land in server-option words"
  TSetup()
  TWriteCfg("srvopt.json", "{ \"version\": 2, \"models\": [{ \"model\": \"m.basalt\", \"temperature\": 0.7, \"seed\": 3 }] }")
  Assert CfgLoad(TPath("srvopt.json")) = CFG_OK
  Assert CfgModelWordCount(0) = 0
  Assert CfgServerOptionCount() = 4
  Assert StrEq(CfgServerOptionWord(0), "--temperature")
  Assert StrEq(CfgServerOptionWord(2), "--seed")
  Assert StrEq(CfgServerOptionWord(3), "3")
End Test

Test "config: sampling defaults land in typed storage (P0.6)"
  TSetup()
  TWriteCfg("samp.json", "{ \"version\": 2, \"models\": [{ \"model\": \"m.basalt\", \"temperature\": 0.5, \"repetition-penalty\": 1.25, \"penalty-last-n\": 512, \"top-k\": 40 }] }")
  Assert CfgLoad(TPath("samp.json")) = CFG_OK
  ' the entry's sampling keys are stored typed (0 temperature, 2 top-k,
  ' 6 repetition-penalty, 7 penalty-last-n)
  Assert CfgSampDefaultSet(0) = 1
  Assert CfgSampDefaultVal(0) = 0.5
  Assert CfgSampDefaultSet(2) = 1
  Assert CfgSampDefaultVal(2) = 40.0
  Assert CfgSampDefaultSet(6) = 1
  Assert CfgSampDefaultVal(6) = 1.25
  Assert CfgSampDefaultSet(7) = 1
  Assert CfgSampDefaultVal(7) = 512.0
  ' a key the entry leaves out reads as unset
  Assert CfgSampDefaultSet(1) = 0
  Assert CfgSampDefaultSet(8) = 0
  ' out-of-range keys read as unset, never trap
  Assert CfgSampDefaultSet(-1) = 0
  Assert CfgSampDefaultSet(9) = 0
End Test

Test "config: missing file and bad JSON"
  TSetup()
  Assert CfgLoad("/tmp/vb_cfg_test/nope.json") = CFG_ERR_READ
  TWriteCfg("bad.json", "{ not json")
  Assert CfgLoad(TPath("bad.json")) = CFG_ERR_JSON
  TWriteCfg("root.json", "[1, 2]")
  Assert CfgLoad(TPath("root.json")) = CFG_ERR_JSON
End Test