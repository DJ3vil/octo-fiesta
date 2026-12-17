using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Tests;

/// <summary>
/// Audiobooks are always played from the cache, so the cache is cleaned up in Permanent mode too
/// once the audiobook feature is on.
/// </summary>
public class CacheCleanupServiceAudiobookTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly string _cachePath = Path.Combine(Path.GetTempPath(), "octo-fiesta-cleanup-audiobook-tests-" + Guid.NewGuid());

    public CacheCleanupServiceAudiobookTests()
    {
        Directory.CreateDirectory(_cachePath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_cachePath))
        {
            Directory.Delete(_cachePath, true);
        }
    }

    [Fact]
    public async Task PermanentMode_WithAudiobooks_CleansUpTheCache()
    {
        var old = CreateCachedFile("old.flac", lastAccess: DateTime.UtcNow.AddDays(-2));
        var fresh = CreateCachedFile("fresh.flac", lastAccess: DateTime.UtcNow);
        var service = CreateService(audiobooks: true);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => !File.Exists(old));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task PermanentMode_WithoutAudiobooks_LeavesTheCacheAlone()
    {
        var old = CreateCachedFile("old.flac", lastAccess: DateTime.UtcNow.AddDays(-2));
        var service = CreateService(audiobooks: false);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(Timeout);
        await service.StopAsync(CancellationToken.None);

        Assert.True(File.Exists(old));
    }

    private string CreateCachedFile(string name, DateTime lastAccess)
    {
        var path = Path.Combine(_cachePath, "Artist", "Album", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetLastAccessTimeUtc(path, lastAccess);
        return path;
    }

    private CacheCleanupService CreateService(bool audiobooks)
    {
        var values = new Dictionary<string, string?>();
        if (audiobooks)
        {
            values["Audiobooks:DownloadPath"] = "/audiobooks";
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        return new CacheCleanupService(
            config,
            Options.Create(new SubsonicSettings { StorageMode = StorageMode.Permanent, CacheDurationHours = 1 }),
            NullLogger<CacheCleanupService>.Instance)
        {
            CachePath = _cachePath
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time");
            }
            await Task.Delay(10);
        }
    }
}
