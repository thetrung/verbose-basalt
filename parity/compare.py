#!/usr/bin/env python3
"""Compare two captured parity directories semantically.

    parity/compare.py /tmp/parity/ref /tmp/parity/cand

What the differential gate reads (BASALT_VERBOSE_REWRITE.md §5): the same
prompt must produce the same tokens. The answer's tokens arrive as text
deltas, so the comparison is on the answer's CONTENT:

- non-streaming: message.content / message.reasoning_content /
  message.tool_calls (name + arguments as PARSED json — VerBose
  re-serializes the arguments python-style, byte text may differ while the
  value matches) + finish_reason.
- streaming: the deltas JOINED (content, reasoning_content, tool-call
  pieces merged by index), plus the finish chunk's finish_reason.
- usage counts (prompt_tokens / completion_tokens) must match: same
  tokenizer, same answer length.
- ignored: id / created / model / timings / logprobs (timestamps and
  random ids differ by construction).

Exit 0 when every case matches, 1 otherwise (each diverged case names its
first differing field).
"""
import json
import os
import sys


def load_capture(dirpath, name):
    path = os.path.join(dirpath, name + ".json")
    if not os.path.exists(path):
        return None
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def parse_answer(rec):
    """One capture record -> the comparable answer dict (or an error note)."""
    if rec is None:
        return None
    if rec["status"] != 200:
        return {"error": {"status": rec["status"], "body": rec["body"][:400]}}
    body = rec["body"]
    ctype = rec.get("content_type", "")
    if "text/event-stream" in ctype:
        return parse_sse(body)
    try:
        obj = json.loads(body)
    except ValueError as e:
        return {"error": {"unparsable": str(e), "body": body[:400]}}
    choice = obj["choices"][0]
    msg = choice["message"]
    return {
        "content": msg.get("content"),
        "reasoning": msg.get("reasoning_content"),
        "tool_calls": norm_calls(msg.get("tool_calls")),
        "finish": choice.get("finish_reason"),
        "usage": norm_usage(obj.get("usage")),
    }


def parse_sse(body):
    """The chunk sequence joined: content/reasoning deltas concatenated,
    tool-call pieces merged by index, the finish chunk's reason + usage."""
    content = []
    reasoning = []
    calls = {}          # index -> {"id":..., "name":..., "args": [...]}
    order = []
    finish = None
    usage = None
    for line in body.splitlines():
        if not line.startswith("data: "):
            continue
        payload = line[len("data: "):]
        if payload == "[DONE]":
            break
        try:
            chunk = json.loads(payload)
        except ValueError:
            return {"error": {"unparsable_chunk": payload[:200]}}
        for choice in chunk.get("choices") or []:
            delta = choice.get("delta") or {}
            if "content" in delta and delta["content"]:
                content.append(delta["content"])
            if "reasoning_content" in delta and delta["reasoning_content"]:
                reasoning.append(delta["reasoning_content"])
            for tc in delta.get("tool_calls") or []:
                idx = tc.get("index", len(calls))
                if idx not in calls:
                    calls[idx] = {"id": tc.get("id"), "name": "", "args": []}
                    order.append(idx)
                cur = calls[idx]
                if tc.get("id"):
                    cur["id"] = tc["id"]
                fn = tc.get("function") or {}
                cur["name"] += fn.get("name") or ""
                cur["args"].append(fn.get("arguments") or "")
            if choice.get("finish_reason"):
                finish = choice["finish_reason"]
        if "usage" in chunk and chunk.get("usage"):
            usage = chunk["usage"]
    call_list = []
    for idx in order:
        cur = calls[idx]
        raw = "".join(cur["args"])
        try:
            args = json.loads(raw)
        except ValueError:
            args = {"__raw__": raw}
        call_list.append({"id": cur["id"], "name": cur["name"], "arguments": args})
    return {
        "content": "".join(content) or None,
        "reasoning": "".join(reasoning) or None,
        "tool_calls": call_list or None,
        "finish": finish,
        "usage": norm_usage(usage),
    }


def norm_calls(calls):
    if not calls:
        return None
    out = []
    for c in calls:
        fn = c.get("function") or {}
        args = fn.get("arguments")
        if isinstance(args, str):
            try:
                args = json.loads(args)
            except ValueError:
                args = {"__raw__": args}
        out.append({"id": c.get("id"), "name": fn.get("name"), "arguments": args})
    return out


def norm_usage(usage):
    if not usage:
        return None
    return {
        "prompt_tokens": usage.get("prompt_tokens"),
        "completion_tokens": usage.get("completion_tokens"),
    }


def diff_answer(a, b, path=""):
    """First difference between two parsed answers, or None."""
    if a is None or b is None:
        return f"{path or 'case'}: missing capture on one side"
    if "error" in a or "error" in b:
        if a != b:
            return f"{path or 'case'}: errors differ: {a.get('error')} vs {b.get('error')}"
        return None
    for key in ("content", "reasoning", "finish"):
        if a.get(key) != b.get(key):
            return (f"{path or 'case'}.{key}: "
                    f"{json.dumps(a.get(key), ensure_ascii=False)[:200]} vs "
                    f"{json.dumps(b.get(key), ensure_ascii=False)[:200]}")
    ca, cb = a.get("tool_calls"), b.get("tool_calls")
    if (ca is None) != (cb is None):
        return f"{path or 'case'}.tool_calls: presence differs ({ca is not None} vs {cb is not None})"
    if ca:
        if len(ca) != len(cb):
            return f"{path or 'case'}.tool_calls: count {len(ca)} vs {len(cb)}"
        for i, (x, y) in enumerate(zip(ca, cb)):
            if x.get("name") != y.get("name"):
                return f"{path or 'case'}.tool_calls[{i}].name: {x.get('name')!r} vs {y.get('name')!r}"
            if x.get("arguments") != y.get("arguments"):
                return (f"{path or 'case'}.tool_calls[{i}].arguments: "
                        f"{json.dumps(x.get('arguments'))[:200]} vs {json.dumps(y.get('arguments'))[:200]}")
    ua, ub = a.get("usage"), b.get("usage")
    if ua != ub:
        return f"{path or 'case'}.usage: {ua} vs {ub}"
    return None


def main() -> int:
    if len(sys.argv) < 3:
        print(__doc__)
        return 2
    refdir, candir = sys.argv[1], sys.argv[2]
    with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "corpus.json"), encoding="utf-8") as f:
        corpus = json.load(f)
    matched = diverged = missing = 0
    for entry in corpus:
        name = entry["name"]
        a = parse_answer(load_capture(refdir, name))
        b = parse_answer(load_capture(candir, name))
        if load_capture(refdir, name) is None or load_capture(candir, name) is None:
            print(f"[MISSING] {name}")
            missing += 1
            continue
        d = diff_answer(a, b, name)
        if d is None:
            print(f"[MATCH]    {name}")
            matched += 1
        else:
            print(f"[DIVERGED] {d}")
            diverged += 1
    print(f"\n{matched} matched, {diverged} diverged, {missing} missing")
    return 1 if (diverged or missing) else 0


if __name__ == "__main__":
    sys.exit(main())
