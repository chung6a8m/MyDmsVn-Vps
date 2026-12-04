"""F75-04: same-sample Customer C2 attribution, not a replacement for the writer gate."""
import importlib.util
import json
import os
from pathlib import Path

spec = importlib.util.spec_from_file_location("warehouse_primary", Path(__file__).with_name("verify-cache02b2-primary.py"))
primary = importlib.util.module_from_spec(spec)
spec.loader.exec_module(primary)


def validate(d, round_number, schema, source_sha, checkout_sha):
    primary.require(schema in (21, 22), "wrong Customer writer schema")
    database = "MyDmsVnVps07bCiCache02C2" + ("Baseline" if schema == 21 else "Candidate")
    result = primary.validate(d, round_number, schema, source_sha, checkout_sha, expected_database=database)
    for family in ("product", "warehouse"):
        before, after = d[family + "Before"], d[family + "After"]
        primary.require(primary.integer(before) and primary.integer(after) and before == after,
                        "changed unrelated family generation")
    before, after = d["generationBefore"], d["generationAfter"]
    primary.require((type(before) is int and type(after) is int and before == after == -1) if schema == 21
                    else (primary.integer(before) and primary.integer(after) and after == before + primary.WARMUP + primary.COUNT),
                    "Customer generation delta")
    return result


def main():
    folder = Path("cache02c2")
    expected = {f"writer-r{r}-schema{s}.json" for r in range(1, 4) for s in (21, 22)}
    primary.require({p.name for p in folder.glob("writer-r*-schema*.json")} == expected, "primary block inventory")
    source, checkout = os.environ["CACHE02_REVIEW_HEAD"], os.environ["GITHUB_SHA"]
    blocks = [validate(json.loads((folder / f"writer-r{r}-schema{s}.json").read_text(encoding="utf-8")),
                       r, s, source, checkout) for r in range(1, 4) for s in (21, 22)]
    primary.require(len({json.dumps(b["settings"], sort_keys=True) for b in blocks}) == 1 and
                    len({b["engine"] for b in blocks}) == 1, "mismatched paired database settings/engine")
    (folder / "primary-summary.json").write_text(json.dumps({
        "sourceSha": source, "checkoutSha": checkout, "blocks": blocks,
        "measuredWrites": 2400, "warmupWrites": 300,
        "disposition": "DIAGNOSTIC_ONLY_NO_C2_WRITER_WAIVER",
        "note": "Phase ticks are same-sample; wait/file/GC deltas cover entire block, not individual sample causality."
    }, indent=2), encoding="utf-8")
    print("PASS F75-04 primary attribution: 6 blocks; 2400 measured +300 warmup; original C2 +20% gate remains mandatory.")


if __name__ == "__main__":
    main()
