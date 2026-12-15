using Xunit;

namespace SnuWatcher.Windows.Tests;

public sealed class ReplacingFileTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("SnuWatcher-replacing-file-test-");

    [Fact]
    public void WriteCreatesAFile()
    {
        var path = Path.Combine(folder.FullName, "report.json");

        ReplacingFile.Write(path, "new report"u8);

        Assert.Equal("new report", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder.FullName)));
    }

    [Fact]
    public void WriteReplacesAnExistingFile()
    {
        var path = Path.Combine(folder.FullName, "report.json");
        File.WriteAllText(path, "previous report");

        ReplacingFile.Write(path, "new report"u8);

        Assert.Equal("new report", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder.FullName)));
    }

    [Fact]
    public void WritePreservesALockedFileAndRemovesTheTemporaryFile()
    {
        var path = Path.Combine(folder.FullName, "report.json");
        File.WriteAllText(path, "previous report");

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = Record.Exception(() => ReplacingFile.Write(path, "new report"u8));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }

        Assert.Equal("previous report", File.ReadAllText(path));
        Assert.Empty(folder.GetFiles("*.tmp"));
    }

    [Fact]
    public void TemporaryPathUsesTheDestinationFolderAndName()
    {
        var temporary = ReplacingFile.GetTemporaryPath(Path.Combine(folder.FullName, "report.json"));

        Assert.Equal(folder.FullName, Path.GetDirectoryName(temporary));
        Assert.Matches(@"\Areport\.json\.[a-z0-9]{8}\.tmp\z", Path.GetFileName(temporary));
    }

    [Fact]
    public void TemporaryNameFallsBackWhenTheLeafWouldExceed255Characters()
    {
        var root = Path.GetPathRoot(folder.FullName)!;
        var temporary = ReplacingFile.GetTemporaryPath(Path.Combine(root, new string('a', 243)));

        Assert.Equal(root, Path.GetDirectoryName(temporary));
        Assert.Matches(@"\A[a-z0-9]{8}\.tmp\z", Path.GetFileName(temporary));
    }

    [Fact]
    public void TemporaryNameFallsBackWhenThePathWouldExceed259Characters()
    {
        var directory = Path.Combine(Path.GetPathRoot(folder.FullName)!, new string('a', 230));
        var temporary = ReplacingFile.GetTemporaryPath(Path.Combine(directory, new string('b', 13)));

        Assert.Equal(directory, Path.GetDirectoryName(temporary));
        Assert.Matches(@"\A[a-z0-9]{8}\.tmp\z", Path.GetFileName(temporary));
    }

    public void Dispose() => folder.Delete(recursive: true);
}
