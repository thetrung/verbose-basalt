' verbose-basalt: engine supervisor for the Basalt C++/CUDA engine (skeleton)
'
' The Basalt engine (Forks/basalt/bin/basalt --serve) is driven over a
' line protocol on stdin/stdout (observed in Forks/basalt/serve/engine/process.py):
'   engine stdout:  "INFO k=v ..." lines, then "READY <ctx> [stop]"
'                   per-request frames, "DONE ..." figures at request end
'   engine stderr:  free-form log lines (timestamped into engine.log by the server)
'   server -> engine: request commands on stdin
'   control:        STATS queries, sleep/wake, unload
'
' Module plan (BASALT_VERBOSE_REWRITE.md P0):
'   engine.vb  — ProcessEngine: fork/exec the engine, stdin writer, stdout
'                line reader, stderr pump thread, protocol state machine
'   config.vb  — basalt_config.json (std/json) -> engine flag mapping
'   qwen4.vb   — qwen4 tokenizer + chat encoder (P0.4; from the pack sections)
'   api.vb     — OpenAI/Anthropic request handling on top of verbose-http
'   main.vb    — CLI: `verbose-basalt serve --config basalt_config.json`

Public Static BASALT_SERVE_VERSION As Long = 0 ' skeleton placeholder