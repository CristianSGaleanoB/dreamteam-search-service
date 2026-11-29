namespace SearchService.Infrastructure.Reconstruction;

/// <summary>
/// HMAC-SHA256 of a snapshot file, made by Paperless with a key shared with the Search operator.
/// It proves who produced the file; the digest alone only detects changes.
/// </summary>
public sealed record SnapshotSignature
{
    public const int MinimumKeyBytes = 32;

    public SnapshotSignature(byte[] key, string signature)
    {
        if (key.Length < MinimumKeyBytes)
        {
            throw new InvalidOperationException($"The snapshot key needs at least {MinimumKeyBytes} bytes.");
        }

        if (!FileReconstructionFeed.IsValidDigest(signature))
        {
            throw new ArgumentException("The snapshot signature must be an HMAC-SHA256 in hexadecimal.", nameof(signature));
        }

        Key = key;
        Signature = Convert.FromHexString(signature);
    }

    public byte[] Key { get; }

    public byte[] Signature { get; }

    public static SnapshotSignature Load(string? keyFile, string signature)
    {
        if (string.IsNullOrWhiteSpace(keyFile))
        {
            throw new InvalidOperationException("Reconstruction:SnapshotKeyFile is required for a signed snapshot.");
        }

        var content = File.ReadAllBytes(keyFile).AsSpan().TrimEnd("\r\n"u8);
        return new SnapshotSignature(content.ToArray(), signature);
    }
}
