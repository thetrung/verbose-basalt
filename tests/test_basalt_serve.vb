' Smoke suite for the verbose-basalt skeleton: modules compile, protocol
' notes constants land, placeholders behave as documented.

Include "engine.vb"
Include "../../verbose-lang/tests/harness.vb"

Test "skeleton: BASALT_SERVE_VERSION placeholder is 0 until P0 lands"
  Assert BASALT_SERVE_VERSION = Long(0), "skeleton placeholder must be 0"
End Test