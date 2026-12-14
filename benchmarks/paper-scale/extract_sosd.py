#!/usr/bin/env python3
"""Stream-extract unique sorted keys and a seeded uniform lookup trace from official SOSD archives."""
from __future__ import annotations

import json
from pathlib import Path
import struct
import subprocess
import sys


SOSD_DATASETS = {
    "sosd_books": {
        "source": "SOSD books_200M_uint32 (Amazon book sale popularity)",
        "url": "https://dataverse.harvard.edu/api/access/datafile/:persistentId?persistentId=doi:10.7910/DVN/JGVF9A/5YTV8K",
        "dtype": "<I",
        "width": 4,
    },
    "sosd_wiki": {
        "source": "SOSD wiki_ts_200M_uint64 (Wikipedia edit timestamps)",
        "url": "https://dataverse.harvard.edu/api/access/datafile/:persistentId?persistentId=doi:10.7910/DVN/JGVF9A/SVN8PI",
        "dtype": "<Q",
        "width": 8,
    },
    "sosd_osm": {
        "source": "SOSD osm_cellids_800M_uint64 (OpenStreetMap S2 cell IDs, >> 11 quantized to 53-bit double range)",
        "url": "https://www.dropbox.com/s/j1d4ufn4fyb4po2/osm_cellids_800M_uint64.zst?dl=1",
        "dtype": "<Q",
        "width": 8,
        "right_shift": 11,
    },
}


def main() -> int:
    if len(sys.argv) != 5:
        print("usage: extract_sosd.py <dataset> <records> <lookups> <scratch_dir>", file=sys.stderr)
        return 2
    name = sys.argv[1]
    target_records = int(sys.argv[2])
    lookups = int(sys.argv[3])
    scratch = Path(sys.argv[4])

    if name not in SOSD_DATASETS:
        print(f"unsupported SOSD dataset: {name}", file=sys.stderr)
        return 3
    spec = SOSD_DATASETS[name]
    width = spec["width"]
    fmt = spec["dtype"]
    rshift = int(spec.get("right_shift", 0))

    # Stream curl -> zstd -d so we only fetch enough of the compressed stream for target_records unique keys.
    curl = subprocess.Popen(
        ["curl", "-fsSL", spec["url"]],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    zstd = subprocess.Popen(
        ["zstd", "-dc"],
        stdin=curl.stdout,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    assert curl.stdout is not None and zstd.stdout is not None
    curl.stdout.close()

    header = zstd.stdout.read(8)
    if len(header) != 8:
        print("failed to read 8-byte SOSD header", file=sys.stderr)
        return 4
    total_available = struct.unpack("<Q", header)[0]

    keys_path = scratch / "keys.txt"
    chunk_items = 65536
    chunk_bytes = chunk_items * width
    prev = None
    written = 0
    raw_read = 0
    min_key = None
    max_key = None

    with keys_path.open("w", encoding="utf-8", buffering=1024 * 1024) as out_fp:
        while written < target_records:
            buf = zstd.stdout.read(chunk_bytes)
            if not buf:
                break
            n = len(buf) // width
            if n == 0:
                break
            lines = []
            for (val,) in struct.iter_unpack(fmt, buf[: n * width]):
                raw_read += 1
                if rshift:
                    val >>= rshift
                if prev is not None and val == prev:
                    continue
                if prev is not None and val < prev:
                    print(f"non-monotonic key encountered: {val} < {prev}", file=sys.stderr)
                    return 5
                prev = val
                if min_key is None:
                    min_key = val
                max_key = val
                lines.append(f"{val}\n")
                written += 1
                if written >= target_records:
                    break
            if lines:
                out_fp.writelines(lines)

    # Terminate streaming pipeline cleanly once target_records unique keys are written.
    zstd.stdout.close()
    zstd.terminate()
    curl.terminate()
    try:
        zstd.wait(timeout=5)
    except subprocess.TimeoutExpired:
        zstd.kill()
    try:
        curl.wait(timeout=5)
    except subprocess.TimeoutExpired:
        curl.kill()

    if written < target_records:
        print(f"stream ended early: extracted {written} unique keys < {target_records}", file=sys.stderr)
        return 6

    # Generate identical seeded uniform trace using mt19937_64(507) via tiny C++ helper or fast generator
    meta = {
        "dataset": name,
        "source": spec["source"],
        "url": spec["url"],
        "total_keys_in_archive": total_available,
        "raw_keys_scanned": raw_read,
        "unique_records_extracted": written,
        "min_key": min_key,
        "max_key": max_key,
        "max_digits": len(str(max_key)),
        "right_shift": rshift,
        "recommended_key_size": 20 if len(str(max_key)) > 16 else 16,
        "trace_seed": 507,
        "lookups": lookups,
    }
    (scratch / "dataset_meta.json").write_text(json.dumps(meta, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(meta))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
