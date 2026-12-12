#!/usr/bin/env python3
"""Capture the parity corpus's answers from the server at URL into OUTDIR.

Each corpus entry is POSTed to /v1/chat/completions; the status, content
type and whole body land in OUTDIR/<name>.json (streaming answers included
— urllib reads the full SSE body once the server ends it).

    parity/capture.py http://127.0.0.1:8080 /tmp/parity/ref
"""
import json
import os
import sys
import time
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))


def main() -> int:
    if len(sys.argv) < 3:
        print(__doc__)
        return 2
    url, outdir = sys.argv[1], sys.argv[2]
    with open(os.path.join(HERE, "corpus.json"), encoding="utf-8") as f:
        corpus = json.load(f)
    os.makedirs(outdir, exist_ok=True)
    failures = 0
    for entry in corpus:
        name = entry["name"]
        req = json.dumps(entry["request"]).encode()
        request = urllib.request.Request(
            url + "/v1/chat/completions", data=req,
            headers={"Content-Type": "application/json"})
        t0 = time.time()
        try:
            with urllib.request.urlopen(request, timeout=600) as resp:
                body = resp.read()
                status = resp.status
                ctype = resp.headers.get("Content-Type", "")
        except urllib.error.HTTPError as e:
            body = e.read()
            status = e.code
            ctype = e.headers.get("Content-Type", "")
        except OSError as e:
            print(f"{name}: CONNECTION FAILED: {e}")
            failures += 1
            continue
        rec = {
            "name": name,
            "note": entry.get("note", ""),
            "status": status,
            "content_type": ctype,
            "elapsed_s": round(time.time() - t0, 2),
            "body": body.decode("utf-8", "replace"),
        }
        with open(os.path.join(outdir, name + ".json"), "w", encoding="utf-8") as f:
            json.dump(rec, f, ensure_ascii=False, indent=1)
        print(f"{name}: {status} ({rec['elapsed_s']}s, {len(body)} bytes)")
        if status != 200:
            failures += 1
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
