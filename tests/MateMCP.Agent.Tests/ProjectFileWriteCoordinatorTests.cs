using System.Security.Cryptography;
using System.Text;
using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class ProjectFileWriteCoordinatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matemcp-file-write-tests-" + Guid.NewGuid().ToString("N"));

    public ProjectFileWriteCoordinatorTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task Creates_new_file_atomically_without_expected_hash()
    {
        var path = Path.Combine(_root, "nested", "new.txt");

        var result = await ProjectFileWriteCoordinator.WriteAsync(path, "new content", expectedSha256: null);

        Assert.True(result.Written);
        Assert.True(result.Created);
        Assert.Equal(Hash("new content"), result.Sha256);
        Assert.Equal("new content", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public async Task Existing_file_requires_expected_hash_and_is_not_overwritten()
    {
        var path = Path.Combine(_root, "existing.txt");
        await File.WriteAllTextAsync(path, "original", new UTF8Encoding(false));

        var result = await ProjectFileWriteCoordinator.WriteAsync(path, "replacement", expectedSha256: null);

        Assert.False(result.Written);
        Assert.Equal("expected_sha256_required", result.ConflictReason);
        Assert.Equal(Hash("original"), result.CurrentSha256);
        Assert.Equal("original", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Updates_existing_file_when_expected_hash_matches()
    {
        var path = Path.Combine(_root, "existing.txt");
        await File.WriteAllTextAsync(path, "original", new UTF8Encoding(false));

        var result = await ProjectFileWriteCoordinator.WriteAsync(path, "updated", Hash("original"));

        Assert.True(result.Written);
        Assert.False(result.Created);
        Assert.Equal(Hash("updated"), result.Sha256);
        Assert.Equal("updated", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Rejects_stale_hash_and_preserves_newer_file_content()
    {
        var path = Path.Combine(_root, "existing.txt");
        await File.WriteAllTextAsync(path, "original", new UTF8Encoding(false));
        var staleHash = Hash("original");
        await File.WriteAllTextAsync(path, "changed by another client", new UTF8Encoding(false));

        var result = await ProjectFileWriteCoordinator.WriteAsync(path, "stale replacement", staleHash);

        Assert.False(result.Written);
        Assert.Equal("content_changed", result.ConflictReason);
        Assert.Equal(Hash("changed by another client"), result.CurrentSha256);
        Assert.Equal("changed by another client", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Concurrent_updates_using_same_base_hash_allow_only_one_writer()
    {
        var path = Path.Combine(_root, "shared.txt");
        await File.WriteAllTextAsync(path, "base", new UTF8Encoding(false));
        var expectedHash = Hash("base");

        var results = await Task.WhenAll(
            ProjectFileWriteCoordinator.WriteAsync(path, "writer one", expectedHash),
            ProjectFileWriteCoordinator.WriteAsync(path, "writer two", expectedHash));

        Assert.Single(results, result => result.Written);
        var conflict = Assert.Single(results, result => !result.Written);
        Assert.Equal("content_changed", conflict.ConflictReason);
        Assert.Contains(await File.ReadAllTextAsync(path), new[] { "writer one", "writer two" });
    }

    [Fact]
    public async Task Rejects_malformed_expected_hash()
    {
        var path = Path.Combine(_root, "existing.txt");
        await File.WriteAllTextAsync(path, "original", new UTF8Encoding(false));

        await Assert.ThrowsAsync<ArgumentException>(
            () => ProjectFileWriteCoordinator.WriteAsync(path, "replacement", "not-a-sha256"));
    }

    [Fact]
    public async Task Preserves_unix_file_permissions_when_replacing_existing_file()
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = Path.Combine(_root, "permissions.txt");
        await File.WriteAllTextAsync(path, "original", new UTF8Encoding(false));
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(path, mode);

        var result = await ProjectFileWriteCoordinator.WriteAsync(path, "updated", Hash("original"));

        Assert.True(result.Written);
        Assert.Equal(mode, File.GetUnixFileMode(path));
        Assert.Equal("updated", await File.ReadAllTextAsync(path));
    }
    private static string Hash(string content)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
