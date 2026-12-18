using octo_fiesta.Services.Home;

namespace octo_fiesta.Tests;

public class HomeNewReleasesStoreTests : IDisposable
{
    private static readonly DateTime Computed = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "home-new-releases-" + Guid.NewGuid().ToString("N"));

    public HomeNewReleasesStoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string File_ => Path.Combine(_dir, ".home-new-releases.json");

    private static StoredRelease Release(string id) => new(
        $"ext-deezer-album-{id}", id, "Album " + id, "Poppy", "ext-deezer-artist-9", new DateOnly(2026, 12, 1),
        10, "album", true, $"https://cdn/{id}.jpg", $"https://cdn/{id}-xl.jpg");

    [Fact]
    public void Store_SurvivesRestart()
    {
        var entry = new HomeNewReleasesEntry(Computed, [Release("1"), Release("2")]);
        new HomeNewReleasesStore(File_).Set("DJ3vil", entry);

        var store = new HomeNewReleasesStore(File_);
        var loaded = store.Get("dj3vil");

        Assert.NotNull(loaded);
        Assert.Equal(Computed, loaded.ComputedUtc);
        Assert.Equal(DateTimeKind.Utc, loaded.ComputedUtc.Kind);
        Assert.Equal(entry.Releases, loaded.Releases);
        Assert.Null(store.Get("tggl"));
    }

    [Fact]
    public void Store_BrokenFile_StartsEmpty()
    {
        File.WriteAllText(File_, "{ not json");
        var log = new RecordingLogger<HomeNewReleasesStore>();

        var store = new HomeNewReleasesStore(File_, log);

        Assert.Null(store.Get("dj3vil"));
        Assert.Single(log.Messages);

        store.Set("dj3vil", new HomeNewReleasesEntry(Computed, [Release("1")]));
        Assert.Single(new HomeNewReleasesStore(File_).Get("dj3vil")!.Releases);
    }

    [Fact]
    public void Store_WriteFails_KeepsTheEntryInMemory()
    {
        var notADirectory = Path.Combine(_dir, "blocker");
        File.WriteAllText(notADirectory, "");
        var log = new RecordingLogger<HomeNewReleasesStore>();
        var store = new HomeNewReleasesStore(Path.Combine(notADirectory, ".home-new-releases.json"), log);

        store.Set("dj3vil", new HomeNewReleasesEntry(Computed, [Release("1")]));

        Assert.Single(store.Get("dj3vil")!.Releases);
        Assert.Single(log.Messages);
    }
}
