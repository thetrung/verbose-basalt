# Thinking guards — porting the Python serve layer's safety mechanisms

The Python serve layer (Forks/basalt `serve/service.py` `run()` + `serve/config.py`)
carries a stack of guards over the token stream that protect a long agentic
session from a runaway thinking block. On 2026-12-12 a qwen4 session fell into
exactly this failure: ~880 KB of reasoning (17 minutes) repeating
"OK, outputting now. Here goes. Alright, making the calls." without ever
emitting a tool call, ending only at the output cap (stop reason: length);
the retry looped again. Both serve layers showed it because both spawn the
same engine — the guards, not the HTTP layer, are what break the spiral.

verbose-basalt had none of them (chat.vb's header: "Server sampling defaults
and the config MODEL_OPTIONS merge are P0.6; M2 reads the request only").
This document is the port plan; milestones land in order, each with mock
tests green 3x before the commit.

## The Python mechanisms (reference: service.py run(), ~lines 1700-2310)

Per generated token, in order, over the parser/detokenizer state:

1. **Stop ids** — the engine's stop tokens end thinking mid-reply
   (`ended_thinking`): close the block, write the call opening or an answer
   lead, continue. A quote-marker end (`quoted`) continues as text.
2. **Repeated-token breaker** (`--thinking-loop-tokens`, default 256):
   while the parser is in reasoning, count the run of one identical token
   id; at `run_n >= threshold`, at a CLEAN point (no held parser tag buffer,
   no pending detokenizer bytes), end the thinking: write the close tag,
   log `[server] thinking repeated one token N times, ending it`, continue
   the pass so the model answers. 0 = off.
3. **Code-block breaker** (`--thinking-max-codeblocks`, default 0 = off):
   count ``` fences in the reasoning text (a 2-byte carry across token
   boundaries); once `fences/2 >= max` with an even count, at a clean
   point, end the thinking the same way ("completed N code blocks").
4. **Thinking budget** (`reasoning_budget_tokens`, request fields
   `reasoning_budget_tokens` / `thinking_budget_tokens` / llama.cpp's
   `reasoning_budget` / Anthropic's `thinking.budget_tokens`; config
   `reasoning-budget-tokens` as the default): count reasoning tokens; at
   the budget, at a clean point, write the wrap-up
   (`reasoning_wrap_up` = "\n\nI have thought about this long enough; time
   to give my answer.</think>" for qwen4) and continue into the answer.
   `answer_room` (auto = a quarter of the cap, min 512, max half; or fixed;
   0 = none) first lowers the budget so the wrap-up + answer keep room
   (`answer_budget`, `wrap_up_cost`, `wrap_up_fits`); a pass the budget
   caps drains to its own DONE, and `WRAP_SOFT_MAX = 32` tokens of slack
   cover the engine's soft-stop (`stop_soon`) pacing.
5. **force_call_on_reopen** (default off): with tools offered and thinking
   on, a second thinking block that opens with nothing said and no call
   after a first closed block is cut short and the forced call's opening is
   written instead (`reopen_force`, `left_thinking`, `was_thinking`);
   `one_call` then ends the reply after that single forced call.
6. **reasoning_ban** — after a forced close, the thinking-open token ids
   get logit_bias -100 for the rest of the turn (issue #588: the model
   re-opening a thinking block and refilling the window).
7. **answer now** (live): a client signal closes the thinking at its next
   clean point (soft-stop preferred).
8. **Per-phase sampling** (`thinking_temperature` + `think_close` tag):
   the thinking block runs at its own temperature; the close tag ends the
   pass so the answer phase samples at `temperature`.
9. **Grammar guard**: a no-thinking request on a block-thinking model gets
   a think=False grammar; multi-pass grammar scope rides `gprompt=`.
10. **Multi-pass continuation** (the engine side of every wrap): STOP the
    engine (`gen.close()`), feed the written close/wrap-up ids through the
    parser (client sees them), extend the prompt (`prompt + seg + extra`,
    ids path: `GEN <max_new> reply=<n> <ids csv>` — "the ids past it are
    the reply so far"), re-run; the engine resumes from its conversation
    cache (RESUME line, prefix reuse). `reply_at` marks where the reply's
    own tokens begin so the engine takes no turn checkpoint inside it.

## verbose-basalt port — milestones

The engine supervisor (engine.vb) already has what a stop needs: GENT +
pump ticks, `EngStopRequest` (STOP honoured mid-request), DONE/ERR. What is
missing is the guard state, the clean-point APIs, the config knobs, and
(the continuation) the ids path.

- **M1 — loop breakers + circuit close (LANDED).**
  - `TkDetokPending()` (tokenizer.vb): the held incomplete sequence —
    Python's `detok.pending()`.
  - `CQ4StreamHeld()` (qwen4_chat.vb): held parser bytes (tail inside a
    character, a held opener) — Python's `parser.buf`.
  - `TkMarkBytes(slot)` (tokenizer.vb): the 4 mark bytes for a control
    slot, to write the think-close the way the detokenizer would.
  - chat.vb: guard statics + `ChatSetThinkingGuard(loopText, blocksText)`;
    per-request reset in ChatStreamBegin; the run counter and the fence
    counter in ChatStreamFeedRanges (id per range — the range array grows
    to (start, len, id)); the fire condition = Python's (threshold or
    stagnation, post-feed reasoning state, clean point); on fire: log the
    Python line to stdout, `EngStopRequest()`, drop the undrained ring and
    the tick's remaining ranges, feed the think-close mark so the parser
    leaves the thinking, finish the stream with `finish_reason: "length"`
    (Python's no-room wrap reports length too).
  - Knobs read from the config model entry (the server-option words
    config.vb already stores): `thinking-loop-tokens` (default 256),
    `thinking-max-codeblocks` (default 0), wired in main.vb.
  - Divergences (documented, accepted for M1): the batch (non-stream) path
    is not guarded yet (OpenCode streams); the clean-point check sees the
    tick-end detokenizer state instead of the per-token one (a fire can
    slip one 20 ms tick, never missed); stop strings / quotes / stop-ids
    continuations are not ported (the parser holds none of them yet).
  - NOT in M1: the continuation pass. A fired guard ends the request at
    the closed thinking with "length" — the client's agent loop sees a
    fast, honest end instead of a 17-minute spiral. M3 makes it continue.

- **M2 — REVISED: the held-prompt handle protocol (no BPE port) — LANDED.** The
  original plan (server-side TkEncode for the GEN-ids continuation) is
  superseded: the engine already carries the exact mechanism, and its own
  comment cites this use case ("the held prompt of a pass after a
  thinking budget holds the reply before the pass" — request_parse.cpp).
  The protocol (engine source: src/program/serve/protocol.cpp,
  prompt_handles.cpp, request_parse.cpp):
    - `PROMPT <nbytes> [plain=a:b,...][cut=c,...]\n<text>` — the engine
      tokenizes and HOLDS the prompt: answers `PROMPT <handle> <n>`, runs
      nothing. (`PROMPTI <ids csv>` registers ids directly.)
    - `GEN <max_new>[ k=v...] #<handle>` — the held prompt as the request.
    - `GEN <max_new>[ k=v...] #<handle>+<id,id,...>` — held prompt plus
      the ids the request adds after it; what follows the held prompt IS
      the reply so far, and reply=N defaults to the held prompt's size —
      python's reply_at=base_len for free. gprompt=N scopes the grammar
      the same way python's GPROMPT_KEY does.
    - `PFREE <handle>` — frees the held prompt. Handles persist across
      uses (multi-pass accumulates the `+ids`), capped at 64+4*slots
      (oldest evicted), so a request that never frees leaks one.
  What lands in M2: engine.vb's EngRegisterPrompt (the PROMPT line + the
  answer wait), EngGenerateIds (the GEN #handle+csv line with reply/
  gprompt keys), EngFreePrompt (PFREE); mock_engine.vb grows the same
  three (registration answers `PROMPT <h> <n>`, `#h+ids` continuation,
  PFREE) so the pass loop is testable without a GPU; engine tests.
  The wrap-up fixture (M3 needs the budget wrap's ids): computed once
  from the real pack with the python tokenizer (tools/tokenizer.py +
  serve/engine/modelfile.tokenizer_files, recipe in tests/test_guards.vb
  comments): for Qwen4-35B-A3B-NVFP4 the close tag `</think>` is the
  single id 248069, and the wrap-up sentence "\n\nI have thought about
  this long enough; time to give my answer." encodes to
  [271, 40, 599, 3272, 883, 411, 1248, 3213, 26, 854, 310, 2873, 821,
  4087, 13] (round-trip verified). The ids are pack-bound: the runtime
  appends the resolved TkControlId(THINK_CLOSE) and drops the fixture
  sentence ids when it does not match the close id the loaded pack
  resolves (a bare close then, python's looped-wrap shape).
  A full TkEncode stays parked: nothing in the guard work needs it, and
  the handle protocol removes its only caller.

- **M3 — the wrap continuation (pass loop) — LANDED.** chat.vb: the pass
  loop — pass 1 becomes PROMPT + GEN #handle (instead of GENT: the text
  prompt tokenizes once at registration, the handle serves every pass;
  the unset max_tokens' clip settles from the answer's n — python's
  PromptText.settle); on a fire with room left (max_new - n - len(extra)
  >= 1, python's check): STOP, capture the pass's seg ids (the ChatTokCb
  accumulator — the engine's own picks, no re-encode), build the extra ids
  (looped: the close id alone; budget: the fixture sentence ids + close id,
  dropped for the bare close when the pack does not resolve the fixture's
  guard id 248069 or wrap_up_fits fails), feed the extra TEXT through the
  parser (the client sees the wrap as the thinking's tail), then GEN
  #handle + the cumulative seg+extra ids as the next pass — the engine
  continues the reply from the held prompt (reply=N default) and the model
  ANSWERS or CALLS instead of the stream ending. No room: python's break —
  the stream ends "length", nothing written, nothing logged (the GENT
  fallback — registration failed — keeps the M1 circuit close). PFREE at
  the request's end (ChatStreamEnd). Multi-pass: the loop repeats (the
  handle persists; the +ids accumulate like python's prompt + seg + extra;
  the budget turns off after its wrap — python: budget = None).
  ChatGuardFire replaces ChatGuardStop: the log line is python's shape and
  rides where python's does (the wrap logs after the room check, inside
  ChatWrapContinue; the no-room break is silent); a per-pass gate
  (g_grPassStopped) lets the continuation pass drain again while
  g_grFired stays the request-level fact; the finish word follows
  g_stEndedOnFire (ended on a fire that did not continue: "length"; else
  the last DONE's), and the completion count is every pass's tokens
  (python's n). ChatResolveBudget now subtracts the wrap-up's cost when it
  fits (python's answer_budget). Tests: the breakers wrap and the
  continuation answers (finish "stop", the GEN-id wire's +csv asserted
  through the mock's echo), the no-room budget closes at "length", 9/9 +
  full suite 10/10 three consecutive runs.
  Divergences (accepted, documented): seg may carry up to one pump tick's
  ids past python's break point (the drain batches; python breaks per
  token) — they are real engine picks, continuation-safe; g_stGenN counts
  the ring ids dropped at the fire too (python excludes unread pipe
  tokens); stop ids count toward n (python subtracts the trailing one);
  no stop_soon/WRAP_SOFT_MAX pacing (the budget fires at the clean point
  instead of capping the pass); an engine restart mid-request loses the
  held prompt — the request ends on the engine's "the held prompt is
  gone" ERR (python's batch wrapper re-holds; the solo path re-sends the
  full prompt instead).

- **M4 — budget, answer room, reopen, phases.**
  - **M4a — budget enforcement LANDED (interim).** chat.vb resolves each
    request's thinking budget (python's reasoning_budget: the request's
    field wins — reasoning_budget_tokens / thinking_budget_tokens /
    llama.cpp's reasoning_budget / Anthropic's thinking.budget_tokens, a
    whole float is its integer, an explicit non-positive opts out; the
    config default fills in; answer_budget's room cap keeps the answer
    its share — ANSWER_ROOM_MIN_CAP 32, ANSWER_RESERVE_MIN 512, a quarter
    of the cap at most half), counts the post-feed reasoning tokens
    (python's thought), and at the budget fires the M1 stop: log
    "[server] thinking budget reached (N tokens), ending it", STOP,
    think-close, finish "length". The knob: ChatSetThinkingBudget from
    the config's reasoning-budget-tokens (32768 in the deployment's
    basalt_config.json — the same file the python layer reads). Divergences
    until M3: the fire is the circuit close, not python's wrap-up text +
    continuation pass (the room cap therefore costs no wrap-up yet); the
    room-cap log names "auto" (the answer-room knob itself is M4b).
    Tests: the budget fires, the request field wins, zero is no cap.
  - **M4b — LANDED (the qwen4-relevant parts).**
    - answer-room knob: ChatSetAnswerRoom ("auto" = a quarter, min 512, at
      most half; a whole number N = min(N, cap - 1); 0 = none — python's
      answer_reserve); ChatResolveBudget and ChatWrapUpFits take the
      reserve from it; the budget log names the mode (python prints the
      option itself). Fed from the config's answer-room word and the CLI.
    - thinking_temperature phase sampling: the request's field rides the
      wire as think_temp + think_close (the close tag's live TkControlId —
      the engine's phase machine samples at think_temp inside the block and
      ends the pass on the close tag; qwen4exp implements it:
      decode/verify/sampling.cpp). The pass words are chosen per pass: a
      pass starting inside the thinking carries the think keys, the answer
      phase drops them (python's in_thinking/phase_thinking + the key
      strip). python's resumed shape lands: a phase pass that ends with the
      parser out of the thinking and room left continues on the base words
      (the seg rides the cumulative reply; no extra ids, no log).
      Divergences: temperature is not rewritten to think_temp on the wire
      (the engine's phase machine switches on think_temp itself);
      think_close_seq stays parked (qwen4's close is the single special
      token the id names); a non-number/negative thinking_temperature is
      ignored (python's validation refuses the request); no stop_soon
      pacing (the engine's close-tag stop ends the pass itself).
    - CLI flags alongside the config keys (python's server options):
      --thinking-loop-tokens/--thinking-max-codeblocks/--reasoning-
      budget-tokens/--answer-room/--force-call-on-reopen on the serve
      command line, validated (whole numbers >= 0; auto), command line
      beating the config (python: file words then cli words).
      --force-call-on-reopen is accepted and inert (see below).
    - The server-option ride FIXED: the config's non-engine words
      (--thinking-loop-tokens & co.) no longer ride the engine argv —
      python's split is argparse's (a word the server parses is its own),
      and the engine treats an unknown flag as an ERROR (arguments.cpp),
      so the ride would have refused the start on the deployment's config.
    - NOT ported, with reasons (all block-dialect or plumbing-bound):
      force_call_on_reopen + the forced-call opening + one_call (qwen4's
      thinks_in_blocks is False and forced_call_ends_reply is False — the
      mechanism never fires; verbose-basalt also has no forced-call
      machinery yet); reasoning_ban (qwen4's is "" — the bias plumbing has
      no caller); the grammar guard (needs request grammar specs, which
      verbose-basalt has no plumbing for; gprompt= rides EngIdOpts when it
      comes); the batch (non-stream) path guards (the batch path has no
      per-token parser to gate — OpenCode streams; restructuring it is
      P0.6+ work); answer-now (live registry), quoted-marker and
      stop-id continuations (the parser holds no stop strings yet, M1's
      documented gap).
    - Tests: the phase words on the wire (the mock's genid_sam echo), the
      phase resume, the answer-room cap moving the budget fire (fixed 30
      vs auto over a cap of 40), the CLI validation; guards 12/12, full
      suite 10/10 three consecutive runs.

- **M5 — the content-aware loop detector (a verbose-basalt addition; python
  has NO phrase-level counterpart — its "ngram" hits are the engine KV-cache
  table).** The run breaker only sees ONE token repeated, so a phrase spiral
  ("OK, outputting now. Here goes." over and over) resets it and only the
  budget catches it — after burning the whole budget. M5 watches the token
  stream itself: a ring of the last 512 ids (g_lpWin, logical position k at
  k mod 512, g_lpCount counting every id pushed this request) and, after each
  fed id, a backward block self-match — how many earlier blocks equal the
  block of the last g_lpBlock ids. At g_lpMin (2) earlier repeats — the block
  seen three times over — at a clean point (no held parser bytes, no pending
  detok bytes), the reply is stuck in a loop. It runs in BOTH phases (the
  existing breakers only run while the parser is in reasoning): in the
  thinking it fires the M3 wrap (ChatGuardFire — the model answers); in the
  answer (no thinking left to close) ChatAnswerLoopStop stops the engine,
  drops the undrained ring and ends the stream at "length" (python's answer
  phase is unguarded — this is the addition). The ring is per generation
  segment: a new pass (a wrap's continuation, or the answer after a natural
  close) starts a fresh ring, so the previous segment's tokens never count
  against it. The knob: thinking-loop-block (the repeating block's length in
  ids, default 16, 0 = off) + the CLI --thinking-loop-block N; the repeat
  count (g_lpMin) is fixed at 2 for now. ChatSetLoopBlock sets it. Tests: the
  thinking wrap and the answer stop (a 4-id block scripted three times over),
  off means not cut, a non-repeating reply left alone; guards 16/16, full
  suite 10/10 three consecutive runs.

## Config surface (python parity)

| key (model entry)                | default | milestone |
|----------------------------------|---------|-----------|
| thinking-loop-tokens             | 256     | M1        |
| thinking-max-codeblocks          | 0 (off)| M1        |
| thinking-loop-block              | 16      | M5        |
| reasoning-budget-tokens          | 0 (none)| M4        |
| answer-room                      | auto    | M4        |
| force-call-on-reopen (CLI only)  | off     | M4 (accepted, inert: qwen4) |
| temperature/top-p/top-k/min-p/penalties/seed (sampling defaults) | model file | P0.6 (separate) |

0 = off everywhere it means off; negative values clamp to 0.