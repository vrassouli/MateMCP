using System.Security.Cryptography;
using System.Text;

namespace MateMCP.Agent.Tools;

internal static class ProjectFileWriteCoordinator
{
    private static readonly object LockSync = new();
    private static readonly Dictionary<string, LockEntry> Locks = new(
        (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static async Task<ProjectFileWriteResult> WriteAsync(
        string path,
        string content,
        string? expectedSha256,
        CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        var expectedHash = NormalizeHash(expectedSha256);

        using var pathLock = await AcquireAsync(path, cancellationToken);
        if (Directory.Exists(path))
            throw new IOException("The target path is a directory.");

        var exists = File.Exists(path);
        if (exists)
        {
            if (expectedHash is null)
            {
                var requiredHash = await ComputeSha256Async(path, cancellationToken);
                return ProjectFileWriteResult.Conflict("expected_sha256_required", requiredHash);
            }

            var currentHash = await ComputeSha256Async(path, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, Convert.FromHexString(currentHash)))
                return ProjectFileWriteResult.Conflict("content_changed", currentHash);
        }
        else if (expectedHash is not null)
        {
            return ProjectFileWriteResult.Conflict("file_not_found", null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        var newHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var directory = Path.GetDirectoryName(path)
            ?? throw new IOException("The target path has no parent directory.");
        Directory.CreateDirectory(directory);

        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken);

            if (exists)
            {
                if (!OperatingSystem.IsWindows())
                {
                    var existingMode = File.GetUnixFileMode(path);
                    File.SetUnixFileMode(temporaryPath, existingMode);
                }

                File.Replace(temporaryPath, path, destinationBackupFileName: null);
            }
            else
            {
                try
                {
                    File.Move(temporaryPath, path, overwrite: false);
                }
                catch (IOException) when (File.Exists(path))
                {
                    var concurrentHash = await ComputeSha256Async(path, cancellationToken);
                    return ProjectFileWriteResult.Conflict("file_created_concurrently", concurrentHash);
                }
            }

            return ProjectFileWriteResult.Success(newHash, created: !exists);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch
            {
                // A failed cleanup must not replace the original write result.
            }
        }
    }

    private static byte[]? NormalizeHash(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim();
        if (value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("expectedSha256 must be a 64-character hexadecimal SHA-256 digest.", nameof(value));

        return Convert.FromHexString(value);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async ValueTask<IDisposable> AcquireAsync(string path, CancellationToken cancellationToken)
    {
        LockEntry entry;
        lock (LockSync)
        {
            if (!Locks.TryGetValue(path, out entry!))
            {
                entry = new LockEntry();
                Locks.Add(path, entry);
            }

            entry.ReferenceCount++;
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
            return new PathLockLease(path, entry);
        }
        catch
        {
            ReleaseReference(path, entry, releaseGate: false);
            throw;
        }
    }

    private static void ReleaseReference(string path, LockEntry entry, bool releaseGate)
    {
        if (releaseGate)
            entry.Gate.Release();

        lock (LockSync)
        {
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0
                && Locks.TryGetValue(path, out var current)
                && ReferenceEquals(current, entry))
            {
                Locks.Remove(path);
            }
        }
    }

    private sealed class LockEntry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }

    private sealed class PathLockLease(string path, LockEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ReleaseReference(path, entry, releaseGate: true);
        }
    }
}

internal sealed record ProjectFileWriteResult(
    bool Written,
    string? Sha256,
    bool Created,
    string? ConflictReason,
    string? CurrentSha256)
{
    public static ProjectFileWriteResult Success(string sha256, bool created)
        => new(true, sha256, created, null, null);

    public static ProjectFileWriteResult Conflict(string reason, string? currentSha256)
        => new(false, null, false, reason, currentSha256);
}
