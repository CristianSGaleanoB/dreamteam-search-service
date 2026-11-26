"""Check candidate membership in a disposable in-memory legacy Tantivy index."""
import json
from pathlib import Path

import tantivy
from jsonschema import Draft202012Validator

from documents.search._query import (
    extract_cjk_text,
    normalize_search_text,
    parse_simple_text_query,
    parse_simple_title_query,
)
from documents.search._schema import build_schema
from documents.search._tokenizer import register_tokenizers

root = Path(__file__).resolve().parents[1]
fixture = json.loads((root / "tests/SearchService.Api.Tests/Search/Fixtures/simple-search.json").read_text())
schema = json.loads((root / "docs/interfaces/search/search-document.v1.schema.json").read_text())
validator = Draft202012Validator(schema, format_checker=Draft202012Validator.FORMAT_CHECKER)
index = tantivy.Index(build_schema())
register_tokenizers(index, "")
writer = index.writer()
for projection in fixture["documents"]:
    validator.validate(projection)
    document = tantivy.Document()
    document.add_unsigned("id", projection["rootDocumentId"])
    for field, key in [("title", "title"), ("content", "effectiveContent")]:
        text = normalize_search_text(projection[key])
        document.add_text("simple_" + field, text)
        if cjk := extract_cjk_text(text):
            document.add_text("bigram_" + field, cjk)
    for tag in projection["tags"]:
        document.add_text("tag", tag)
    writer.add_document(document)
writer.commit()
index.reload()

matcher = {"TEXT": parse_simple_text_query, "TITLE": parse_simple_title_query}
searcher = index.searcher()
for case in fixture["cases"]:
    parse = matcher[case["mode"]]
    query = parse(index, normalize_search_text(case["queryText"]))
    hits = searcher.search(query, limit=len(fixture["documents"])).hits
    roots = sorted(searcher.doc(address).get_first("id") for _, address in hits)
    if roots != case["expectedRoots"]:
        raise AssertionError((case, roots))
print(f"Validated {len(fixture['documents'])} projections and matched {len(fixture['cases'])} cases.")
