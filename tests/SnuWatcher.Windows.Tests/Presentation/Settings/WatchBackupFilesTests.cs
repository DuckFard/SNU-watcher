using SnuWatcher.Application.Watches.Backup;
using SnuWatcher.Windows.Presentation.Settings;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Settings;

public sealed class WatchBackupFilesTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("SnuWatcher-backup-test-");

    [Fact]
    public async Task SavingOverAnExistingBackupReplacesItsContent()
    {
        var path = Path.Combine(folder.FullName, "watches.json");
        await File.WriteAllTextAsync(path, "previous backup");

        Assert.Equal(WatchBackupSaveOutcome.Saved, await WatchBackupFiles.SaveAsync(path, "{}"u8.ToArray()));

        Assert.Equal("{}", await File.ReadAllTextAsync(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder.FullName)));
    }

    [Fact]
    public async Task SavingOverALockedBackupPreservesItAndLeavesNoTemporaryFile()
    {
        var path = Path.Combine(folder.FullName, "watches.json");
        await File.WriteAllTextAsync(path, "previous backup");

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = await Record.ExceptionAsync(() => WatchBackupFiles.SaveAsync(path, "{}"u8.ToArray()));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }

        Assert.Equal("previous backup", await File.ReadAllTextAsync(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder.FullName)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(WatchBackupLimits.MaximumBytes + 1)]
    public async Task RefusingInvalidContentCreatesNoFiles(int length)
    {
        var path = Path.Combine(folder.FullName, "watches.json");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WatchBackupFiles.SaveAsync(path, new byte[length]));

        Assert.Empty(Directory.GetFiles(folder.FullName));
    }

    public void Dispose() => folder.Delete(recursive: true);
}
