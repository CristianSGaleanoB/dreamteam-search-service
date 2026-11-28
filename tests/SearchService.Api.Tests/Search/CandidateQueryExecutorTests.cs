using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchEngine.Queries;

namespace SearchService.Api.Tests.Search;

public class CandidateQueryExecutorTests
{
    private const string Alias = """{"generation-1":{"aliases":{"test-read":{"is_write_index":false,"filter":{"bool":{"must_not":[{"term":{"search_deleted":true}}]}}}}}}""";
    private const string Hits = """{"timed_out":false,"_shards":{"total":1,"successful":1,"failed":0},"hits":{"total":{"value":1,"relation":"eq"},"hits":[{"_id":"42"}]}}""";
    private static readonly CandidateExecutionContext s_context = new("test", Guid.Empty, null);

    [Theory]
    [InlineData(SortField.Relevance, "_score")]
    [InlineData(SortField.Created, "created")]
    [InlineData(SortField.NumNotes, "num_notes")]
    public async Task SupportedSortsGenerateNumericTieBreakerAndPreserveRank(SortField field, string physicalField)
    {
        foreach (var direction in new[] { SortDirection.Asc, SortDirection.Desc })
        {
            var transport = new RecordingTransport
            {
                SearchResponse = Hits.Replace("\"value\":1", "\"value\":3")
                    .Replace("[{\"_id\":\"42\"}]", "[{\"_id\":\"2\"},{\"_id\":\"10\"},{\"_id\":\"100\"}]"),
            };
            using var provider = Services(transport);
            var result = Assert.IsType<CandidateResult.Success>(await provider.GetRequiredService<CandidateSearch>().SearchAsync(
                new TextCandidateRequest(SearchMode.Text, "hello", 10, new CandidateSort(field, direction)), s_context, default));
            Assert.Equal(new long[] { 2, 10, 100 }, result.Page.Hits.Select(hit => hit.RootDocumentId));
            Assert.Equal(new long[] { 1, 2, 3 }, result.Page.Hits.Select(hit => (long)hit.CandidateRank));
            var sort = JsonNode.Parse(transport.Body)!["sort"]!.AsArray();
            Assert.Equal(direction == SortDirection.Asc ? "asc" : "desc", (string?)sort[0]![physicalField]!["order"]);
            Assert.Equal("asc", (string?)sort[1]!["root_id"]!["order"]);
        }
    }

    [Theory]
    [InlineData(SortField.Added)]
    [InlineData(SortField.Modified)]
    public async Task TimestampSortsFailClosedOnAnIncompatibleGeneration(SortField field)
    {
        var transport = new RecordingTransport
        {
            MappingResponse = """{"generation-v2":{"mappings":{"_meta":{"paperless_schema_version":"2"},"properties":{"added":{"type":"date"},"modified":{"type":"date"}}}}}""",
        };
        using var provider = Services(transport);
        foreach (var direction in new[] { SortDirection.Asc, SortDirection.Desc })
        {
            var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
                new TextCandidateRequest(SearchMode.Text, "hello", 10, new CandidateSort(field, direction)), s_context, default);
            Assert.Equal(CandidateFailure.CapabilityUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
        }
        Assert.All(transport.Requests, path => Assert.DoesNotContain("_pit", path, StringComparison.Ordinal));
        Assert.All(transport.Requests, path => Assert.DoesNotContain("_search?", path, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("added:'1970-01-01 00:00:00.123456'", SortField.Relevance)]
    [InlineData("added:'1970-01-01 00:00:00.123456'", SortField.Created)]
    [InlineData("modified:'1970-01-01 00:00:00.123456'", SortField.Relevance)]
    [InlineData("modified:'1970-01-01 00:00:00.123456'", SortField.Created)]
    [InlineData("added:[TO]", SortField.Relevance)]
    [InlineData("modified:[TO]", SortField.Created)]
    public async Task AdvancedTimestampPredicatesFailClosedOnV2RegardlessOfSort(string query, SortField sort)
    {
        var transport = new RecordingTransport
        {
            MappingResponse = """{"generation-v2":{"mappings":{"_meta":{"paperless_schema_version":"2"},"properties":{"added":{"type":"date"},"modified":{"type":"date"}}}}}""",
        };
        using var services = Services(transport);
        var context = s_context with
        {
            Temporal = new TemporalContext(DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc),
        };

        var result = await services.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Advanced, query, 10, new(sort, SortDirection.Asc)),
            context, default, context.Temporal);

        Assert.Equal(CandidateFailure.CapabilityUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Contains("GET test-read/_mapping", transport.Requests);
        Assert.DoesNotContain(transport.Requests, path => path.Contains("_pit", StringComparison.Ordinal));
        Assert.DoesNotContain(transport.Requests, path => path.Contains("_search?", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(SortField.Added)]
    [InlineData(SortField.Modified)]
    public async Task TimestampSortsFailClosedWhenARequiredPhysicalFieldIsMissing(SortField field)
    {
        var transport = new RecordingTransport
        {
            MappingResponse = """{"generation-v3":{"mappings":{"_meta":{"paperless_schema_version":"3"},"properties":{"added_epoch_micros":{"type":"long"}}}}}""",
        };
        using var provider = Services(transport);

        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "hello", 10, new CandidateSort(field, SortDirection.Asc)), s_context, default);

        Assert.Equal(CandidateFailure.CapabilityUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.All(transport.Requests, path => Assert.DoesNotContain("_pit", path, StringComparison.Ordinal));
        Assert.All(transport.Requests, path => Assert.DoesNotContain("_search?", path, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Elasticsearch", SortField.Added, SortDirection.Asc, "added_epoch_micros", new long[] { 10, 2001, 2 })]
    [InlineData("Elasticsearch", SortField.Added, SortDirection.Desc, "added_epoch_micros", new long[] { 2, 10, 2001 })]
    [InlineData("Elasticsearch", SortField.Modified, SortDirection.Asc, "modified_epoch_micros", new long[] { 10, 2001, 2 })]
    [InlineData("Elasticsearch", SortField.Modified, SortDirection.Desc, "modified_epoch_micros", new long[] { 2, 10, 2001 })]
    [InlineData("OpenSearch", SortField.Added, SortDirection.Asc, "added_epoch_micros", new long[] { 10, 2001, 2 })]
    [InlineData("OpenSearch", SortField.Added, SortDirection.Desc, "added_epoch_micros", new long[] { 2, 10, 2001 })]
    [InlineData("OpenSearch", SortField.Modified, SortDirection.Asc, "modified_epoch_micros", new long[] { 10, 2001, 2 })]
    [InlineData("OpenSearch", SortField.Modified, SortDirection.Desc, "modified_epoch_micros", new long[] { 2, 10, 2001 })]
    public async Task TimestampSortUsesExactNumericKeysAcrossPages(string provider, SortField field, SortDirection direction,
        string physicalField, long[] expected)
    {
        bool openSearch = provider == "OpenSearch";
        long[] values = direction == SortDirection.Asc
            ? [-1, -1, 0]
            : [0, -1, -1];
        long[] orderedValues = [values[0], values[1], values[2]];
        var transport = new RecordingTransport { SearchResponse = SortWindow(openSearch, expected.Take(2), orderedValues.Take(2)) };
        using var services = Services(transport, openSearch: openSearch);
        var search = services.GetRequiredService<CandidateSearch>();
        var request = new TextCandidateRequest(SearchMode.Title, "hello", 1, new(field, direction));

        var firstResult = await search.SearchAsync(request, s_context, default);
        Assert.True(firstResult is CandidateResult.Success, firstResult.ToString());
        var first = ((CandidateResult.Success)firstResult).Page;
        var firstSort = JsonNode.Parse(transport.Body)!["sort"]![0]!.AsObject();
        Assert.Equal(direction == SortDirection.Asc ? "asc" : "desc", (string?)firstSort[physicalField]!["order"]);
        Assert.Equal(expected[0], Assert.Single(first.Hits).RootDocumentId);
        Assert.True(first.HasMore);

        transport.SearchResponse = SortWindow(openSearch, expected.Skip(1).Take(2), orderedValues.Skip(1).Take(2));
        var second = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(
            request with { Cursor = first.NextCursor }, s_context, default)).Page;

        Assert.Equal(expected.Skip(1).Take(1), second.Hits.Select(hit => hit.RootDocumentId));
        Assert.Equal(new long[] { 1, 2 }, first.Hits.Concat(second.Hits).Select(hit => hit.CandidateRank));
        Assert.True(second.HasMore);
        Assert.Equal(orderedValues[0], (long)JsonNode.Parse(transport.Body)!["search_after"]![0]!);
        transport.SearchResponse = SortWindow(openSearch, expected.Skip(2).Take(1), orderedValues.Skip(2).Take(1));
        var third = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(
            request with { Cursor = second.NextCursor }, s_context, default)).Page;
        Assert.Equal(expected[2], Assert.Single(third.Hits).RootDocumentId);
        Assert.Equal(3, third.Hits[0].CandidateRank);
        Assert.False(third.HasMore);
    }

    [Theory]
    [InlineData(SortField.ArchiveSerialNumber, SortDirection.Asc, "asn")]
    [InlineData(SortField.ArchiveSerialNumber, SortDirection.Desc, "asn")]
    [InlineData(SortField.PageCount, SortDirection.Asc, "page_count")]
    [InlineData(SortField.PageCount, SortDirection.Desc, "page_count")]
    public async Task NullableSortRoundTripsActualTuples(SortField field, SortDirection direction, string physical)
    {
        bool asc = direction == SortDirection.Asc;
        bool extra = field == SortField.PageCount && asc;
        long maximum = field == SortField.PageCount ? long.MaxValue : uint.MaxValue;
        long missing = asc ? long.MaxValue : -1;
        (long Root, long? Value)[] rows = [asc ? (42, 0) : (55, maximum), asc ? (55, maximum) : (42, 0), (2, null), (10, null)];
        foreach (bool openSearch in new[] { false, true })
        {
            var transport = new RecordingTransport();
            using var services = Services(transport, openSearch: openSearch);
            var search = services.GetRequiredService<CandidateSearch>();
            var request = new TextCandidateRequest(SearchMode.Title, "hello", 1, new(field, direction));
            JsonArray? previous = null;
            for (int i = 0; i < rows.Length; i++)
            {
                var hits = new JsonArray();
                foreach (var (id, value) in rows.Skip(i).Take(2))
                {
                    var tuple = new JsonArray(value ?? missing);
                    if (extra) { tuple.Add(value ?? -1); }
                    tuple.Add(id);
                    if (!openSearch) { tuple.Add(77); }
                    hits.Add(new JsonObject { ["_id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture), ["sort"] = tuple });
                }
                var response = JsonNode.Parse(Hits)!;
                response["hits"]!["hits"] = hits;
                response["hits"]!["total"]!["value"] = rows.Length;
                transport.SearchResponse = response.ToJsonString();
                var page = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(request, s_context, default)).Page;
                var sent = JsonNode.Parse(transport.Body)!;
                var sort = sent["sort"]!.AsArray();
                Assert.Equal(asc ? "asc" : "desc", (string?)sort[0]![physical]!["order"]);
                Assert.Equal(missing, (long)sort[0]![physical]!["missing"]!);
                if (extra)
                {
                    Assert.Equal("desc", (string?)sort[1]![physical]!["order"]);
                    Assert.Equal(-1, (long)sort[1]![physical]!["missing"]!);
                }
                Assert.Equal("asc", (string?)sort[extra ? 2 : 1]!["root_id"]!["order"]);
                Assert.True(JsonNode.DeepEquals(previous, sent["search_after"]));
                var hit = Assert.Single(page.Hits);
                Assert.Equal(rows[i].Root, hit.RootDocumentId);
                Assert.Equal(i + 1, hit.CandidateRank);
                Assert.Equal(i + 1 < rows.Length, page.HasMore);
                previous = hits[0]!["sort"]!.AsArray();
                request = request with { Cursor = page.NextCursor };
            }
        }
    }

    [Theory]
    [InlineData(SortField.PageCount, SortDirection.Asc, "[17,-1,42,0]")]
    [InlineData(SortField.PageCount, SortDirection.Desc, "[-2,42,0]")]
    [InlineData(SortField.ArchiveSerialNumber, SortDirection.Asc, "[4294967296,42,0]")]
    public async Task RejectsInvalidNullableSortTuple(SortField field, SortDirection direction, string tuple)
    {
        var transport = new RecordingTransport { SearchResponse = Hits.Replace("\"_id\":\"42\"", $"\"_id\":\"42\",\"sort\":{tuple}") };
        using var services = Services(transport);
        var result = await services.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "hello", 1, new(field, direction)), s_context, default);
        Assert.Equal(CandidateFailure.InternalFailure, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Equal("initial", transport.Closed);
    }

    [Theory]
    [InlineData(SearchMode.Text, "hello", "content_simple")]
    [InlineData(SearchMode.Title, "hello", "title_simple")]
    [InlineData(SearchMode.Advanced, "asn:7 AND page_count:2", "page_count")]
    public async Task ProductionRegistrationExecutesSupportedQueries(SearchMode mode, string text, string expectedField)
    {
        var transport = new RecordingTransport();
        using var provider = Services(transport);
        var search = provider.GetRequiredService<CandidateSearch>();
        var result = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(new TextCandidateRequest(mode, text, 10), s_context, default));
        Assert.Equal(42, Assert.Single(result.Page.Hits).RootDocumentId);
        Assert.Equal(CountRelation.Exact, result.Page.CandidateCount!.Relation);
        Assert.Equal(new[] { "GET _alias/test-read", "POST test-read/_pit?allow_partial_search_results=false&keep_alive=120s",
            "POST _search?allow_partial_search_results=false", "DELETE _pit" }, transport.Requests);
        Assert.Contains(expectedField, transport.Body);
        if (mode == SearchMode.Advanced) { Assert.Contains("must", transport.Body); Assert.Contains("asn", transport.Body); }
    }

    [Fact]
    public async Task UnsupportedAdvancedDoesNotContactEngine()
    {
        var transport = new RecordingTransport();
        using var provider = Services(transport);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Advanced, "checksum:\"hello\"~2", 10), s_context, default);
        Assert.Equal(CandidateFailure.CapabilityUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("test-write")]
    [InlineData("")]
    [InlineData("../generation-1")]
    public async Task InvalidReadTargetIsRejected(string read)
    {
        var transport = new RecordingTransport();
        using var provider = Services(transport, read);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "hello", 10), s_context, default);
        Assert.Equal(CandidateFailure.DependencyUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("gte", 2)]
    [InlineData("eq", 2)]
    public async Task IncompleteWindowsFailWithoutInventingCursor(string relation, int total)
    {
        var transport = new RecordingTransport { SearchResponse = Hits.Replace("\"value\":1,\"relation\":\"eq\"", $"\"value\":{total},\"relation\":\"{relation}\"") };
        using var provider = Services(transport);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "hello", 1), s_context, default);
        Assert.Equal(CandidateFailure.InternalFailure, Assert.IsType<CandidateResult.Failure>(result).Kind);
    }

    [Fact]
    public async Task UnfilteredAliasFailsBeforeSearch()
    {
        var transport = new RecordingTransport { AliasResponse = """{"generation-1":{"aliases":{"test-read":{"is_write_index":false}}}}""" };
        using var provider = Services(transport);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(new TextCandidateRequest(SearchMode.Text, "x", 1), s_context, default);
        Assert.Equal(CandidateFailure.DependencyUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Single(transport.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("01")]
    [InlineData("+1")]
    [InlineData("abc")]
    [InlineData("9223372036854775808")]
    public async Task InvalidRootIdentifiersAreRejected(string id)
    {
        var transport = new RecordingTransport { SearchResponse = Hits.Replace("\"_id\":\"42\"", $"\"_id\":\"{id}\"") };
        using var provider = Services(transport);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "x", 10), s_context, default);
        Assert.Equal(CandidateFailure.InternalFailure, Assert.IsType<CandidateResult.Failure>(result).Kind);
    }

    [Fact]
    public async Task DuplicateRootIdentifiersAreRejected()
    {
        var transport = new RecordingTransport
        {
            SearchResponse = Hits.Replace("\"value\":1", "\"value\":2")
                .Replace("[{\"_id\":\"42\"}]", "[{\"_id\":\"42\"},{\"_id\":\"42\"}]"),
        };
        using var provider = Services(transport);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "x", 10), s_context, default);
        Assert.Equal(CandidateFailure.InternalFailure, Assert.IsType<CandidateResult.Failure>(result).Kind);
    }

    [Fact]
    public async Task EmptySearchReturnsExactZero()
    {
        var transport = new RecordingTransport
        {
            SearchResponse = Hits.Replace("\"value\":1", "\"value\":0").Replace("[{\"_id\":\"42\"}]", "[]"),
        };
        using var provider = Services(transport);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "x", 10), s_context, default);
        var page = Assert.IsType<CandidateResult.Success>(result).Page;
        Assert.Empty(page.Hits);
        Assert.Equal(0, page.CandidateCount!.Value);
        Assert.Equal(CountRelation.Exact, page.CandidateCount.Relation);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task SearchEngineUnavailableReturnsControlledFailure()
    {
        var transport = new RecordingTransport { SearchStatus = HttpStatusCode.ServiceUnavailable };
        using var provider = Services(transport);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "x", 10), s_context, default);
        Assert.Equal(CandidateFailure.DependencyUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
    }

    [Fact]
    public async Task CancellationPropagatesBeforeIo()
    {
        var transport = new RecordingTransport();
        using var provider = Services(transport);
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "x", 1), s_context, source.Token));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task MissingAliasReturnsControlledFailure()
    {
        var transport = new RecordingTransport { AliasStatus = HttpStatusCode.NotFound };
        using var provider = Services(transport);
        var result = await provider.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "x", 1), s_context, default);
        Assert.Equal(CandidateFailure.DependencyUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Single(transport.Requests);
    }

    private static string Window(string pit, string relation, params long[] ids) => JsonSerializer.Serialize(new
    {
        pit_id = pit,
        timed_out = false,
        _shards = new { total = 1, successful = 1, failed = 0 },
        hits = new { total = new { value = 3, relation }, hits = ids.Select(id => new { _id = id.ToString(System.Globalization.CultureInfo.InvariantCulture), sort = new long[] { 1, id, 7 } }) },
    });

    private static string WindowWithTotal(string pit, string relation, long total, params long[] ids) => JsonSerializer.Serialize(new
    {
        pit_id = pit,
        timed_out = false,
        _shards = new { total = 1, successful = 1, failed = 0 },
        hits = new { total = new { value = total, relation }, hits = ids.Select(id => new { _id = id.ToString(System.Globalization.CultureInfo.InvariantCulture), sort = new long[] { 1, id, 7 } }) },
    });

    private static string SortWindow(bool openSearch, IEnumerable<long> ids, IEnumerable<long> values)
    {
        var hits = ids.Zip(values).Select(pair =>
        {
            var sort = new JsonArray(pair.Second, pair.First);
            if (!openSearch) { sort.Add(7); }
            return new JsonObject
            {
                ["_id"] = pair.First.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["sort"] = sort,
            };
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            pit_id = "rotated",
            timed_out = false,
            _shards = new { total = 1, successful = 1, failed = 0 },
            hits = new { total = new { value = 3, relation = "eq" }, hits },
        });
    }

    [Theory]
    [InlineData("eq", CountRelation.Exact)]
    [InlineData("gte", CountRelation.AtLeast)]
    public async Task TraversesRotatedSnapshotAndRejectsChangedContext(string relation, CountRelation expected)
    {
        var transport = new RecordingTransport { SearchResponse = Window("second", relation, 2, 10) };
        using var services = Services(transport);
        var search = services.GetRequiredService<CandidateSearch>();
        var request = new TextCandidateRequest(SearchMode.Title, "hello", 1);
        async Task<CandidatePage> Page(TextCandidateRequest input) =>
            Assert.IsType<CandidateResult.Success>(await search.SearchAsync(input, s_context, default)).Page;
        var first = await Page(request);
        Assert.Equal(1, Assert.Single(first.Hits).CandidateRank);
        Assert.Null(transport.Closed);
        var resume = request with { Cursor = first.NextCursor };
        Assert.NotNull(resume.Cursor);
        var corrupted = resume.Cursor[..10] + (resume.Cursor[10] == 'A' ? "B" : "A") + resume.Cursor[11..];
        int before = transport.Requests.Count;
        foreach (var changed in new[] { resume with { QueryText = "other" }, resume with { Mode = SearchMode.Advanced },
            resume with { Sort = new(SortField.Created, SortDirection.Asc) }, resume with { Limit = 2 },
            resume with { Cursor = corrupted }, resume with { Cursor = "2.invalid" } })
        {
            Assert.Equal(CandidateFailure.InvalidContinuation, Assert.IsType<CandidateResult.Failure>(
                await search.SearchAsync(changed, s_context, default)).Kind);
        }
        Assert.Equal(CandidateFailure.InvalidContinuation, Assert.IsType<CandidateResult.Failure>(
            await search.SearchAsync(resume, s_context with { TrustedCallerId = "other" }, default)).Kind);
        Assert.Equal(before, transport.Requests.Count);
        transport.SearchResponse = Window("third", relation, 10, 9007199254740993);
        var middle = await Page(resume);
        var body = JsonNode.Parse(transport.Body)!;
        Assert.Equal("second", (string?)body["pit"]!["id"]);
        // Only autocomplete shortens its snapshots; candidate snapshots keep their lifetime.
        Assert.Equal("120s", (string?)body["pit"]!["keep_alive"]);
        Assert.Equal("[1,2,7]", body["search_after"]!.ToJsonString());
        Assert.Equal(true, (bool?)body["query"]!["bool"]!["must_not"]!["term"]!["search_deleted"]);
        Assert.Equal(2, Assert.Single(middle.Hits).CandidateRank);
        transport.SearchResponse = Window("last", relation, 9007199254740993);
        var last = await Page(resume with { Cursor = middle.NextCursor });
        Assert.Equal(expected, last.CandidateCount!.Relation);
        Assert.Equal(3, last.CandidateCount.Value);
        Assert.Equal(3, Assert.Single(last.Hits).CandidateRank);
        Assert.False(last.HasMore);
        Assert.Equal("last", transport.Closed);
        transport.SearchStatus = HttpStatusCode.NotFound;
        Assert.Equal(CandidateFailure.ExpiredContinuation, Assert.IsType<CandidateResult.Failure>(
            await search.SearchAsync(resume, s_context, default)).Kind);
    }

    [Fact]
    public async Task ExpiredAuthenticatedCursorIsRejectedBeforeIo()
    {
        var transport = new RecordingTransport();
        using var services = Services(transport);
        var request = new TextCandidateRequest(SearchMode.Text, "x", 1);
        var cursor = services.GetRequiredService<CandidateCursor>().Protect(new SnapshotPosition("pit",
            JsonSerializer.SerializeToElement(new[] { 1, 2, 7 }), 1, 3, true, 1, null, null), request, s_context.TrustedCallerId);
        var result = await services.GetRequiredService<CandidateSearch>().SearchAsync(request with { Cursor = cursor }, s_context, default);
        Assert.Equal(CandidateFailure.ExpiredContinuation, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("[1,42]")]
    [InlineData("[1,43,0]")]
    [InlineData("[null,42,0]")]
    [InlineData("[1,42,0.5]")]
    public async Task InvalidSortTuplesCloseTheSnapshot(string sort)
    {
        var transport = new RecordingTransport { SearchResponse = Hits.Replace("\"_id\":\"42\"", $"\"_id\":\"42\",\"sort\":{sort}") };
        using var services = Services(transport);
        var result = await services.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "hello", 2), s_context, default);
        Assert.Equal(CandidateFailure.InternalFailure, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Equal("initial", transport.Closed);
    }

    [Fact]
    public async Task PartialShardsCloseRotatedSnapshot()
    {
        var transport = new RecordingTransport { SearchResponse = Window("rotated", "eq", 2, 10).Replace("\"failed\":0", "\"failed\":1") };
        using var services = Services(transport);
        var result = await services.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "hello", 1), s_context, default);
        Assert.IsType<CandidateResult.Failure>(result);
        Assert.Equal("rotated", transport.Closed);
    }

    [Fact]
    public async Task CallerCancellationDuringSearchClosesOpenedSnapshot()
    {
        using var source = new CancellationTokenSource();
        var transport = new RecordingTransport { BeforeSearch = source.Cancel };
        using var services = Services(transport);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => services.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "hello", 1), s_context, source.Token));
        Assert.Equal("initial", transport.Closed);
    }

    [Fact]
    public async Task OpenSearchUsesItsNativePitEndpointsAndTwoSortValues()
    {
        var transport = new RecordingTransport { SearchResponse = Window("rotated", "eq", 2, 10).Replace(",7]", "]") };
        using var services = Services(transport, openSearch: true);
        var search = services.GetRequiredService<CandidateSearch>();
        var request = new TextCandidateRequest(SearchMode.Title, "hello", 1);
        var first = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(request, s_context, default)).Page;
        Assert.Contains("POST test-read/_search/point_in_time?allow_partial_pit_creation=false&keep_alive=120s", transport.Requests);
        transport.SearchResponse = Window("last", "eq", 10, 100).Replace(",7]", "]");
        var second = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(request with { Cursor = first.NextCursor }, s_context, default)).Page;
        Assert.Equal("[1,2]", JsonNode.Parse(transport.Body)!["search_after"]!.ToJsonString());
        transport.SearchResponse = Window("last", "eq", 100).Replace(",7]", "]");
        var third = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(request with { Cursor = second.NextCursor }, s_context, default)).Page;
        Assert.False(third.HasMore);
        Assert.Equal("DELETE _search/point_in_time", transport.Requests.Last());
        Assert.Equal("last", transport.Closed);
    }

    [Fact]
    public async Task CorrelationIdPropagatesAcrossPitContinuationAndCleanup()
    {
        var correlationId = Guid.NewGuid();
        var transport = new RecordingTransport { SearchResponse = Window("rotated", "eq", 2, 10) };
        using var services = Services(transport);
        var search = services.GetRequiredService<CandidateSearch>();
        var context = s_context with { CorrelationId = correlationId };
        var request = new TextCandidateRequest(SearchMode.Title, "hello", 1);

        var first = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(request, context, default)).Page;
        transport.SearchResponse = Window("rotated-last", "eq", 10, 100);
        var second = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(
            request with { Cursor = first.NextCursor }, context, default)).Page;
        transport.SearchResponse = Window("last", "eq", 100);
        var third = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(
            request with { Cursor = second.NextCursor }, context, default)).Page;

        Assert.False(third.HasMore);
        Assert.Equal(6, transport.Requests.Count);
        Assert.Contains("GET _alias/test-read", transport.Requests);
        Assert.Contains("POST test-read/_pit?allow_partial_search_results=false&keep_alive=120s", transport.Requests);
        Assert.Equal(3, transport.Requests.Count(request => request.StartsWith("POST _search?", StringComparison.Ordinal)));
        Assert.Equal("DELETE _pit", transport.Requests.Last());
        Assert.All(transport.CorrelationIds, value => Assert.Equal(correlationId.ToString("D"), value));
    }

    [Fact]
    public async Task StemmedAdvancedPatternIsNormalizedOnEveryContinuationPage()
    {
        var transport = new RecordingTransport
        {
            AnalyzeResponse = """{"tokens":[{"token":"copi"}]}""",
            SearchResponses = new Queue<string>(
            [
                WindowWithTotal("initial", "eq", 2, 1, 2),
                WindowWithTotal("rotated", "eq", 2, 2),
            ]),
        };
        using var services = Services(transport, language: "English");
        var search = services.GetRequiredService<CandidateSearch>();
        var request = new TextCandidateRequest(SearchMode.Advanced, "title:copy*", 1);

        var first = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(request, s_context, default)).Page;
        var second = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(
            request with { Cursor = first.NextCursor }, s_context, default)).Page;

        Assert.Equal(1, Assert.Single(first.Hits).RootDocumentId);
        Assert.Equal(2, Assert.Single(second.Hits).RootDocumentId);
        Assert.Equal(2, transport.SearchBodies.Count);
        Assert.All(transport.SearchBodies, body => Assert.Contains("copi", body, StringComparison.Ordinal));
        Assert.Equal(2, transport.Requests.Count(path => path == "POST test-read/_analyze"));
    }

    [Fact]
    public async Task ConcurrentSearchesKeepCorrelationIdsIsolated()
    {
        var firstCorrelationId = Guid.NewGuid();
        var secondCorrelationId = Guid.NewGuid();
        var transport = new RecordingTransport();
        using var services = Services(transport);
        var search = services.GetRequiredService<CandidateSearch>();
        var request = new TextCandidateRequest(SearchMode.Text, "hello", 10);

        var results = await Task.WhenAll(
            search.SearchAsync(request, s_context with { CorrelationId = firstCorrelationId }, default),
            search.SearchAsync(request, s_context with { CorrelationId = secondCorrelationId }, default));

        Assert.All(results, result => Assert.IsType<CandidateResult.Success>(result));
        Assert.Equal(8, transport.CorrelationIds.Count);
        Assert.Equal(4, transport.CorrelationIds.Count(value => value == firstCorrelationId.ToString("D")));
        Assert.Equal(4, transport.CorrelationIds.Count(value => value == secondCorrelationId.ToString("D")));
    }

    [Fact]
    public async Task MissingKeyFailsClosedWhenAnotherPageExists()
    {
        var transport = new RecordingTransport { SearchResponse = Window("rotated", "eq", 2, 10) };
        using var services = Services(transport, configureKey: false);
        var result = await services.GetRequiredService<CandidateSearch>().SearchAsync(
            new TextCandidateRequest(SearchMode.Text, "hello", 1), s_context, default);
        Assert.Equal(CandidateFailure.CapabilityUnavailable, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Equal("rotated", transport.Closed);
    }

    private static ServiceProvider Services(RecordingTransport transport, string read = "test-read", bool openSearch = false,
        bool configureKey = true, string? language = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SearchIndex:ReadAlias"] = read,
            ["SearchIndex:Language"] = language,
            ["CandidatePagination:Key"] = configureKey ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) : null,
            ["SearchEngine:Provider"] = openSearch ? "OpenSearch" : "Elasticsearch",
            ["SearchIndex:WriteAlias"] = "test-write",
        }).Build();
        var services = new ServiceCollection();
        services.AddSearchEngine(configuration);
        services.AddSingleton<ISearchEngineTransport>(transport);
        return services.BuildServiceProvider();
    }

    private sealed class RecordingTransport : ISearchEngineTransport
    {
        private readonly object _requestLock = new();
        public List<string> Requests { get; } = [];
        public List<string?> CorrelationIds { get; } = [];
        public string Body { get; private set; } = "";
        public HttpStatusCode AliasStatus { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode SearchStatus { get; set; } = HttpStatusCode.OK;
        public string AliasResponse { get; init; } = Alias;
        public string MappingResponse { get; init; } =
            """{"generation-v3":{"mappings":{"_meta":{"paperless_schema_version":"3"},"properties":{"added_epoch_micros":{"type":"long"},"modified_epoch_micros":{"type":"long"}}}}}""";
        public string SearchResponse { get; set; } = Hits;
        public string AnalyzeResponse { get; init; } = """{"tokens":[{"token":"copi"}]}""";
        public Queue<string> SearchResponses { get; init; } = new();
        public List<string> SearchBodies { get; } = [];

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_requestLock)
            {
                Requests.Add($"{request.Method} {request.RequestUri}");
                CorrelationIds.Add(request.Headers.TryGetValues("X-Correlation-Id", out var values) ? values.Single() : null);
            }
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.ToString().EndsWith("/_mapping", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MappingResponse) };
                }
                return new HttpResponseMessage(AliasStatus) { Content = new StringContent(AliasResponse) };
            }
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.ToString().EndsWith("/_analyze", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AnalyzeResponse) };
            }
            if (request.RequestUri!.ToString().StartsWith("test-read/_pit", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"initial"}""") };
            }
            if (request.RequestUri!.ToString().StartsWith("test-read/_search/point_in_time?", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"pit_id":"initial"}""") };
            }
            if (request.Method == HttpMethod.Delete)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                Closed = (string?)(body["id"] ?? body["pit_id"]![0]);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            BeforeSearch?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            SearchBodies.Add(Body);
            var response = JsonNode.Parse(SearchResponses.Count > 0 ? SearchResponses.Dequeue() : SearchResponse)!;
            foreach (var hit in response["hits"]!["hits"]!.AsArray())
            {
                if (hit!["sort"] is null)
                {
                    long.TryParse((string?)hit["_id"], out long id);
                    hit["sort"] = new JsonArray(1, id, 0);
                }
            }
            return new HttpResponseMessage(SearchStatus) { Content = new StringContent(response.ToJsonString()) };
        }

        public Action? BeforeSearch { get; init; }
        public string? Closed { get; private set; }

    }
}
