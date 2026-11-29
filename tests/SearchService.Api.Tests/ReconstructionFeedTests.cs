using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SearchService.Api.Tests.Contracts;
using SearchService.Infrastructure.Reconstruction;

namespace SearchService.Api.Tests;

public sealed class ReconstructionFeedTests
{
    [Fact]
    public async Task Synthetic_snapshot_has_unique_event_ids_and_valid_canonical_schemas()
    {
        var path = FixturePath();
        using var feed = new FileReconstructionFeed(path, Digest(path));
        var events = await CollectAsync(feed);

        Assert.True(feed.IsComplete);
        Assert.Equal(2, events.Count);
        Assert.Equal(2, events.Select(item => item.GetProperty("eventId").GetGuid()).Distinct().Count());
        Assert.All(events, item =>
        {
            var schemaName = item.GetProperty("eventType").GetString() == "search.document-upsert.v1"
                ? "search-upsert" : "search-delete";
            Assert.True(ContractTestData.Evaluate(ContractTestData.IndexSchema(schemaName), item).IsValid);
        });
    }

    [Fact]
    public async Task Feed_records_the_verified_digest_and_requires_completion()
    {
        var source = await File.ReadAllTextAsync(FixturePath());
        var path = WriteSnapshot(source);
        try
        {
            using var feed = new FileReconstructionFeed(path, Digest(path).ToUpperInvariant());
            Assert.Equal(Digest(path), feed.Digest);
            Assert.False(feed.IsComplete);
            await CollectAsync(feed);
            Assert.True(feed.IsComplete);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("duplicate-root")]
    [InlineData("zero-revision")]
    [InlineData("zero-id")]
    [InlineData("missing-deleted")]
    [InlineData("too-many-roots")]
    public void Invalid_manifest_is_rejected(string mutation)
    {
        var path = WriteSnapshot(Header(mutation));
        try
        {
            Assert.Throws<InvalidDataException>(() => new FileReconstructionFeed(path, Digest(path)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Digest_mismatch_is_rejected()
    {
        var path = FixturePath();
        Assert.Throws<InvalidDataException>(() => new FileReconstructionFeed(path, new string('0', 64)));
    }

    [Fact]
    public async Task Missing_or_incorrect_completion_marker_is_rejected()
    {
        var fixture = await File.ReadAllTextAsync(FixturePath());
        var missing = WriteSnapshot(string.Join('\n', fixture.Split('\n').SkipLast(2)) + "\n");
        var incorrect = WriteSnapshot(fixture.Replace(
            "\"completedBoundary\":\"defe0027-dd96-44d6-a8c8-3ab0ff9c702c\"",
            "\"completedBoundary\":\"7f55b250-cd39-4c54-880a-5cb65f167fe1\"",
            StringComparison.Ordinal));
        try
        {
            using var missingFeed = new FileReconstructionFeed(missing, Digest(missing));
            await Assert.ThrowsAsync<EndOfStreamException>(() => CollectAsync(missingFeed));
            using var incorrectFeed = new FileReconstructionFeed(incorrect, Digest(incorrect));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(incorrectFeed));
        }
        finally
        {
            File.Delete(missing);
            File.Delete(incorrect);
        }
    }

    [Fact]
    public async Task Trailing_records_and_events_outside_the_manifest_are_rejected()
    {
        var fixture = await File.ReadAllTextAsync(FixturePath());
        var trailing = WriteSnapshot(fixture + "{}\n");
        var outsideManifest = WriteSnapshot(fixture.Replace(
            "\"rootDocumentId\":43,\"revision\":5",
            "\"rootDocumentId\":44,\"revision\":5",
            StringComparison.Ordinal));
        var wrongRevision = WriteSnapshot(fixture.Replace(
            "\"rootDocumentId\":43,\"revision\":5",
            "\"rootDocumentId\":43,\"revision\":6",
            StringComparison.Ordinal));
        var wrongDeletionState = WriteSnapshot(fixture.Replace(
            "\"Id\":43,\"Revision\":5,\"Deleted\":true",
            "\"Id\":43,\"Revision\":5,\"Deleted\":false",
            StringComparison.Ordinal));
        var lines = fixture.Split('\n');
        var duplicateEvent = WriteSnapshot(string.Join('\n', [lines[0], lines[1], lines[1], lines[2], lines[3], ""]));
        try
        {
            using var trailingFeed = new FileReconstructionFeed(trailing, Digest(trailing));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(trailingFeed));
            using var outsideFeed = new FileReconstructionFeed(outsideManifest, Digest(outsideManifest));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(outsideFeed));
            using var revisionFeed = new FileReconstructionFeed(wrongRevision, Digest(wrongRevision));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(revisionFeed));
            using var deletionFeed = new FileReconstructionFeed(wrongDeletionState, Digest(wrongDeletionState));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(deletionFeed));
            using var duplicateFeed = new FileReconstructionFeed(duplicateEvent, Digest(duplicateEvent));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(duplicateFeed));
        }
        finally
        {
            File.Delete(trailing);
            File.Delete(outsideManifest);
            File.Delete(wrongRevision);
            File.Delete(wrongDeletionState);
            File.Delete(duplicateEvent);
        }
    }

    [Fact]
    public async Task Malformed_json_and_invalid_utf8_are_rejected()
    {
        var malformed = WriteSnapshot(Header("valid") + "\n{\n");
        var invalidUtf8 = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(invalidUtf8, Encoding.UTF8.GetBytes(Header("valid") + "\n").Concat([(byte)0xff, (byte)0x0a]).ToArray());
            using var malformedFeed = new FileReconstructionFeed(malformed, Digest(malformed));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(malformedFeed));
            using var invalidFeed = new FileReconstructionFeed(invalidUtf8, Digest(invalidUtf8));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(invalidFeed));
        }
        finally
        {
            File.Delete(malformed);
            File.Delete(invalidUtf8);
        }
    }

    [Fact]
    public async Task Oversized_record_is_rejected_before_json_parsing()
    {
        var path = WriteSnapshot(Header("valid") + "\n" + new string(' ', FileReconstructionFeed.MaximumRecordBytes + 1));
        try
        {
            using var feed = new FileReconstructionFeed(path, Digest(path));
            await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(feed));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Target_names_must_be_isolated_and_bound_to_the_run_id()
    {
        var id = Guid.NewGuid();
        var target = $"paperless-rebuild-{id:N}";
        SearchService.Infrastructure.Reconstruction.Reconstruction.ValidateTarget(id, target, "paperless-read", "paperless-write");
        Assert.Throws<ArgumentException>(() => SearchService.Infrastructure.Reconstruction.Reconstruction.ValidateTarget(id, target, target + "-read", "paperless-write"));
        Assert.Throws<ArgumentException>(() => SearchService.Infrastructure.Reconstruction.Reconstruction.ValidateTarget(id, "existing-index", "paperless-read", "paperless-write"));
        Assert.Throws<ArgumentException>(() => SearchService.Infrastructure.Reconstruction.Reconstruction.ValidateTarget(Guid.Empty, target, "paperless-read", "paperless-write"));
    }

    [Fact]
    public void Persisted_run_is_bound_to_provider_environment_and_aliases()
    {
        var id = Guid.NewGuid();
        var target = $"paperless-rebuild-{id:N}";
        var endpoint = "https://search.internal:9200/paperless";
        var environment = SearchService.Infrastructure.Reconstruction.Reconstruction.CreateEnvironmentId(endpoint);
        var run = new RebuildRun(id.ToString("N"), "defe0027-dd96-44d6-a8c8-3ab0ff9c702c", new string('a', 64),
            "Elasticsearch", environment, target, "paperless-read", "paperless-write", target + "-read", target + "-write",
            1, 1, "Validated", "Passed");

        SearchService.Infrastructure.Reconstruction.Reconstruction.ValidateRunIdentity(
            run, id, "Elasticsearch", environment, "paperless-read", "paperless-write");
        Assert.Throws<InvalidDataException>(() => SearchService.Infrastructure.Reconstruction.Reconstruction.ValidateRunIdentity(
            run, id, "OpenSearch", environment, "paperless-read", "paperless-write"));
        Assert.Throws<InvalidDataException>(() => SearchService.Infrastructure.Reconstruction.Reconstruction.ValidateRunIdentity(
            run, id, "Elasticsearch", new string('b', 64), "paperless-read", "paperless-write"));
    }

    [Fact]
    public void A_signed_snapshot_is_authenticated_and_an_unsigned_one_is_not()
    {
        var path = FixturePath();
        var key = Encoding.ASCII.GetBytes(new string('k', 32));
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, File.ReadAllBytes(path)));

        using var signed = new FileReconstructionFeed(path, Digest(path), new SnapshotSignature(key, signature.ToUpperInvariant()));
        using var unsigned = new FileReconstructionFeed(path, Digest(path));

        Assert.True(signed.IsAuthenticated);
        Assert.False(unsigned.IsAuthenticated);
        var otherKey = Encoding.ASCII.GetBytes(new string('x', 32));
        Assert.Throws<InvalidDataException>(() =>
            new FileReconstructionFeed(path, Digest(path), new SnapshotSignature(otherKey, signature)));
    }

    [Fact]
    public void A_signing_key_is_loaded_without_its_newline_and_must_be_long_enough()
    {
        var signature = new string('a', 64);
        var valid = WriteSnapshot(new string('k', 32) + "\n");
        var tooShort = WriteSnapshot("short");
        try
        {
            Assert.Equal(32, SnapshotSignature.Load(valid, signature).Key.Length);
            Assert.Throws<InvalidOperationException>(() => SnapshotSignature.Load(tooShort, signature));
            Assert.Throws<InvalidOperationException>(() => SnapshotSignature.Load(null, signature));
            Assert.Throws<ArgumentException>(() => SnapshotSignature.Load(valid, "not-a-signature"));
        }
        finally
        {
            File.Delete(valid);
            File.Delete(tooShort);
        }
    }

    private static async Task<List<JsonElement>> CollectAsync(FileReconstructionFeed feed)
    {
        var events = new List<JsonElement>();
        await foreach (var item in feed.EventsAsync(CancellationToken.None)) { events.Add(item); }
        return events;
    }

    private static string FixturePath()
    {
        var repository = Directory.GetParent(ContractTestData.Root)!.Parent!.Parent!.FullName;
        return Path.Combine(repository, "docs", "reconstruction", "synthetic.ndjson");
    }

    private static string WriteSnapshot(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"search-reconstruction-{Guid.NewGuid():N}.ndjson");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string Header(string mutation) => mutation switch
    {
        "duplicate-root" => """{"boundary":"defe0027-dd96-44d6-a8c8-3ab0ff9c702c","manifest":[{"Id":42,"Revision":1,"Deleted":false},{"Id":42,"Revision":2,"Deleted":true}]}""",
        "zero-revision" => """{"boundary":"defe0027-dd96-44d6-a8c8-3ab0ff9c702c","manifest":[{"Id":42,"Revision":0,"Deleted":false}]}""",
        "zero-id" => """{"boundary":"defe0027-dd96-44d6-a8c8-3ab0ff9c702c","manifest":[{"Id":0,"Revision":1,"Deleted":false}]}""",
        "missing-deleted" => """{"boundary":"defe0027-dd96-44d6-a8c8-3ab0ff9c702c","manifest":[{"Id":42,"Revision":1}]}""",
        "too-many-roots" => $$"""{"boundary":"defe0027-dd96-44d6-a8c8-3ab0ff9c702c","manifest":[{{string.Join(',', Enumerable.Range(1, FileReconstructionFeed.MaximumManifestEntries + 1).Select(id => $$"""{"Id":{{id}},"Revision":1,"Deleted":false}"""))}}]}""",
        _ => """{"boundary":"defe0027-dd96-44d6-a8c8-3ab0ff9c702c","manifest":[]}""",
    };
}
