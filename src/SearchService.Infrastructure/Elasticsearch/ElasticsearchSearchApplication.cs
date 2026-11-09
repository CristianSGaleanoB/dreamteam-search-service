using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Queries;

namespace SearchService.Infrastructure.Elasticsearch;

public sealed class ElasticsearchSearchApplication(
    HttpClient client,
    ElasticsearchOptions options,
    ITextEmbeddingProvider embeddingProvider) : ISearchQueryApplication
{
    private const int MinimumNumCandidates = 100;

    public async Task<SearchPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken)
    {
        var request = await CreateSearchRequestAsync(query, cancellationToken);
        using var body = await PostSearchAsync(request, cancellationToken);
        return ParseSearchPage(body.RootElement, query);
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(SearchSuggestionQuery query, CancellationToken cancellationToken)
    {
        const string SuggestionName = "suggestions";
        var field = query.Field switch
        {
            SearchSuggestionField.Title => "titleSuggest",
            SearchSuggestionField.Tag => "tagSuggest",
            SearchSuggestionField.Correspondent => "correspondentSuggest",
            _ => throw new ArgumentOutOfRangeException(nameof(query)),
        };

        var request = new JsonObject
        {
            ["suggest"] = new JsonObject
            {
                [SuggestionName] = new JsonObject
                {
                    ["prefix"] = query.Query,
                    ["completion"] = new JsonObject
                    {
                        ["field"] = field,
                        ["size"] = query.Limit,
                        ["skip_duplicates"] = true,
                    },
                },
            },
        };

        using var body = await PostSearchAsync(request, cancellationToken);
        return body.RootElement
            .GetProperty("suggest")
            .GetProperty(SuggestionName)[0]
            .GetProperty("options")
            .EnumerateArray()
            .Select(option => option.GetProperty("text").GetString()!)
            .ToArray();
    }

    private async Task<JsonDocument> PostSearchAsync(JsonObject request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.PostAsJsonAsync($"{options.IndexName}/_search", request, cancellationToken);
            response.EnsureSuccessStatusCode();

            return JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        }
        catch (HttpRequestException exception)
        {
            throw new SearchEngineUnavailableException(
                $"Elasticsearch at {client.BaseAddress} is unreachable or answered with an error status.",
                exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SearchEngineUnavailableException("Elasticsearch timed out.", exception);
        }
    }

    private async Task<JsonObject> CreateSearchRequestAsync(SearchQuery query, CancellationToken cancellationToken)
    {
        var textQuery = query.Mode switch
        {
            SearchMode.FullText => new JsonObject
            {
                ["multi_match"] = new JsonObject
                {
                    ["query"] = query.Query,
                    ["fields"] = new JsonArray("title^3", "content"),
                    ["type"] = "best_fields",
                },
            },
            SearchMode.Phrase => new JsonObject
            {
                ["multi_match"] = new JsonObject
                {
                    ["query"] = query.Query,
                    ["fields"] = new JsonArray("title^3", "content"),
                    ["type"] = "phrase",
                },
            },
            SearchMode.Semantic or SearchMode.Hybrid => null,
            _ => throw new ArgumentOutOfRangeException(nameof(query)),
        };

        var filters = CreateFilters(query.Filters);
        var queryNode = new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["filter"] = filters,
            },
        };
        var booleanQuery = queryNode["bool"]!.AsObject();

        if (textQuery is not null)
        {
            booleanQuery["must"] = new JsonArray(textQuery);
        }
        else
        {
            var vector = (await embeddingProvider.EmbedAsync([query.Query], cancellationToken))[0];
            var k = Math.Max(query.Page * query.PageSize, 10);
            var knnQuery = new JsonObject
            {
                ["knn"] = new JsonObject
                {
                    ["field"] = "embedding",
                    ["query_vector"] = new JsonArray(vector.Select(value => JsonValue.Create(value)).ToArray()),
                    ["k"] = k,

                    // Elasticsearch requires num_candidates >= k.
                    ["num_candidates"] = Math.Max(MinimumNumCandidates, k),
                },
            };

            // Filters inside knn narrow the candidates before the top-k cut. A filter that only
            // sits in the outer bool query would be applied after the cut and drop valid hits.
            if (filters.Count > 0)
            {
                knnQuery["knn"]!["filter"] = filters.DeepClone();
            }

            if (query.Mode == SearchMode.Semantic)
            {
                booleanQuery["must"] = new JsonArray(knnQuery);
            }
            else
            {
                booleanQuery["should"] = new JsonArray(
                    new JsonObject
                    {
                        ["multi_match"] = new JsonObject
                        {
                            ["query"] = query.Query,
                            ["fields"] = new JsonArray("title^3", "content"),
                            ["type"] = "best_fields",
                        },
                    },
                    knnQuery);
                booleanQuery["minimum_should_match"] = 1;
            }
        }

        var request = new JsonObject
        {
            ["from"] = (query.Page - 1) * query.PageSize,
            ["size"] = query.PageSize,
            ["track_total_hits"] = true,
            ["query"] = queryNode,
        };

        if (query.IncludeHighlights)
        {
            request["highlight"] = new JsonObject
            {
                ["fields"] = new JsonObject
                {
                    ["title"] = new JsonObject(),
                    ["content"] = new JsonObject(),
                },
            };
        }

        if (query.Ordering == SearchOrdering.CreatedDescending)
        {
            // Sorting by a field makes Elasticsearch return a null _score unless scores are tracked.
            request["track_scores"] = true;
            request["sort"] = new JsonArray(
                new JsonObject
                {
                    ["createdAt"] = new JsonObject
                    {
                        ["order"] = "desc",
                    },
                });
        }

        return request;
    }

    private static JsonArray CreateFilters(SearchFilters filters)
    {
        var result = new JsonArray();

        if (filters.Tags.Count > 0)
        {
            result.Add(new JsonObject
            {
                ["terms"] = new JsonObject
                {
                    ["tags"] = new JsonArray(filters.Tags.Select(tag => JsonValue.Create(tag)).ToArray()),
                },
            });
        }

        AddTermFilter(result, "correspondent", filters.Correspondent);
        AddTermFilter(result, "documentType", filters.DocumentType);

        if (filters.CreatedAfter is not null || filters.CreatedBefore is not null)
        {
            var range = new JsonObject();
            if (filters.CreatedAfter is not null)
            {
                range["gte"] = filters.CreatedAfter.Value;
            }

            if (filters.CreatedBefore is not null)
            {
                range["lte"] = filters.CreatedBefore.Value;
            }

            result.Add(new JsonObject
            {
                ["range"] = new JsonObject
                {
                    ["createdAt"] = range,
                },
            });
        }

        return result;
    }

    private static void AddTermFilter(JsonArray filters, string field, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            filters.Add(new JsonObject
            {
                ["term"] = new JsonObject
                {
                    [field] = value,
                },
            });
        }
    }

    private static SearchPage ParseSearchPage(JsonElement response, SearchQuery query)
    {
        var hits = response.GetProperty("hits");
        var totalHits = hits.GetProperty("total").GetProperty("value").GetInt32();
        var parsedHits = hits
            .GetProperty("hits")
            .EnumerateArray()
            .Select((hit, index) => new SearchHit(
                hit.GetProperty("_id").GetString()!,
                hit.GetProperty("_score").GetDouble(),
                ((query.Page - 1) * query.PageSize) + index + 1,
                ReadHighlights(hit, "title"),
                ReadHighlights(hit, "content")))
            .ToArray();

        return new SearchPage(
            Guid.NewGuid(),
            query.Page,
            query.PageSize,
            totalHits,
            query.Ordering,
            parsedHits);
    }

    private static IReadOnlyList<string> ReadHighlights(JsonElement hit, string field)
    {
        return hit.TryGetProperty("highlight", out var highlights)
               && highlights.TryGetProperty(field, out var values)
            ? values.EnumerateArray().Select(value => value.GetString()!).ToArray()
            : [];
    }
}
