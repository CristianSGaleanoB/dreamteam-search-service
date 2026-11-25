using System.Text.Json;

namespace SearchService.Application.Indexing;

public enum IndexingOutcome { Applied, Duplicate, Stale, Invalid, Conflict, RetryableFailure, TerminalFailure, IncompatibleDestination }

public interface IIndexingOperation
{
    Task<IndexingOutcome> ApplyAsync(JsonElement envelope, CancellationToken cancellationToken);
}
