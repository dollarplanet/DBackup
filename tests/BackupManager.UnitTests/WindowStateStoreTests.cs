using BackupManager.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BackupManager.UnitTests;

public sealed class WindowStateStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dbackup-tests-" + Guid.NewGuid().ToString("N"));
    private readonly WindowStateStore _store;

    public WindowStateStoreTests()
    {
        var paths = new AppPaths(_root);
        _store = new WindowStateStore(paths, NullLogger<WindowStateStore>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Load_ReturnsNullWhenFileDoesNotExist()
    {
        Assert.Null(_store.Load());
    }

    [Fact]
    public void SaveAndLoad_RoundTripsPlacement()
    {
        var placement = new WindowPlacement(1440, 900, true);

        _store.Save(placement);

        Assert.Equal(placement, _store.Load());
        Assert.True(File.Exists(Path.Combine(_root, "window-state.json")));
        Assert.False(File.Exists(Path.Combine(_root, "window-state.json.tmp")));
    }

    [Fact]
    public void Load_ReturnsNullWhenJsonIsCorrupt()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "window-state.json"), "{not-json");

        Assert.Null(_store.Load());
    }

    [Theory]
    [InlineData(0, 800)]
    [InlineData(1220, -1)]
    [InlineData(-10, 800)]
    public void Load_ReturnsNullWhenSizeIsInvalid(double width, double height)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(
            Path.Combine(_root, "window-state.json"),
            $$"""{"Width":{{width.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"Height":{{height.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"IsMaximized":false}""");

        Assert.Null(_store.Load());
    }

    [Fact]
    public void Save_IgnoresInvalidPlacement()
    {
        var valid = new WindowPlacement(1300, 850, false);
        _store.Save(valid);

        _store.Save(new WindowPlacement(0, 850, true));

        Assert.Equal(valid, _store.Load());
    }
}
