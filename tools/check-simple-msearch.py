"""Compare a saved provider _msearch response to the ordered simple search fixture."""
import json
import sys
from pathlib import Path


def check_case(response, expected):
    if "error" in response or response.get("status") != 200:
        raise ValueError("individual search failed")
    if response.get("timed_out") is not False or response.get("terminated_early", False) is not False:
        raise ValueError("search timed out or terminated early")
    shards = response["_shards"]
    if shards["failed"] != 0 or shards["successful"] != shards["total"] or shards["total"] < 1:
        raise ValueError("incomplete shard results")

    hits = response["hits"]
    roots = [hit["_source"]["root_id"] for hit in hits["hits"]]
    if any(type(root) is not int for root in roots):
        raise ValueError("non-integer root_id")
    if hits["total"] != {"relation": "eq", "value": len(roots)}:
        raise ValueError("incomplete hit list")
    if sorted(roots) != sorted(expected):
        raise ValueError(f"expected roots {expected}, received {roots}")


def main(path):
    fixture = Path(__file__).resolve().parents[1] / "tests/SearchService.Api.Tests/Search/Fixtures/simple-search.json"
    cases = json.loads(fixture.read_text(encoding="utf-8"))["cases"]
    payload = json.loads(path.read_text(encoding="utf-8"))
    if "error" in payload or not isinstance(payload.get("responses"), list) or len(payload["responses"]) != len(cases):
        raise ValueError(f"expected {len(cases)} individual search responses")
    for index, (response, case) in enumerate(zip(payload["responses"], cases), start=1):
        try:
            check_case(response, case["expectedRoots"])
        except (KeyError, TypeError, ValueError) as error:
            raise ValueError(f"case {index} ({case['mode']} {case['queryText']!r}): {error}") from error
    print(f"Matched all {len(cases)} fixture cases.")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("Usage: python3 tools/check-simple-msearch.py RESPONSE.json")
    try:
        main(Path(sys.argv[1]))
    except (OSError, KeyError, TypeError, ValueError) as error:
        sys.exit(str(error))
