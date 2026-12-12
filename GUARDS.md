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

- **M2 — BPE encode (TkEncode).** The continuation needs the ids path:
  `GEN <max_new> reply=<n> <ids csv>` with the prompt's ids + the reply's
  ids + the written extra. verbose-basalt deliberately has no encoder
  (the engine tokenizes GENT text); the ids path needs one: vocab.json +
  merges.txt (already in the pack, already loaded for detok), qwen4's
  pre-tokenizer, special tag text -> control ids, cut-aware segment
  encoding (tokenization restarts at every cut). Golden fixtures: encode
  the parity corpus with the Python tokenizer, compare id-for-id.

- **M3 — the wrap continuation.** engine.vb: the GEN ids line + `reply=`
  (and `gprompt=`) keys. chat.vb/main.vb: the pass loop — after a fire or
  a budget wrap, feed the extra text through the parser (events to the
  client), extend the prompt, re-run until a pass ends without a wrap.
  `reasoning_wrap_up` for the budget case; room checks
  (`wrap_up_fits`, WRAP_SOFT_MAX) and the soft-stop pacing.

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
  - **M4b — still open:** `force_call_on_reopen` + the forced-call opening
    + `one_call`; `reasoning_ban` via the bias key; `thinking_temperature`
    phase sampling; the grammar guard; CLI flags alongside the config
    keys; the batch (non-stream) path guards; the answer-room knob.

## Config surface (python parity)

| key (model entry)                | default | milestone |
|----------------------------------|---------|-----------|
| thinking-loop-tokens             | 256     | M1        |
| thinking-max-codeblocks          | 0 (off)| M1        |
| reasoning-budget-tokens          | 0 (none)| M4        |
| answer-room                      | auto    | M4        |
| force-call-on-reopen (CLI only)  | off     | M4        |
| temperature/top-p/top-k/min-p/penalties/seed (sampling defaults) | model file | P0.6 (separate) |

0 = off everywhere it means off; negative values clamp to 0.