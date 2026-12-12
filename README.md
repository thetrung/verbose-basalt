# verbose-basalt

Pure-VerBose-Lang replacement for the **Basalt Python serve layer**: a native
server that supervises the Basalt C++/CUDA engine (`bin/basalt --serve`) over
its stdin/stdout line protocol and speaks the OpenAI- and Anthropic-compatible
APIs. Zero runtime dependencies — no Python, no uv, no pip packages.

Sibling repos: `verbose-http` (HTTP server lib), `verbose-curl` (client).
The engine itself is NOT rewritten (264k LOC C++/CUDA); this repo replaces
the 23.7k LOC Python `serve/` tree of `Forks/basalt`.

## Usage

If you run Basalt's Python server today, this is a drop-in replacement: same
config file, same endpoints on the same port, no Python/uv/pip at runtime.

### 1. Get the binary

Download the prebuilt `verbose-basalt-<ver>-linux-x86_64` from the
[releases page](https://github.com/thetrung/verbose-basalt/releases), or build
from source. Building needs the `verbose-lang` compiler and the sibling
`verbose-http` repo (override the paths in the makefile if they live elsewhere):

```sh
make build          # -> ./verbose-basalt
```

### 2. Runtime dependencies

- The **Basalt C++ engine** (`bin/basalt`). verbose-basalt supervises it as a
  child process but does not bundle it — point `--engine` at it.
- A **model pack** (`.basalt`), e.g. `Qwen4-35B-A3B-NVFP4.basalt`.
- An NVIDIA GPU with CUDA (the engine does the inference).

### 3. Configure

verbose-basalt reads the **same `basalt_config.json` (v2) as the Python
server**. Relative `model` paths resolve against the config file's directory.

```json
{
  "version": 2,
  "models": [
    { "model": "models/Qwen4-35B-A3B-NVFP4.basalt", "alias": "qwen4",
      "gpu": 0, "kv": "int8", "max-context": 1048576 }
  ],
  "server": { "port": 8080 }
}
```

- `model` — path to the `.basalt` pack.
- `alias` — the model id clients request (served as-is).
- `gpu`, `kv`, `max-context` and the other model keys — forwarded to the engine.
- `server.port` / `server.host` — listen address (defaults `8080` / `127.0.0.1`).

### 4. Run

```sh
./verbose-basalt serve --config basalt_config.json --engine /path/to/bin/basalt
```

`--engine` defaults to `bin/basalt` relative to the working directory.
verbose-basalt spawns the engine itself and binds `:8080` only once the engine
reports `READY` (a warm load takes ~20-45 s). The engine's own log lands in
`~/.cache/verbose-basalt/engine.log`; the server's log goes to stdout.

### 5. Endpoints

- `POST /v1/chat/completions` — OpenAI-compatible, SSE streaming
- `GET  /v1/models`
- `GET  /health`

(Anthropic `/v1/messages` is on the P1 roadmap, not yet served.)

### 6. Deploy as a systemd service

This is how it runs in production:

```ini
# ~/.config/systemd/user/basalt-server.service
[Unit]
Description=Basalt server — verbose-basalt
After=graphical-session.target

[Service]
Type=simple
WorkingDirectory=/path/to/verbose-basalt
ExecStart=/path/to/verbose-basalt serve --config /path/to/serve.json --engine /path/to/bin/basalt
Restart=on-failure
RestartSec=5

[Install]
WantedBy=graphical-session.target
```

```sh
systemctl --user daemon-reload
systemctl --user enable --now basalt-server.service
```

### Migrating from the Python server

- **Same config** — point verbose-basalt at your existing `basalt_config.json`.
- **Same endpoints on the same port** — clients (opencode, etc.) need no changes.
- Stop the Python service and start verbose-basalt. **VRAM is exclusive**: the
  two servers cannot coexist on one GPU.
- You drop the entire Python/uv/pip runtime.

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

The swap is complete: `systemd --user basalt-server.service` now runs
verbose-basalt (released as v0.1.0), serving Qwen4-35B-A3B on `:8080` — see the
Usage section above. The Python server is kept as a rollback
(`basalt-server.service.python.bak`).

## Build / test

```sh
make test
```

Rules: pure VerBose, no C shim, no Python; parity gate = differential testing
against the live Python server (token-identical streams); `Long` size tier,
`Integer` index tier.