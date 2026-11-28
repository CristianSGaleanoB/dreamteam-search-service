using SearchService.Api.Contracts;
using SearchService.Application.Abstractions;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;

namespace SearchService.Api.Tests.Search;

public class CandidateSearchTests
{
    private static readonly CandidateExecutionContext s_context = new("component-test-caller", Guid.NewGuid(),
        new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private sealed class Spy : ICandidateQueryExecutor
    {
        internal Func<CancellationToken, Task<CandidateResult>> OnExecute { get; init; } =
            _ => throw new InvalidOperationException("Unexpected execution.");
        internal SimpleQuery? Query { get; private set; }
        internal TextCandidateRequest? Request { get; private set; }
        internal CandidateExecutionContext? Context { get; private set; }
        internal CancellationToken Token { get; private set; }

        public Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, SimpleQuery query, CandidateExecutionContext context,
            CancellationToken cancellationToken)
        {
            Request = request;
            Query = query;
            Context = context;
            Token = cancellationToken;
            return OnExecute(cancellationToken);
        }
        public Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, AdvancedQuery query, CandidateExecutionContext context,
            CancellationToken cancellationToken)
        {
            Request = request;
            Context = context;
            Token = cancellationToken;
            return OnExecute(cancellationToken);
        }
        internal MoreLikeCandidateRequest? Similar { get; private set; }
        public Task<CandidateResult> ExecuteAsync(MoreLikeCandidateRequest request, CandidateExecutionContext context,
            CancellationToken cancellationToken)
        {
            Similar = request;
            Context = context;
            Token = cancellationToken;
            return OnExecute(cancellationToken);
        }
    }

    [Theory]
    [InlineData(SearchMode.Text, "")]
    [InlineData(SearchMode.Title, "   \t ")]
    [InlineData(SearchMode.Text, "  ([: \" e\u0301 東京 💡  ")]
    public async Task DelegatesOriginalTextSortContextAndToken(SearchMode mode, string query)
    {
        using var source = new CancellationTokenSource();
        CandidateResult result = new CandidateResult.Success(new CandidatePage([new(10, 20)], null));
        var spy = new Spy { OnExecute = _ => Task.FromResult(result) };
        var request = new TextCandidateRequest(mode, query, 1000, new(SortField.Added, SortDirection.Asc), " token ");
        Assert.Same(result, await new CandidateSearch(spy).SearchAsync(request, s_context, source.Token));
        Assert.Equal(request, spy.Request);
        Assert.Equal(request.Sort, spy.Request!.EffectiveSort);
        Assert.Equal(s_context, spy.Context);
        Assert.Equal(source.Token, spy.Token);
    }

    [Fact]
    public async Task WireRequestReachesExecutorWithOriginalUnicodeAndReturnsSuppliedPage()
    {
        var request = CandidateJson.ReadRequest("""
            {"mode":"TITLE","queryText":"  e\u0301:[📚 ","limit":1e1,"cursor":" before "}
            """u8.ToArray());
        var spy = new Spy
        {
            OnExecute = _ => Task.FromResult<CandidateResult>(new CandidateResult.Success(
                new CandidatePage([new(9007199254740993L, 31)], " after "))),
        };

        var result = await new CandidateSearch(spy).SearchAsync(request, s_context, default);
        Assert.Equal("  e\u0301:[📚 ", spy.Request!.QueryText);
        Assert.Equal(SearchMode.Title, spy.Request.Mode);
        Assert.Equal(10, spy.Request.Limit);
        Assert.Equal("e:[📚", Assert.Single(spy.Query!.RequiredTokens).Literal);
        Assert.Equal(" before ", spy.Request.Cursor);
        Assert.Null(spy.Request.Sort);
        var page = Assert.IsType<CandidateResult.Success>(result).Page;
        var decoded = CandidateJson.ReadPage(CandidateJson.WritePage(page));
        var hit = Assert.Single(decoded.Hits);
        Assert.Equal(9007199254740993L, hit.RootDocumentId);
        Assert.Equal(31L, hit.CandidateRank);
        Assert.Equal(" after ", decoded.NextCursor);
    }

    [Fact]
    public void MissingSortDefaultsToBestRelevanceFirst()
    {
        var request = new TextCandidateRequest(SearchMode.Text, "x", 1);
        Assert.Null(request.Sort);
        Assert.Equal(new CandidateSort(SortField.Relevance, SortDirection.Desc), request.EffectiveSort);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void LimitIsInclusive(int limit, bool valid) =>
        Assert.Equal(valid, CandidateValidation.Validate(new TextCandidateRequest(SearchMode.Title, "", limit)).Count == 0);

    [Theory]
    [InlineData(4096, 0, true)]
    [InlineData(4097, 0, false)]
    [InlineData(0, 4096, true)]
    [InlineData(0, 4097, false)]
    [InlineData(1, 4095, true)]
    [InlineData(1, 4096, false)]
    public void TextAndCursorLengthsCountUnicodeScalars(int bmp, int supplementary, bool valid)
    {
        string value = new string('é', bmp) + string.Concat(Enumerable.Repeat("📚", supplementary));
        var issues = CandidateValidation.Validate(new TextCandidateRequest(SearchMode.Advanced, value, 10, Cursor: value));
        Assert.Equal(!valid, issues.Any(issue => issue.Field == "queryText"));
        Assert.Equal(!valid, issues.Any(issue => issue.Field == "cursor"));
    }

    [Fact]
    public async Task MultipleInvalidFieldsProduceSafeIssuesBeforeExecution()
    {
        var request = new TextCandidateRequest((SearchMode)42, "private-text\uD800", 0,
            new((SortField)99, (SortDirection)99), "\uDC00");
        var spy = new Spy();
        var failure = Assert.IsType<CandidateResult.Failure>(await new CandidateSearch(spy).SearchAsync(request, s_context, default));
        Assert.Equal(CandidateFailure.InvalidRequest, failure.Kind);
        Assert.Equal(new[] { "cursor", "limit", "mode", "queryText", "sort.direction", "sort.field" },
            failure.Issues!.Select(issue => issue.Field).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(failure.Issues!, issue => issue.Message.Contains("private-text"));
        Assert.Null(spy.Request);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task InvalidMoreLikeSeedIsNeverExecuted(long seed)
    {
        var spy = new Spy();
        var result = await new CandidateSearch(spy).SearchAsync(new MoreLikeCandidateRequest(seed, 1), s_context, default);
        Assert.Equal(CandidateFailure.InvalidRequest, Assert.IsType<CandidateResult.Failure>(result).Kind);
        Assert.Null(spy.Similar);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(long.MaxValue)]
    public async Task MoreLikeIsDelegatedWithItsContext(long seed)
    {
        CandidateResult expected = new CandidateResult.Success(new CandidatePage([], null));
        var spy = new Spy { OnExecute = _ => Task.FromResult(expected) };
        var request = new MoreLikeCandidateRequest(seed, 1);
        Assert.Same(expected, await new CandidateSearch(spy).SearchAsync(request, s_context, default));
        Assert.Same(request, spy.Similar);
        Assert.Equal(s_context, spy.Context);
    }

    [Fact]
    public async Task AdvancedIsValidatedWithoutEnteringSimpleExecution()
    {
        var spy = new Spy { OnExecute = _ => Task.FromResult<CandidateResult>(new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable)) };
        var search = new CandidateSearch(spy);
        var request = new TextCandidateRequest(SearchMode.Advanced, "tag:x", 1);
        Assert.Equal(CandidateFailure.CapabilityUnavailable,
            Assert.IsType<CandidateResult.Failure>(await search.SearchAsync(request, s_context, default)).Kind);
        Assert.Equal(CandidateFailure.InvalidRequest,
            Assert.IsType<CandidateResult.Failure>(await search.SearchAsync(request with { Limit = 0 }, s_context, default)).Kind);
        Assert.Equal(request, spy.Request);
    }

    [Theory]
    [InlineData("asn:x created:bad", CandidateFailure.QueryValidation)]
    [InlineData("created:today OR tag:ok", CandidateFailure.CapabilityUnavailable)]
    public async Task AdvancedSemanticValidationIsIsolatedFromSimpleExecution(string source, CandidateFailure kind)
    {
        var spy = new Spy { OnExecute = _ => Task.FromResult<CandidateResult>(new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable)) };
        var request = new TextCandidateRequest(SearchMode.Advanced, source, 10, new(SortField.Created, SortDirection.Asc), "cursor");
        var context = new TemporalContext(DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc);
        var result = await new CandidateSearch(spy).SearchAsync(request, s_context, default, context);
        var failure = Assert.IsType<CandidateResult.Failure>(result);
        Assert.Equal(kind, failure.Kind);
        if (kind == CandidateFailure.QueryValidation)
        {
            Assert.Equal(new[] { QueryIssueKind.InvalidNumber, QueryIssueKind.InvalidDate }, failure.QueryIssues!.Select(i => i.Kind));
        }
        Assert.Equal(kind == CandidateFailure.QueryValidation, spy.Request is null);
    }

    [Fact]
    public void RejectsModeVariantMismatch()
    {
        Assert.NotEmpty(CandidateValidation.Validate(new TextCandidateRequest(SearchMode.MoreLike, "x", 1)));
        Assert.NotEmpty(CandidateValidation.Validate(new MoreLikeCandidateRequest(1, 1) with { Mode = SearchMode.Title }));
    }

    [Theory]
    [InlineData(CandidateFailure.QueryValidation)]
    [InlineData(CandidateFailure.InvalidContinuation)]
    [InlineData(CandidateFailure.ExpiredContinuation)]
    [InlineData(CandidateFailure.DependencyUnavailable)]
    [InlineData(CandidateFailure.Overload)]
    [InlineData(CandidateFailure.DeadlineElapsed)]
    [InlineData(CandidateFailure.InternalFailure)]
    public async Task PreservesClassifiedExecutionFailure(CandidateFailure kind)
    {
        CandidateResult failure = new CandidateResult.Failure(kind);
        var spy = new Spy { OnExecute = _ => Task.FromResult(failure) };
        var result = await new CandidateSearch(spy).SearchAsync(new TextCandidateRequest(SearchMode.Text, "x", 1), s_context, default);
        Assert.Same(failure, result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerCancellationPropagates(bool beforeExecution)
    {
        using var source = new CancellationTokenSource();
        var spy = new Spy
        {
            OnExecute = token =>
            {
                source.Cancel();
                return Task.FromCanceled<CandidateResult>(token);
            },
        };
        if (beforeExecution)
        {
            source.Cancel();
        }
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CandidateSearch(spy)
            .SearchAsync(new TextCandidateRequest(SearchMode.Text, "", 1), s_context, source.Token));
        Assert.Equal(source.Token, exception.CancellationToken);
        Assert.Equal(beforeExecution, spy.Request is null);
    }
}
