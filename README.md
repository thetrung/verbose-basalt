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

Scaffold only — module plan and protocol notes live in `src/`. The running
service today is still Basalt's Python server under
`systemd --user basalt-server.service`.

## Build / test

```sh
make test
```

Rules: pure VerBose, no C shim, no Python; parity gate = differential testing
against the live Python server (token-identical streams); `Long` size tier,
`Integer` index tier.