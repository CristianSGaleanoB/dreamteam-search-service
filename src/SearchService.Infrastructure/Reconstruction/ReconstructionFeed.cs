using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SearchService.Application.Indexing;

namespace SearchService.Infrastructure.Reconstruction;

public sealed record ManifestRoot(long Id, long Revision, bool Deleted);

public interface IReconstructionFeed
{
    string Boundary { get; }
    string Digest { get; }
    bool IsComplete { get; }
    IReadOnlyList<ManifestRoot> Manifest { get; }
    IAsyncEnumerable<JsonElement> EventsAsync(CancellationToken ct);
}

public sealed class FileReconstructionFeed : IReconstructionFeed, IDisposable
{
    public const int MaximumManifestEntries = 100_000;
    public const int MaximumRecordBytes = 16 * 1024 * 1024;
    public const long MaximumFileBytes = 256L * 1024 * 1024;

    private readonly FileStream _stream;
    private readonly byte[] _buffer = new byte[8192];
    private readonly HashSet<Guid> _eventIds = [];
    private readonly HashSet<long> _seenRoots = [];
    private readonly Dictionary<long, ManifestRoot> _roots;
    private int _bufferOffset;
    private int _bufferLength;
    private bool _enumerated;
    private int _processed;

    public string Boundary { get; }
    public string Digest { get; }
    public bool IsComplete { get; private set; }
    public IReadOnlyList<ManifestRoot> Manifest { get; }

    /// <summary>The verified bytes carry a valid Paperless signature.</summary>
    public bool IsAuthenticated { get; }

    public FileReconstructionFeed(string path, string expectedDigest, SnapshotSignature? signature = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsValidDigest(expectedDigest))
        {
            throw new ArgumentException("A snapshot path and SHA-256 digest are required.");
        }

        FileStream? snapshot = null;
        try
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length is <= 0 or > MaximumFileBytes)
            {
                throw new InvalidDataException("Snapshot size is outside the supported bounds.");
            }

            var snapshotPath = Path.Combine(Path.GetTempPath(), $"search-reconstruction-{Guid.NewGuid():N}.ndjson");
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = 8192,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose,
            };
            if (!OperatingSystem.IsWindows())
            {
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            snapshot = new FileStream(snapshotPath, fileOptions);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var authentication = signature is null
                ? null
                : IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, signature.Key);
            var buffer = new byte[8192];
            long copied = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) != 0)
            {
                copied += read;
                if (copied > MaximumFileBytes)
                {
                    throw new InvalidDataException("Snapshot size is outside the supported bounds.");
                }

                hash.AppendData(buffer, 0, read);
                authentication?.AppendData(buffer, 0, read);
                snapshot.Write(buffer, 0, read);
            }

            if (copied == 0)
            {
                throw new InvalidDataException("Snapshot is empty.");
            }

            snapshot.Flush();
            Digest = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!Digest.Equals(expectedDigest, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Snapshot digest mismatch.");
            }

            if (authentication is not null
                && !CryptographicOperations.FixedTimeEquals(authentication.GetHashAndReset(), signature!.Signature))
            {
                throw new InvalidDataException("Snapshot signature mismatch.");
            }

            IsAuthenticated = authentication is not null;

            snapshot.Position = 0;
            _stream = snapshot;
            Boundary = ParseHeader(ReadLineAsync(CancellationToken.None).GetAwaiter().GetResult(), out var roots);
            Manifest = Array.AsReadOnly(roots.ToArray());
            _roots = Manifest.ToDictionary(root => root.Id);
            snapshot = null;
        }
        catch
        {
            snapshot?.Dispose();
            throw;
        }
    }

    public async IAsyncEnumerable<JsonElement> EventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (_enumerated)
        {
            throw new InvalidOperationException("A reconstruction feed can only be enumerated once.");
        }

        _enumerated = true;
        while (await ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            using var document = ParseRecord(line);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("completedBoundary", out var completion))
            {
                if (!UniqueProperties(root) || root.EnumerateObject().Count() != 1
                    || completion.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(completion.GetString(), out var completed)
                    || completed == Guid.Empty
                    || completed.ToString("D") != Boundary
                    || await ReadLineAsync(ct) is not null)
                {
                    throw new InvalidDataException("Invalid completion marker or trailing snapshot data.");
                }

                if (_processed != Manifest.Count || _seenRoots.Count != Manifest.Count)
                {
                    throw new InvalidDataException("Snapshot events do not match the manifest.");
                }

                IsComplete = true;
                yield break;
            }

            if (!IndexingValidation.TryValidate(root, out var validated) || validated is null
                || !_roots.TryGetValue(validated.RootDocumentId, out var expected)
                || expected.Revision != validated.Revision
                || expected.Deleted != (validated.Operation == IndexingOperation.Delete)
                || !_seenRoots.Add(validated.RootDocumentId)
                || !_eventIds.Add(validated.EventId))
            {
                throw new InvalidDataException("Snapshot contains an invalid or manifest-inconsistent event.");
            }

            _processed++;
            yield return root.Clone();
        }

        throw new EndOfStreamException("Snapshot is missing its successful completion marker.");
    }

    private async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        using var record = new MemoryStream();
        var hasBytes = false;
        while (true)
        {
            if (_bufferOffset == _bufferLength)
            {
                _bufferLength = await _stream.ReadAsync(_buffer, ct);
                _bufferOffset = 0;
                if (_bufferLength == 0)
                {
                    if (!hasBytes)
                    {
                        return null;
                    }

                    break;
                }
            }

            var value = _buffer[_bufferOffset++];
            if (value == (byte)'\n')
            {
                break;
            }

            hasBytes = true;
            if (record.Length >= MaximumRecordBytes)
            {
                throw new InvalidDataException("Snapshot record exceeds the configured limit.");
            }

            record.WriteByte(value);
        }

        var bytes = record.ToArray();
        if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
        {
            Array.Resize(ref bytes, bytes.Length - 1);
        }

        try
        {
            var line = new UTF8Encoding(false, true).GetString(bytes);
            if (string.IsNullOrWhiteSpace(line))
            {
                throw new InvalidDataException("Snapshot contains an empty record.");
            }

            return line;
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("Snapshot contains invalid UTF-8.", error);
        }
    }

    private static JsonDocument ParseRecord(string line)
    {
        try
        {
            var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 64 });
            if (!UniqueProperties(document.RootElement))
            {
                document.Dispose();
                throw new InvalidDataException("Snapshot record contains duplicate JSON properties.");
            }

            return document;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Snapshot contains malformed JSON.", error);
        }
    }

    private static string ParseHeader(string? line, out IReadOnlyList<ManifestRoot> roots)
    {
        if (line is null)
        {
            throw new InvalidDataException("Snapshot header is missing.");
        }

        using var header = ParseRecord(line);
        var value = header.RootElement;
        if (value.ValueKind != JsonValueKind.Object
            || value.EnumerateObject().Count() != 2
            || !value.TryGetProperty("boundary", out var boundary)
            || boundary.ValueKind != JsonValueKind.String
            || !Guid.TryParse(boundary.GetString(), out var id)
            || id == Guid.Empty
            || !value.TryGetProperty("manifest", out var manifest)
            || manifest.ValueKind != JsonValueKind.Array
            || manifest.GetArrayLength() > MaximumManifestEntries)
        {
            throw new InvalidDataException("Snapshot header or manifest is invalid.");
        }

        var parsed = new List<ManifestRoot>(manifest.GetArrayLength());
        foreach (var item in manifest.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || item.EnumerateObject().Count() != 3
                || !item.TryGetProperty("Id", out var rootId)
                || !rootId.TryGetInt64(out var parsedId)
                || !item.TryGetProperty("Revision", out var revision)
                || !revision.TryGetInt64(out var parsedRevision)
                || !item.TryGetProperty("Deleted", out var deleted)
                || deleted.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new InvalidDataException("Snapshot manifest entry is invalid.");
            }

            parsed.Add(new ManifestRoot(parsedId, parsedRevision, deleted.GetBoolean()));
        }

        if (parsed.Any(root => root.Id <= 0 || root.Revision <= 0)
            || parsed.Select(root => root.Id).Distinct().Count() != parsed.Count)
        {
            throw new InvalidDataException("Snapshot manifest identities and revisions must be positive and unique.");
        }

        roots = parsed;
        return id.ToString("D");
    }

    private static bool UniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            return element.EnumerateObject().All(property => names.Add(property.Name) && UniqueProperties(property.Value));
        }

        return element.ValueKind != JsonValueKind.Array || element.EnumerateArray().All(UniqueProperties);
    }

    public static bool IsValidDigest(string? digest) =>
        digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    public void Dispose() => _stream.Dispose();
}
