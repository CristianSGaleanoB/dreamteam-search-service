using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace SearchService.Infrastructure.Messaging;

public sealed record IndexingDelivery(string Id, string? Payload, bool Recovered);

public interface IIndexingStream : IDeliveryControl
{
    Task EnsureGroupAsync(CancellationToken cancellation);
    Task<IReadOnlyList<IndexingDelivery>> ReadAsync(CancellationToken cancellation);
    Task AcknowledgeAsync(string id, CancellationToken cancellation);
}

public sealed partial class ValkeyIndexingStream(IOptions<IndexingConsumerOptions> settings, ILogger<ValkeyIndexingStream>? logger = null) : IIndexingStream, IAsyncDisposable
{
    private readonly IndexingConsumerOptions _options = settings.Value;
    private Task<ConnectionMultiplexer>? _connection;
    private RedisValue _reclaimCursor = "0-0";
    private bool _readNewFirst = true;
    private readonly ILogger<ValkeyIndexingStream> _log = logger ?? NullLogger<ValkeyIndexingStream>.Instance;
    private static readonly UTF8Encoding s_strictUtf8 = new(false, true);

    private async Task<IDatabase> DatabaseAsync(CancellationToken cancellation)
    {
        if (_connection is null || _connection.IsFaulted || _connection.IsCanceled)
        {
            var config = new ConfigurationOptions { AbortOnConnectFail = true, ConnectRetry = 0, ConnectTimeout = _options.TimeoutMilliseconds, AsyncTimeout = _options.TimeoutMilliseconds, SyncTimeout = _options.TimeoutMilliseconds, Ssl = _options.Tls, SslHost = _options.TlsHost, User = _options.Username, Password = _options.Password, BacklogPolicy = BacklogPolicy.FailFast };
            config.EndPoints.Add(_options.Host, _options.Port);
            _connection = ConnectionMultiplexer.ConnectAsync(config);
        }
        return (await _connection.WaitAsync(cancellation)).GetDatabase();
    }

    public async Task EnsureGroupAsync(CancellationToken cancellation)
    {
        var db = await DatabaseAsync(cancellation);
        try { await db.StreamCreateConsumerGroupAsync(_options.Stream, _options.Group, "0-0", true).WaitAsync(cancellation); }
        catch (RedisServerException e) when (e.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal)) { }
    }

    public async Task<IReadOnlyList<IndexingDelivery>> ReadAsync(CancellationToken cancellation)
    {
        var db = await DatabaseAsync(cancellation);
        // Alternate priorities so a large backlog of pending or new entries cannot
        // permanently prevent the other category from making progress.
        bool preferNew = _readNewFirst;
        _readNewFirst = !_readNewFirst;
        if (preferNew)
        {
            var fresh = await db.StreamReadGroupAsync(_options.Stream, _options.Group, _options.Consumer, ">", _options.BatchSize).WaitAsync(cancellation);
            if (fresh.Length > 0)
            {
                return ConvertEntries(fresh, false);
            }
        }

        // XAUTOCLAIM removes deleted IDs from the PEL even if the client loses
        // the reply. Record that integrity signal in the same broker operation.
        const string RecoverScript = """
            local result = redis.call('XAUTOCLAIM', KEYS[1], ARGV[1], ARGV[2], ARGV[3], ARGV[4], 'COUNT', ARGV[5])
            for _, id in ipairs(result[3] or {}) do
                redis.call('HSET', KEYS[2], id, 'MissingSource')
            end
            return result
            """;
        var reply = ((RedisResult[]?)(await db.ScriptEvaluateAsync(RecoverScript, [_options.Stream, ControlKey("lost")],
            [_options.Group, _options.Consumer, _options.ReclaimMilliseconds, _reclaimCursor, _options.BatchSize]).WaitAsync(cancellation)))!;
        _reclaimCursor = (string?)reply[0];
        if (reply.Length >= 3)
        {
            foreach (var missing in ((RedisResult[]?)reply[2])!)
            {
                _log.LogError("Indexing synchronization integrity failure: missing delivery {DeliveryId}", missing.ToString());
            }
        }
        var recovered = ((RedisResult[]?)reply[1])!;
        if (recovered.Length > 0)
        {
            return recovered.Select(row =>
            {
                var parts = ((RedisResult[]?)row)!;
                var fields = ((RedisResult[]?)parts[1])!;
                return new IndexingDelivery(parts[0].ToString(),
                    fields.Length == 2 && fields[0].ToString() == "envelope" ? Decode((byte[]?)fields[1]) : null, true);
            }).ToArray();
        }
        if (preferNew)
        {
            return [];
        }
        var entries = await db.StreamReadGroupAsync(_options.Stream, _options.Group, _options.Consumer, ">", _options.BatchSize).WaitAsync(cancellation);
        return ConvertEntries(entries, false);
    }

    private IReadOnlyList<IndexingDelivery> ConvertEntries(StreamEntry[] entries, bool recovered)
    {
        return entries.Select(entry =>
        {
            var fields = entry.Values;
            return new IndexingDelivery(entry.Id.ToString(),
                fields.Length == 1 && fields[0].Name == "envelope" ? Decode((byte[]?)fields[0].Value) : null, recovered);
        }).ToArray();
    }

    private string? Decode(byte[]? bytes)
    {
        if (bytes is null || bytes.Length > _options.MaxPayloadBytes)
        {
            return null;
        }
        try { return s_strictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    public async Task AcknowledgeAsync(string id, CancellationToken cancellation)
    {
        var db = await DatabaseAsync(cancellation);
        const string CompleteScript = """
            local ack = redis.call('XACK', KEYS[1], ARGV[1], ARGV[2])
            redis.call('HDEL', KEYS[2], ARGV[2])
            return ack
            """;
        var acknowledged = (long)await db.ScriptEvaluateAsync(CompleteScript, [_options.Stream, ControlKey("attempts")],
            [_options.Group, id]).WaitAsync(cancellation);
        if (acknowledged == 0)
        {
            _log.LogWarning("Delivery {DeliveryId} was already absent from the pending list", id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            try { await (await _connection).DisposeAsync(); }
            catch (RedisException) { }
        }
    }
}
