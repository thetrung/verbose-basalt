# verbose-basalt — State Log

Compacted + synced 2026-12-13 from ~/Documents/BASALT_VERBOSE_REWRITE.md
(rewrite proposal + swap runbook + attempt log). The engine (C++/CUDA
bin/basalt) is NOT a rewrite target — this tracks the serve layer only.
GUARDS.md is the authoritative thinking-guard port plan.

## The rewrite (proposal, sessions of 2026-12-11/12)

- [x] Scope: one static VerBose binary replacing the Python serve layer
  (23,678 LOC + 34,651 tests, 177 files); qwen4 first; OpenAI/Anthropic
  API + engine line protocol unchanged; web UI assets reused verbatim.
- [x] Phasing: P0.1 verbose-http → P0.2 engine.vb → P0.3 config.vb →
  P0.4 tokenizer.vb + qwen4_chat.vb → P0.5 request.vb → P0.6 main.vb;
  P1 parity extras, P2 UI/observability, P3 multi-model. MVP est.
  31-48 person-days; full parity 70-100.
- [x] Honest framing: decode/prefill tok/s is engine-bound (unchanged);
  wins = per-request CPU overhead, tokenization, startup, footprint,
  deployment (1 binary + engine vs Python tree + 9 libs + uv).

## Production swap (runbook + four attempts, 2026-12-12)

- [x] Artifacts (~/.config/verbose-basalt/): serve.json, swap.sh
  (detached + auto-rollback, hardened after the dying-socket race),
  rollback.sh (manual, one command).
- [x] Attempt 1: real bugs fixed — verbose-http connection buffer after
  head parse (8938435), ServeChat fixed 8 MiB arena OOM (245715a), mock
  engine >64 KiB deadlock (245715a).
- [x] Attempt 2: vb innocent — swap.sh killed a healthy startup (python's
  DYING listen socket accepted the connect ~5 ms post-SIGKILL). Hardened:
  MainPID-streak death watch, /v1/models polled to a real 200+qwen4.
- [x] Attempt 3: arena OOM on a real tool-call turn (args temp arena
  fixed 256 KiB) — fixed bbc5d87 (arenas scale with input; CQ4ParseReply
  grows off the reply); regression tests pin both shapes.
- [x] Window 2→3: streamed tool-call schema bug — ChatToolDelta rode
  arguments RAW into the delta (client schema mandates a string) — fixed
  8eed068 (escaped arguments + buffer count off escaped length).
- [x] Attempt 4 (11:34): SWAP COMPLETE — vb bound after ~25 s warm load,
  all three verifications passed; live 363K-token turn served (362047
  reused + 1464 read, 3606 generated @ 123 t/s), streamed tool calls
  accepted by opencode, no OOM.

## Differential parity gate (window 3 redefinition)

- [x] VerBose matches Python on every deterministic surface (status, SSE
  framing, chunk schema, finish_reason, prompt_tokens, tool-call shape,
  usage accounting, reasoning_tokens counting); text divergence at the
  reference's own noise floor (GPU not bit-reproducible under speculative
  decoding — token-exact parity physically impossible on this box).
  Pushed: b785822 (stop-token suppression + reasoning count), 0742a8e
  (finish-chunk usage placement).

## Guards + observability + journal (2026-12-12 night; GUARDS.md = plan)

- [x] M1 f281a87 → M2 331480f (held-prompt handle protocol) → M3
  42b5a78 → M4a+M4b eefcc2c (answer-room knob, thinking_temperature
  phases, CLI knobs, server-option ride fix); block-dialect items
  documented NOT ported (qwen4-inert).
- [x] Observability 4500b29: PROMPT ERR mirror, registration-fallback rc
  note, request-ended rc+ERR note.
- [x] Serve journal a445544: every note mirrored timestamped to
  ~/.cache/verbose-basalt/serve.log (append-only, unbuffered;
  VbJournalInit at ServeMain top; test suites never open it).
- [x] Ultimate windows: test4 (smoke/guard/big512 PASS; big1m engine
  context_kv_room ceiling) + test5 post-migration (all green, 1M PASS).

## std migration (2026-12-13; verbose-lang v0.16.0 prerequisites)

- [x] dfc4acb: every raw libc surface onto std — engine.vb (IoFd*/
  IoPollSet/IoPollWait/TimeMonoMs/TimeSleepUs/StrLen/ProcChdir; five
  hand-rolled partial-write loops → IoFdWriteAll; pollfd byte-pokes →
  IoPollSet), chat.vb (journal/urandom → IoFd*, ChatNow → TimeNow),
  config.vb (GetEnv/IoPoll*/IoFd*), main.vb (GetEnv/TimeNow), tests+mock
  (SetEnv/UnsetEnv/IoFd*/IoPoll*/TimeSleepUs/StrLen/ProcGetPid; mock
  recipe passes INCS). Net 182+/258−. One behavior change: spawn chdir
  failure now _exit(127) instead of execing in an unknown cwd.
- [x] ef5dedd: snprintf gone — CfgErr onto std/strings {} templates
  (StrFmt1/2 + IntToStr, throwaway arenas, five helpers by arg shape,
  19 sites, messages byte-identical).
- [x] 10/10 suites ×3 per milestone.

## The 1M push + KV decision (2026-12-13)

- [x] big1m root cause: engine-side context_kv_room (int8 +5550 MiB
  elastic KV starves the expert cache below its 461-slot floor on the
  16 GB card) — NOT a vb bug. ~520K = int8 practical ceiling.
- [x] nvfp4 KV (half of int8's memory) → 1M PROVEN: ultimate window
  01:05-01:12 all green — smoke 5/5, guard 6/6, big512 7/7, big1m 6/6
  (1,005,801 tokens cold-prefilled 215.5 s = 4668 tok/s, 432 generated
  @ 89.3 tok/s, model self-closed thinking 214 < 256).
- [x] User decision: nvfp4 + 1M everywhere (long unattended sessions +
  big codebases; no mid-stream ceiling death). Applied: basalt_config
  .json + serve.json both kv nvfp4, max-context 1048576, reasoning-
  budget-tokens 32768 — all five substantive fields verified equal.
- [x] 2026-12-13 morning swap saga: user's 07:09 swap re-run hit
  serve.json's stale 512K cap → context_overflow on their 680K request
  (serve.log caught both attempts — the journal's first real debugging
  win) → rollback → 08:08 swap re-run (serve.json fixed to 1M) → vb
  serving → 08:21 scheduled restart loaded nvfp4 + budget. Live now:
  vb serve + engine --kv nvfp4 --max-context 1048576 --grammar on,
  :8080 healthy, test completion verified.

## VRAM wall root cause + 512K cap (2026-12-13, post-incident)

- [x] 550K+ hang root-caused: NOT vb, NOT the python guard — an engine /
  hardware-level VRAM wall (same binary on both stacks). Evidence: at
  551K-token reads the engine needs 6.74 GiB prefill buffers with only
  0.79 GiB VRAM free; 556411 tokens still completed (slow, 98 s) but
  559904+ prompts were cancelled with 0 generated (STOP/stdin_lost path —
  request_restore.cpp / protocol.cpp:419).
- [x] Arithmetic (user-confirmed): weights alone = 19.6 GiB (13.6 GPU +
  6.0 RAM — don't fit 16 GiB); GPU weights + KV@1M (7.2 GiB nvfp4) =
  20.8 GiB before buffers; demand @559K ≈ 24.2 GiB vs 15.9 GiB card.
  16 GiB holds ~559K max; 1M needs ≥24 GB VRAM.
- [x] VRAM-flat/RAM-rising during load explained: engine absorbs pressure
  via RAM offload (elastic KV backing, CPU expert swaps) while VRAM stays
  pegged at its ceiling; the wall is VRAM-bound prefill read buffers,
  which offloading cannot fix.
- [x] Decision: cap context at 512 Ki + output 256 Ki. basalt_config.json
  + serve.json max-context 524288; opencode.json basalt limit context
  524288 / output 262144 (was 256000 decimal — binary convention chosen,
  flagged to user; applies on opencode restart). Applied on the 11:57
  post-reboot unit start: engine argv --kv nvfp4 --max-context 524288,
  health max_context 524288. tg=X/256000 mystery resolved: the
  denominator = request max_tokens = opencode's limit.output.
- [x] Guard scope restated: the thinking guard contains single episodes,
  not the recurring 550K+ loop; the cap keeps sessions out of the loop
  zone entirely.

## Loop cure + arena-OOM fix + 512K revert (2026-12-13 night)

- [x] Penalty adopted as the loop cure: repetition-penalty 1.01 +
  penalty-last-n 512 in BOTH configs (correct key repetition-penalty —
  sampling params, not engine CLI flags; opencode sends no temperature
  so config applies; temp=1.0, no greedy-exemption edge). Quality
  validated: 98-task run #2 (python, penalties on) 86/97 = 88.7% ≈
  Dec-9 baseline 87/98 = 88.8% — no measurable cost.
- [x] INCIDENT abc338_f (98-task run #1 on vb): a 300 s degenerate reply
  overflowed the 1 MiB parse arena (x8+256K growth never fired — text
  stayed ≤ ~98 KB) and the runtime EXITS on arena OOM (every IsNull
  guard is dead code); server died, tasks 80-97 died with it. Valid
  portion 72/78 = 92.3%. Third instance of the class (245715a, bbc5d87).
- [x] FIX e89336b: ArenaRemaining capacity guards before every unbounded
  parse allocation (CQ4PCopyN / CQ4PUnmark / tool-call concat) — a
  degenerate reply now fails the REQUEST, not the server; pre-size raised
  x8+256K → x16+512K; incident comments at each site per the quirk rule.
  Tests 10/10 ×3. Residual exposure documented in-code: std JsonParse
  internals still allocate unguarded until verbose-lang TryArenaAlloc.
- [x] VERIFIED live, two windows: abc338_f rerun survived the exact crash
  conditions; then the all-29-failed-task union rerun (11 python fails +
  19 crash victims + vb-only fails) — 21/29 pass, server survived two
  300 s loops + a 255 s long gen, zero OOM. 8 genuine fails remain:
  abc310_d abc326_d abc328_b abc328_e abc333_b abc338_f abc343_e
  abc343_a. Mixed-run vb-stack ≈ 90/97 = 92.8% (single-run variance
  caveat) vs w3 91/98 = 92.9%, Dec-9 qwen4 87/98 = 88.8%.
- [x] Config dance closed: the penalty-era 1M reset re-confirmed the
  559K wall → ALL settings pushed back to 524288 (serve.json;
  basalt_config d52b4d0e9 gitea; opencode.json limit 524288/262144,
  hot-reloaded via config.updated). Penalty KEPT everywhere —
  orthogonal to context size. 512K sits entirely inside the safe zone.
- [x] 512K APPLIED: restart fired 22:51:43, healthy again 22:52:26 with
  max_context 524288 verified on /health. (The first attempt had NOT
  died — a mid-restart check misread it; the idempotent second arm
  confirmed "already 524288" and no-oped at 22:56.)

## Current state (2026-12-13 23:10)

- Production :8080 = PYTHON serve (rollback ~21:00 after the arena
  crash), engine v0.7.3 via uv, kv nvfp4, penalties active (journal
  startup line: rep=1.01 penalty_last_n=512), budget 32768, spec=8,
  ~125-135 t/s. Running process also at 524288 (restart applied
  22:52:26) — config files and live server fully synced on 512K.
- vb = STANDBY, now carrying the arena fix (e89336b) verified live
  twice. swap.sh / rollback.sh in ~/.config/verbose-basalt/. Bundle
  repacked 2026-12-13 (zstd -19, 458 MB) + filebrowser /models/ synced
  (479,611,697 B TUS-verified); old kept as .old-bundle-backup.
- Incident preserved: 10:37-10:51 550K+ thinking-loop limbo (guard
  wrapped single episodes only; rollback ~10:55). Lesson stands: the
  model loops at 550K+ on ANY serve layer — keep sessions below ~500K.
- Suite: 10/10 ×3 green at e89336b. Binary rebuilt on verbose-lang
  v0.16.0 compiler.

## P0.6 server sampling-merge (2026-12-14 01:23 UTC+7)

- [x] vb serve now applies the config's model-entry sampling defaults
  (temperature, top-p, top-k, min-p, the three penalties, penalty-last-n,
  seed) under each request: request wins, a greedy request (temp 0) drops
  the defaults' penalties (python service.py with_defaults / GREEDY_DROPS),
  penalty_last_n rides the effective penalties else 64. config.vb stores
  them typed + accessors; main.vb pushes into chat.vb; ChatSamplingWords
  merges. Mock echoes the sampling words (gent_samw) so the merge is
  asserted on the wire. Suite 10/10 ×3 green. NOT yet live: the running
  :8080 vb serve is the pre-merge binary — a restart picks it up.

## Bonsai-2.5 Q2_0 CUDA kernel (2026-12-15; full state: see SESSION_STATES)

Full up-to-date state (incl. 2026-12-16):
`~/Documents/bonsai-2.5/SESSION_STATES/2026-12-16_bonsai-q2-0-basalt-port.md`
(read that file first when resuming; this section is a pointer, not the
source of truth).

- [x] Goal: run bonsai-2.5 (dense 27B, ternary PTQ1_0/Q2_0) on basalt's
  dense path with continuous batching. Preserve 6.23 GB footprint (fits
  16 GB RTX 5060 Ti with KV).
- [x] Architecture: new Format::Q2_0 in window_gemm, CUDA kernel
  dequantizes 18-byte blocks (fp16 scale + 16 code bytes) in-register,
  maps codes {0,1,2,3} → {-1,0,+1,+2}, runs mma m16n8k16 against bf16
  activations. Weights are Hadamard-folded (W_f = W·D·H, block-1024
  Walsh-Hadamard, ±1 signs) — the runtime must apply D then H to each
  linear's input; the embedding needs the inverse (H then D) at load.
- [x] Conversion pipeline fixed (prism prefix, type 143 → Q2_0, regex
  module) and pack converted to /tmp/bonsai-2.5.basalt (7.443 GiB,
  BASALTMF format — NOT GGUF).
- [x] 2026-12-16: Q2_0 K-dim verification resolved — all 402 Q2_0 tensors
  have K ∈ {5120, 6144, 17408}, every one a multiple of 512, so the
  CH=512 kernel chunk size is valid for the whole model (CB=144, P=9,
  16-byte-aligned staging).
- [ ] Kernel bugs diagnosed but not yet fixed: (1) staging drops 4
  bytes/row at CH=128 (CB=36 not 16-aligned) — fixed by CH=512;
  (2) dequant reads linearly while staging swizzles (swz() must return 0
  for Q2_0); (3) mma mapping ignores thread column c (code byte is 4c+s,
  not s). Correct a0–a3 mapping derived and cross-checked vs the Q8
  branch (in the session state file).
- [ ] Q2_0 kernel is dead code: window_gemm_q2_0.cu is NOT in
  CMakeLists.txt (window_gemm lib = window_gemm.cu/_f8.cu/_nvfp4.cu only)
  and kernel_for() has no Q2_0 case (falls through to NVFP4). Never
  runtime-compiled.
- [ ] Open: CMake + kernel_for wiring, build, Hadamard metadata parse in
  qwen35 adapter plan_load, transform kernel (D + block-1024 Walsh-
  Hadamard) hooked into wnorm/wact, embedding dequant+inverse → BF16 at
  load, set_gdn_v_perm for ssm_out, then run + benchmark vs llama.cpp.
- Note: all basalt changes uncommitted (8 modified + window_gemm_q2_0.cu
  untracked); do not push without approval. Do NOT restart the :8080
  llama-server (it serves the active session). GGUF toolchain for
  extracting/merging/modifying bonsai GGUFs:
  ~/Documents/bonsai-2.5/QLoRA/scripts/ (lattice_merge.py, exporter.py,
  parse_gguf.py, dump_gguf_meta*.py, extract_meta2.py, …).

## Open items

- vb production re-swap gate: P1 parity (parking, sleep/wake, slots,
  elastic-KV coordination) + guard improvements (loop-pattern detection,
  not budget-only; budget tuning for long-context sessions) + a 550K+
  stress retest. The arena-OOM crash class is FIXED + verified live
  (e89336b) — no longer a gate blocker. Until then: keep sessions below
  ~500K (the model's loop zone) on ANY layer.
- [x] 98-task benchmark vs nvfp4 KV: DONE 2026-12-13 — 86/97 = 88.7%
  with penalties (python, clean run); mixed vb rerun ≈ 92.8%; Dec-11
  int8 baseline was 90/97 @ 262K. Results: QLoRA/baselines/
  baseline_api_nvfp4_reppen_98_py.json + rerun_29failed_vbfixed_98.json.
- M2: verbose-lang TryArenaAlloc builtin — arena OOM should return null
  instead of exiting the process; until then std JsonParse internals
  remain an unguarded OOM-exit surface inside vb.
- Loop-disease investigation: 300 s answer-phase loops survive the
  rep-penalty (abc338_f, abc328_e; abc343_e slow-miss 255 s). User
  hypothesis: "something hidden inside the model auto-triggers it" —
  GGUF header inspection done 2026-12-14 (Qwen4-35B-A3B-NVFP4.basalt):
  the header carries general.sampling.temp=1.0, top_p=0.95,
  top_k=20 — the model's documented thinking-mode defaults (identical
  to the GSQ-RCO GGUF header), applied per-request via
  serve/engine/modelfile.py sampling_defaults(); no chat_template in
  the header (chat protocol qwen4, applied by the server), EOS is the
  standard <|eot|> (248046). No hidden or non-standard sampling
  defaults found — the loop is not triggered by embedded model
  defaults. Next: loop-pattern detection guards + 550K+ stress retest.
- Docs + wiki resync (verbose-lang TODO); verbose-http + ecosystem
  repos std/syntax refactor.
- Style-level lint pass idea (parser accepts-but-suspect findings).
- Known divergences at swap time (documented): no /v1/responses; finish
  chunk has no "timings"; cached_tokens always 0 (REUSED line not
  ported); tool calls stream as one whole chunk at close; engine failure
  mid-reply closes without a finish chunk.
