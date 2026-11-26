"""Characterize the numeric keys returned by Paperless's native Tantivy sort."""
import tantivy

from documents.search._schema import build_schema
from documents.search._tokenizer import register_tokenizers

index = tantivy.Index(build_schema())
register_tokenizers(index, "")
writer = index.writer()
for root, value in [(10, None), (3, 7), (22, None), (2, 0), (5, 7)]:
    document = tantivy.Document()
    document.add_unsigned("id", root)
    if value is not None:  # Same omission as TantivyBackend._build_tantivy_doc.
        for field in ("asn", "page_count"):
            document.add_unsigned(field, value)
    writer.add_document(document)
writer.commit()
index.reload()
searcher = index.searcher()
for field in ("asn", "page_count"):
    for order, expected in [
        (tantivy.Order.Asc, [0, 7, 7, None, None]),
        (tantivy.Order.Desc, [7, 7, 0, None, None]),
    ]:
        hits = searcher.search(tantivy.Query.all_query(), limit=5, order_by_field=field, order=order).hits
        keys = [key for key, _ in hits]
        if keys != expected:
            raise AssertionError((field, order, keys, expected))
        print(field, order, keys)
