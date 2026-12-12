' Smoke suite for the verbose-basalt skeleton: modules compile, protocol
' notes constants land, placeholders behave as documented.

Include "engine.vb"
Include "../../verbose-lang/tests/harness.vb"

Test "skeleton: BASALT_SERVE_VERSION tracks the landed phase"
  Assert BASALT_SERVE_VERSION = Long(5), "guards M2 (held prompts: PROMPT / GEN #handle / PFREE) landed"
End Test