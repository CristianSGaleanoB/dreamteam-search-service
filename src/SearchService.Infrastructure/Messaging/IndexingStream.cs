using System.Text;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace SearchService.Infrastructure.Messaging;

public sealed record IndexingDelivery(string Id, string? Payload, bool Recovered);

public interface IIndexingStream
{
    Task EnsureGroupAsync(CancellationToken cancellation);
    Task<IReadOnlyList<IndexingDelivery>> ReadAsync(CancellationToken cancellation);
    Task AcknowledgeAsync(string id, CancellationToken cancellation);
}

public sealed class ValkeyIndexingStream(IOptions<IndexingConsumerOptions> settings) : IIndexingStream, IAsyncDisposable
{
    private readonly IndexingConsumerOptions options = settings.Value;
    private Task<ConnectionMultiplexer>? connection;
    private RedisValue reclaimCursor = "0-0";

    private async Task<IDatabase> DatabaseAsync(CancellationToken cancellation)
    {
        if (connection is null || connection.IsFaulted || connection.IsCanceled)
        {
            var config = new ConfigurationOptions { AbortOnConnectFail = true, ConnectRetry = 0, ConnectTimeout = options.TimeoutMilliseconds, AsyncTimeout = options.TimeoutMilliseconds, SyncTimeout = options.TimeoutMilliseconds, Ssl = options.Tls, SslHost = options.TlsHost, User = options.Username, Password = options.Password, BacklogPolicy = BacklogPolicy.FailFast };
            config.EndPoints.Add(options.Host, options.Port);
            connection = ConnectionMultiplexer.ConnectAsync(config);
        }
        return (await connection.WaitAsync(cancellation)).GetDatabase();
    }

    public async Task EnsureGroupAsync(CancellationToken cancellation)
    {
        var db = await DatabaseAsync(cancellation);
        try { await db.StreamCreateConsumerGroupAsync(options.Stream, options.Group, "0-0", true).WaitAsync(cancellation); }
        catch (RedisServerException e) when (e.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal)) { }
    }

    public async Task<IReadOnlyList<IndexingDelivery>> ReadAsync(CancellationToken cancellation)
    {
        var db = await DatabaseAsync(cancellation);
        var claimed = await db.StreamAutoClaimAsync(options.Stream, options.Group, options.Consumer, options.ReclaimMilliseconds, reclaimCursor, options.BatchSize).WaitAsync(cancellation);
        reclaimCursor = claimed.NextStartId;
        var entries = claimed.ClaimedEntries;
        bool recovered = entries.Length > 0;
        if (!recovered) entries = await db.StreamReadGroupAsync(options.Stream, options.Group, options.Consumer, ">", options.BatchSize).WaitAsync(cancellation);
        return entries.Select(e =>
        {
            var fields = e.Values;
            var payload = fields.Length == 1 && fields[0].Name == "envelope" ? fields[0].Value.ToString() : null;
            if (payload is not null && Encoding.UTF8.GetByteCount(payload) > options.MaxPayloadBytes) payload = null;
            return new IndexingDelivery(e.Id.ToString(), payload, recovered);
        }).ToArray();
    }

    public async Task AcknowledgeAsync(string id, CancellationToken cancellation)
    {
        var db = await DatabaseAsync(cancellation);
        await db.StreamAcknowledgeAsync(options.Stream, options.Group, id).WaitAsync(cancellation);
    }

    public async ValueTask DisposeAsync()
    {
        if (connection is not null)
        {
            try { await (await connection).DisposeAsync(); }
            catch (RedisException) { }
        }
    }
}
