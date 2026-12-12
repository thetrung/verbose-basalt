' Smoke suite for the verbose-basalt skeleton: modules compile, protocol
' notes constants land, placeholders behave as documented.

Include "engine.vb"
Include "../../verbose-lang/tests/harness.vb"

Test "skeleton: BASALT_SERVE_VERSION tracks the landed phase"
  Assert BASALT_SERVE_VERSION = Long(4), "P0.5 M2a (the full GENT wire) landed"
End Test