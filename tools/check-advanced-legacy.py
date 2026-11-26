"""Compare the committed synthetic parse cases to the pinned Paperless registry and parser."""
import argparse
import json
import subprocess
from datetime import datetime
from pathlib import Path
from zoneinfo import ZoneInfo

import tantivy
import whoosh_compat as wc
from documents.search import _query
from documents.search._registry import get_field_registry
from documents.search._schema import build_schema
from whoosh_compat.emitters.tantivy_ import emit

ROOT = Path(__file__).resolve().parents[1]
FIXTURE = ROOT / "tests/SearchService.Api.Tests/Search/Fixtures/advanced-query.jsonl"
REVISION = "98fcb95264601dec3e1441592411eff50abcedb5"
KINDS = {
    "BAD_NUMBER": "InvalidNumber", "BAD_DATE": "InvalidDate",
    "SINGLE_CHAR_BRACKET_RANGE": "InvalidPattern", "PATTERN_ON_NUMERIC": "InvalidPattern",
    "PATTERN_ON_SUBPATH": "InvalidPattern", "TEXT_RANGE": "InvalidRange", "TOO_DEEP": "TooDeep",
}


def bounds(kind, field, lo, hi, incl_lo, incl_hi):
    def value(v):
        if isinstance(v, datetime):
            return v.strftime("%Y-%m-%dT%H:%M:%S.%fZ")
        return str(v) if v is not None else None
    return [kind, field, value(lo), value(hi), incl_lo, incl_hi]


def tree(node):
    field = getattr(node, "field", None)
    field = str(field) if field else None
    match node:
        case wc.ast.Nothing(): return ["Nothing"]
        case wc.ast.Every(): return ["Exists", field] if field else ["All"]
        case wc.ast.Term(text=int() as value): return bounds("Number", field, value, value, True, True)
        case wc.ast.Phrase(text=value) if field in ("asn", "page_count", "num_notes"):
            return ["Exists", field] if value == "*" else bounds("Number", field, int(value), int(value), True, True)
        case wc.ast.Term(text=value): return ["Term", field, value]
        case wc.ast.Phrase(text=value, slop=slop): return ["Phrase", field, value, str(slop)]
        case wc.ast.Prefix(text=value): return ["Prefix", field, value + "*"]
        case wc.ast.Wildcard(pattern=value): return ["Glob", field, value]
        case wc.ast.NumericRange() | wc.ast.DateRange():
            return bounds("Date" if isinstance(node, wc.ast.DateRange) else "Number",
                          field, node.lo, node.hi, node.incl_lo, node.incl_hi)
        case wc.ast.Not(child=c): return ["Not", tree(c)]
        case wc.ast.Boosted(child=c, boost=b): return ["Boost", b, tree(c)]
        case wc.ast.And() | wc.ast.Or(): return [type(node).__name__, *map(tree, node.children)]
        case wc.ast.AndNot(positive=a, negative=b): return ["AndNot", tree(a), tree(b)]
        case wc.ast.AndMaybe(required=a, optional=b): return ["AndMaybe", tree(a), tree(b)]
        case wc.ast.Require(scored=a, filter_only=b): return ["Require", tree(a), tree(b)]
    raise ValueError(f"Unexpected oracle node {type(node).__name__}")


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--refresh", action="store_true", help="regenerate expected results for reviewed input rows")
    args = cli.parse_args()
    checkout = Path(_query.__file__).resolve().parents[3]
    revision = subprocess.check_output(["git", "-C", checkout, "rev-parse", "HEAD"], text=True).strip()
    if revision != REVISION or wc.__version__ != "0.3.0":
        raise SystemExit("Unexpected reference revision or dependency version")
    subprocess.run(["git", "-C", checkout, "diff", "--exit-code", "HEAD", "--", "src/documents/search"], check=True)
    rows = list(map(json.loads, FIXTURE.read_text().splitlines()))
    registry = get_field_registry("")
    index = tantivy.Index(build_schema())
    for row in rows:
        parsed = wc.parse(_query.normalize_search_text(row["query"]), registry=registry,
                          default_fields=_query._DEFAULT_SEARCH_FIELDS, field_boosts=_query._FIELD_BOOSTS,
                          basedate=datetime.fromisoformat(row["instant"]), tz=ZoneInfo(row["zone"]))
        diagnostics = parsed.diagnostics
        if row.get("phase") == "emit" and not diagnostics:
            try:
                emit(parsed.ast, index=index, registry=registry)
            except wc.QueryError as error:
                diagnostics = (error.diagnostic,)
        expected = (["Issues", *[[KINDS[d.kind.name], str(d.field) if d.field else None] for d in diagnostics]]
                    if diagnostics else tree(parsed.ast))
        if args.refresh:
            row["expected"] = expected
        elif row["expected"] != expected:
            raise AssertionError((row["query"], row["expected"], expected))
    if args.refresh:
        FIXTURE.write_text("".join(json.dumps(r, ensure_ascii=False, separators=(",", ":")) + "\n" for r in rows))
    print(f"Verified {len(rows)} advanced cases at {revision} with whoosh-compat {wc.__version__}.")


if __name__ == "__main__":
    main()
