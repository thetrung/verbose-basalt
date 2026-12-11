# verbose-basalt

Pure-VerBose-Lang replacement for the **Basalt Python serve layer**: a native
server that supervises the Basalt C++/CUDA engine (`bin/basalt --serve`) over
its stdin/stdout line protocol and speaks the OpenAI- and Anthropic-compatible
APIs. Zero runtime dependencies — no Python, no uv, no pip packages.

Sibling repos: `verbose-http` (HTTP server lib), `verbose-curl` (client).
The engine itself is NOT rewritten (264k LOC C++/CUDA); this repo replaces
the 23.7k LOC Python `serve/` tree of `Forks/basalt`.

## Target first: Qwen4-35B-A3B

qwen4-first scope (see `Documents/BASALT_VERBOSE_REWRITE.md`):

- P0: engine supervisor (spawn, `INFO k=v` / `READY <ctx>` / request frames /
  `DONE` lines, stderr pump) + `basalt_config.json` loading + qwen4 tokenizer
  & chat encoder + `/v1/chat/completions` with SSE + `/health` + `/v1/models`.
- P1: tools/structured output, Anthropic `/v1/messages`, session affinity,
  conversation cache, sleep/wake.
- P2: web UI serving + SSE state/log streams + Prometheus/totals.
- P3: multi-model router, other encoders (optional).

## Status

**P0.2-M1 landed** — engine supervisor core in pure VerBose:

- `src/engine.vb`: `EngStart` (pipes + fork/execvp + reader/stderr-pump
  threads + READY wait), `EngGenerate` (solo-text GENT request with a
  per-line callback), `EngStopRequest` (STOP), `EngQuit` (QUIT + TERM/KILL
  escalation), INFO fact table, READY/ctx/canStop accessors.
- Read-deadline-style robustness inherited from the design: READY timeout
  (configurable, Basalt default 900 s), exec-failure marker on the log,
  serialized stdin writes.
- Process primitives from `verbose-lang std/process.vb` (fork/execvp/
  waitpid/kill/pipe/dup2).
- Tests: `tests/test_engine.vb` (7) driven against `tests/mock/mock_engine`
  — a scripted protocol stand-in, no GPU needed. 2/2 suites green.

**P0.2-M2 landed** — crash detection, restart policy, silence watchdog:

- Watchdog thread: unexpected engine death (stdout EOF while the slot is
  alive) is reaped, counted, and — per policy — respawned non-blocking
  (restart cap stops crash-looping engines) or dropped to an idle slot
  (lazy parity: the serve layer restarts on the next request, like the
  Python server).
- Silence watchdog (Python parity, ENGINE_SILENCE_S): while a request is
  active, an engine that sends no line within the timeout (default 300 s)
  is SIGKILLed; the request ends with ENG_GEN_EOF.
- Lifecycle hardened: g_lifeLock serializes EngStart/EngQuit/crash
  handling; EngQuit owns the watchdog stop+join on every path; EngStart
  reuses a live watchdog instead of joining it.
- Threads come from verbose-lang std/threads.vb (no per-repo pthread FFI).
- Unknown engine stdout lines are mirrored to the engine log (Python
  log_unparsed parity).
- Tests: +4 (crash → restart → serve; restart cap; policy-off lazy
  parity; silence watchdog). 11 engine tests, 2/2 suites, three
  consecutive green runs. Mock crash/hang modes are prompt-triggered
  (CRASHME/HANGME) — deterministic across restarts.

**P0.3 landed** — config parsing + engine argv + flag validation (`src/config.vb`):

- `CfgLoad` parses the v2 `basalt_config.json` (version/server/engine/
  models), ported from `serve/config.py`: key normalization, entry-wins
  over the shared `engine` section, bool switches, path resolution
  against the config file's dir (with `~` expansion), api-key refusal,
  version gating. Server options: port/host (defaults 8080/127.0.0.1).
- Wired model options: gpu/gpu-mode/gpu-share, max-running, kv-pool.
  Unwired MODEL_OPTIONS are kept as server-option words for P0.5/P0.6.
- `CfgEngineFlags` runs the engine's own `--list-flags` (no GPU) and
  splits the `--` words; `CfgValidateModel` refuses flags the binary
  does not list. An unrunnable binary skips validation (Python parity);
  a binary that lists nothing is an error.
- `CfgBuildArgv` assembles `[bin, --serve, --model, <abs>, <words>,
  --grammar on]` — the exact argv the Python server builds for the
  checked-in config.
- Tests: +12 (`tests/test_config.vb`) against the mock engine's new
  `--list-flags`. 24 tests, 3/3 suites, two consecutive green runs.

Still Python-today: the running service is Basalt's Python server under
`systemd --user basalt-server.service`. Next: P0.4 tokenizer/chat
encoder, P0.5 API.

## Build / test

```sh
make test
```

Rules: pure VerBose, no C shim, no Python; parity gate = differential testing
against the live Python server (token-identical streams); `Long` size tier,
`Integer` index tier.