using System.Text.Json.Nodes;

namespace SearchService.Infrastructure.SearchIndex;

internal static class SearchIndexDefinition
{
    internal const string Version = "3";
    internal const string AnalyzerVersion = "2";
    internal const string AutocompleteVersion = "1";
    internal const string AutocompleteField = "autocomplete_word";
    internal const string AutocompleteMeta = "paperless_autocomplete_version";
    internal const string VisibilityVersion = "1";
    internal const string VisibilityField = "visibility_keys";
    internal const string VisibilityMeta = "paperless_visibility_version";

    // Tantivy's remove_long(129) counts UTF-8 bytes, not UTF-16 characters.
    private const string Utf8LengthPredicate = "int n=0; String t=token.getTerm().toString(); for (int i=0;i<t.length();i++) { int c=(int)t.charAt(i); if (c<128) { n++; } else if (c<2048) { n+=2; } else if (c>=55296 && c<=56319 && i+1<t.length()) { n+=4; i++; } else { n+=3; } } return n<129;";

    internal static JsonObject Create(string? language = null)
    {
        var stemmer = ResolveLanguage(language);
        var fields = new JsonObject();
        fields["search_deleted"] = Field("boolean");
        fields["search_event_id"] = Field("keyword");
        fields["search_event_hash"] = Field("keyword");
        foreach (var name in new[] { "root_id", "revision", "effective_version_id", "effective_version_index", "asn", "page_count", "num_notes" })
        {
            fields[name] = Field("long");
        }
        fields["added_epoch_micros"] = Field("long");
        fields["modified_epoch_micros"] = Field("long");

        foreach (var name in new[] { "created", "modified", "added" })
        {
            fields[name] = Field("date");
        }

        fields["checksum"] = Field("keyword");
        fields[AutocompleteField] = Field("keyword");
        fields[VisibilityField] = Field("keyword");
        foreach (var name in new[] { "title", "content", "original_filename", "correspondent", "document_type", "storage_path", "tag", "note_text", "note_user", "custom_name", "custom_value" })
        {
            fields[name] = Field("text", "paperless_advanced");
        }

        fields["title"]!["copy_to"] = new JsonArray("title_simple", "title_cjk");
        fields["content"]!["copy_to"] = new JsonArray("content_simple", "content_cjk");
        foreach (var name in new[] { "correspondent", "document_type", "tag" })
        {
            fields[name]!["copy_to"] = new JsonArray($"{name}_cjk");
        }

        foreach (var name in new[] { "title_simple", "content_simple" })
        {
            fields[name] = Field("text", "paperless_simple");
        }

        foreach (var name in new[] { "title_cjk", "content_cjk", "correspondent_cjk", "document_type_cjk", "tag_cjk" })
        {
            fields[name] = Field("text", "paperless_cjk");
        }

        fields["notes"] = new JsonObject { ["type"] = "nested", ["properties"] = new JsonObject { ["text"] = Field("text", "paperless_advanced"), ["user"] = Field("text", "paperless_advanced") } };
        fields["custom_fields"] = new JsonObject { ["type"] = "nested", ["properties"] = new JsonObject { ["name"] = Field("text", "paperless_advanced"), ["value"] = Field("text", "paperless_advanced") } };
        fields["notes"]!["properties"]!["text"]!["copy_to"] = new JsonArray("note_text");
        fields["notes"]!["properties"]!["user"]!["copy_to"] = new JsonArray("note_user");
        fields["custom_fields"]!["properties"]!["name"]!["copy_to"] = new JsonArray("custom_name");
        fields["custom_fields"]!["properties"]!["value"]!["copy_to"] = new JsonArray("custom_value");

        // Accept canonical snapshots while keeping the physical fields used by legacy-compatible queries.
        foreach (var (name, target) in new[]
        {
            ("rootDocumentId", "root_id"), ("effectiveContentVersionId", "effective_version_id"),
            ("effectiveContentVersionIndex", "effective_version_index"), ("archiveSerialNumber", "asn"),
            ("pageCount", "page_count"), ("numNotes", "num_notes"),
        })
        {
            fields[name] = Field("long");
            fields[name]!["copy_to"] = new JsonArray(target);
        }

        foreach (var (name, targets) in new[]
        {
            ("effectiveContent", new[] { "content", "content_simple", "content_cjk" }),
            ("originalFilename", new[] { "original_filename" }),
            ("documentType", new[] { "document_type", "document_type_cjk" }),
            ("storagePath", new[] { "storage_path" }),
            ("tags", new[] { "tag", "tag_cjk" }),
        })
        {
            fields[name] = Field("text", "paperless_advanced");
            fields[name]!["copy_to"] = new JsonArray(targets.Select(target => (JsonNode?)JsonValue.Create(target)).ToArray());
        }
        fields["customFields"] = fields["custom_fields"]!.DeepClone();

        var definition = new JsonObject
        {
            ["settings"] = new JsonObject
            {
                ["analysis"] = new JsonObject
                {
                    ["char_filter"] = new JsonObject
                    {
                        ["paperless_nfc"] = new JsonObject { ["type"] = "icu_normalizer", ["name"] = "nfc", ["mode"] = "compose" },
                        ["paperless_cjk_only"] = new JsonObject { ["type"] = "pattern_replace", ["pattern"] = "[^\\p{IsHan}\\p{IsHiragana}\\p{IsKatakana}\\p{IsHangul}ーｰ〆ﾞﾟ]+", ["replacement"] = " " },
                    },
                    ["tokenizer"] = new JsonObject
                    {
                        ["paperless_words"] = new JsonObject { ["type"] = "pattern", ["pattern"] = "[^\\p{L}\\p{N}]+" },
                        ["paperless_whitespace"] = new JsonObject { ["type"] = "pattern", ["pattern"] = "(?U)\\s+" },
                    },
                    ["filter"] = new JsonObject
                    {
                        ["paperless_utf8_limit"] = new JsonObject { ["type"] = "predicate_token_filter", ["script"] = new JsonObject { ["source"] = Utf8LengthPredicate } },
                        ["paperless_dotted_i"] = new JsonObject { ["type"] = "pattern_replace", ["pattern"] = "İ", ["replacement"] = "i\u0307" },
                        ["paperless_cjk_bigram"] = new JsonObject { ["type"] = "ngram", ["min_gram"] = 2, ["max_gram"] = 2 },
                    },
                    ["analyzer"] = new JsonObject
                    {
                        ["paperless_simple"] = Analyzer("paperless_whitespace", ["paperless_nfc"], ["paperless_utf8_limit", "paperless_dotted_i", "lowercase", "asciifolding"]),
                        ["paperless_advanced"] = Analyzer("paperless_words", ["paperless_nfc"], ["paperless_utf8_limit", "lowercase", "asciifolding"]),
                        ["paperless_cjk"] = Analyzer("paperless_whitespace", ["paperless_nfc", "paperless_cjk_only"], ["paperless_cjk_bigram", "lowercase"]),
                    },
                },
            },
            ["mappings"] = new JsonObject { ["dynamic"] = "strict", ["_meta"] = new JsonObject { ["paperless_schema_version"] = Version, ["paperless_analyzer_version"] = AnalyzerVersion, [AutocompleteMeta] = AutocompleteVersion, [VisibilityMeta] = VisibilityVersion }, ["properties"] = fields },
        };

        if (stemmer is not null)
        {
            definition["settings"]!["analysis"]!["filter"]!["paperless_stemmer"] = new JsonObject { ["type"] = "snowball", ["language"] = stemmer };
            definition["settings"]!["analysis"]!["analyzer"]!["paperless_advanced"]!["filter"]!.AsArray().Add("paperless_stemmer");
        }

        definition["mappings"]!["_meta"]!["paperless_language"] = stemmer ?? "none";
        return definition;
    }

    internal static bool HasAutocomplete(JsonNode? mappings) => mappings?["_meta"]?[AutocompleteMeta] is not null;

    /// <summary>Generations created before autocomplete stay valid; they cannot serve suggestions.</summary>
    internal static void RemoveAutocomplete(JsonObject definition) => Remove(definition, AutocompleteMeta, AutocompleteField);

    internal static bool HasVisibility(JsonNode? mappings) => mappings?["_meta"]?[VisibilityMeta] is not null;

    /// <summary>Generations created before visibility keys stay valid; they cannot serve suggestions either.</summary>
    internal static void RemoveVisibility(JsonObject definition) => Remove(definition, VisibilityMeta, VisibilityField);

    private static void Remove(JsonObject definition, string meta, string field)
    {
        definition["mappings"]!["_meta"]!.AsObject().Remove(meta);
        definition["mappings"]!["properties"]!.AsObject().Remove(field);
    }

    internal static JsonObject CreateVersion2(string? language = null)
    {
        var definition = Create(language);
        RemoveAutocomplete(definition);
        RemoveVisibility(definition);
        definition["mappings"]!["_meta"]!["paperless_schema_version"] = "2";
        definition["mappings"]!["properties"]!.AsObject().Remove("added_epoch_micros");
        definition["mappings"]!["properties"]!.AsObject().Remove("modified_epoch_micros");
        return definition;
    }

    internal static string? ResolveLanguage(string? language) => language?.ToLowerInvariant() switch
    {
        null => null,
        "ar" or "arabic" => "Arabic",
        "da" or "danish" => "Danish",
        "nl" or "dutch" => "Dutch",
        "en" or "english" => "English",
        "fi" or "finnish" => "Finnish",
        "fr" or "french" => "French",
        "de" or "german" => "German",
        "hu" or "hungarian" => "Hungarian",
        "it" or "italian" => "Italian",
        "no" or "norwegian" => "Norwegian",
        "pt" or "portuguese" => "Portuguese",
        "ro" or "romanian" => "Romanian",
        "ru" or "russian" => "Russian",
        "es" or "spanish" => "Spanish",
        "sv" or "swedish" => "Swedish",
        "tr" or "turkish" => "Turkish",
        _ => throw new SearchIndexException("Search language is not supported by the configured Elasticsearch analyzer."),
    };

    private static JsonObject Field(string type, string? analyzer = null)
    {
        var field = new JsonObject { ["type"] = type };
        if (analyzer is not null)
        {
            field["analyzer"] = analyzer;
        }

        return field;
    }

    private static JsonObject Analyzer(string tokenizer, string[] charFilters, string[] filters)
        => new() { ["type"] = "custom", ["tokenizer"] = tokenizer, ["char_filter"] = new JsonArray(charFilters.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()), ["filter"] = new JsonArray(filters.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) };
}
