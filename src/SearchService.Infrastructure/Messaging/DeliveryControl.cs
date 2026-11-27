using System.Text.Json;
using StackExchange.Redis;

namespace SearchService.Infrastructure.Messaging;

public sealed record AttemptState(int Attempts, long NextEligible, string Reason);
public sealed record DeadLetter(string Stream, string DeliveryId, string Reason, int Attempts,
    long Timestamp, Guid? EventId, long? Revision);

public interface IDeliveryControl
{
    Task<AttemptState?> ReadAttemptAsync(string id, CancellationToken ct);
    Task SaveAttemptAsync(string id, AttemptState state, CancellationToken ct);
    Task<bool> IsTerminalAsync(string id, CancellationToken ct);
    Task RecordTerminalAsync(DeadLetter record, CancellationToken ct);
}

public sealed partial class ValkeyIndexingStream
{
    private string ControlKey(string kind) => $"{_options.Stream}:{_options.Group}:{kind}";

    public async Task<AttemptState?> ReadAttemptAsync(string id, CancellationToken ct)
    {
        var value = await (await DatabaseAsync(ct)).HashGetAsync(ControlKey("attempts"), id).WaitAsync(ct);
        return value.IsNull ? null : JsonSerializer.Deserialize<AttemptState>(value.ToString())
            ?? throw new InvalidDataException("Invalid retry state.");
    }

    public async Task SaveAttemptAsync(string id, AttemptState state, CancellationToken ct) =>
        await (await DatabaseAsync(ct)).HashSetAsync(ControlKey("attempts"), id, JsonSerializer.Serialize(state)).WaitAsync(ct);

    public async Task<bool> IsTerminalAsync(string id, CancellationToken ct) =>
        await (await DatabaseAsync(ct)).HashExistsAsync(ControlKey("dead"), id).WaitAsync(ct);

    public async Task RecordTerminalAsync(DeadLetter record, CancellationToken ct) =>
        await (await DatabaseAsync(ct)).HashSetAsync(ControlKey("dead"), record.DeliveryId,
            JsonSerializer.Serialize(record), When.NotExists).WaitAsync(ct);

    // The audit entry makes completed retries idempotent. Redis scripts do not roll
    // back XADD if the following HSET fails, so an uncertain partial replay may duplicate.
    public async Task<string> ReplayAsync(string id, CancellationToken ct)
    {
        const string ReplayScript = """
            if redis.call('HEXISTS', KEYS[2], ARGV[1]) == 0 then return false end
            local prior = redis.call('HGET', KEYS[3], ARGV[1])
            if prior then return prior end
            local rows = redis.call('XRANGE', KEYS[1], ARGV[1], ARGV[1])
            if #rows ~= 1 then return false end
            local fields = rows[1][2]
            if #fields ~= 2 or fields[1] ~= 'envelope' or #fields[2] > tonumber(ARGV[2]) then return false end
            local id = redis.call('XADD', KEYS[1], '*', 'envelope', fields[2])
            redis.call('HSET', KEYS[3], ARGV[1], id)
            return id
            """;
        var result = await (await DatabaseAsync(ct)).ScriptEvaluateAsync(ReplayScript,
            [_options.Stream, ControlKey("dead"), ControlKey("replays")], [id, _options.MaxPayloadBytes]).WaitAsync(ct);
        return (string?)result ?? throw new InvalidOperationException("Missing or unreplayable delivery.");
    }

    public async Task<string> StatusAsync(CancellationToken ct)
    {
        var db = await DatabaseAsync(ct);
        var pending = await db.StreamPendingAsync(_options.Stream, _options.Group).WaitAsync(ct);
        var attempts = await db.HashLengthAsync(ControlKey("attempts")).WaitAsync(ct);
        var dead = await db.HashLengthAsync(ControlKey("dead")).WaitAsync(ct);
        var lost = await db.HashLengthAsync(ControlKey("lost")).WaitAsync(ct);
        var replayed = await db.HashLengthAsync(ControlKey("replays")).WaitAsync(ct);
        return $"pending={pending.PendingMessageCount} oldestPendingId={pending.LowestPendingMessageId} attemptRecords={attempts} terminalRecords={dead} replayed={replayed} missing={lost}";
    }
}
