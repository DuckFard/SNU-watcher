using System.Text;
using System.Text.Json;
using SnuWatcher.Windows.Updates;
using Xunit;

namespace SnuWatcher.Windows.Tests.Updates;

public sealed class GitHubReleaseFeedTests
{
    private static ReleaseVersion? Newest(string json) => GitHubReleaseFeed.Newest(Encoding.UTF8.GetBytes(json), includePrereleases: true)?.Version;

    private static string? Notes(object? body) =>
        GitHubReleaseFeed.Newest(JsonSerializer.SerializeToUtf8Bytes(new object[] { new Dictionary<string, object?>
            { ["tag_name"] = "v0.2.0", ["draft"] = false, ["body"] = body } }), includePrereleases: true)!.Notes;

    [Fact]
    public void TheNewestPublishedPreviewOrReleaseWins()
    {
        var json = """
            [
              {"tag_name":"v0.1.0-preview.2","draft":false,"prerelease":true,"html_url":"https://example.invalid/2"},
              {"tag_name":"v0.1.0-preview.10","draft":false,"prerelease":true},
              {"tag_name":"v0.1.0-preview.3","draft":false,"prerelease":true}
            ]
            """;

        Assert.Equal("0.1.0-preview.10", Newest(json)?.ToString());
    }

    [Fact]
    public void DraftsAndUnrecognizedTagsAreNeverOffered()
    {
        var json = """
            [
              {"tag_name":"v9.0.0","draft":true},
              {"tag_name":"v2.0.0-rc.1","draft":false},
              {"tag_name":"latest","draft":false},
              {"tag_name":42,"draft":false},
              {"draft":false},
              "not an object",
              {"tag_name":"v0.1.0-preview.3","draft":false}
            ]
            """;

        Assert.Equal("0.1.0-preview.3", Newest(json)?.ToString());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"tag_name":"v1.0.0","draft":true}]""")]
    public void AListWithNoPublishedVersionHasNoNewest(string json) => Assert.Null(Newest(json));

    [Theory]
    [InlineData("""{"message":"API rate limit exceeded"}""")]
    [InlineData("null")]
    public void AResponseThatIsNotAReleaseListIsRejected(string json) =>
        Assert.Throws<InvalidDataException>(() => Newest(json));

    [Fact]
    public void MalformedJsonIsRejected() =>
        Assert.ThrowsAny<JsonException>(() => Newest("[{\"tag_name\":"));

    [Fact]
    public void OversizedResponsesAreRejectedBeforeParsing() =>
        Assert.Throws<InvalidDataException>(() => GitHubReleaseFeed.Newest(new byte[GitHubReleaseFeed.MaxBytes + 1], includePrereleases: true));

    [Fact]
    public void TheNotesComeFromTheNewestReleaseOnly()
    {
        var json = """
            [
              {"tag_name":"v0.1.0","draft":false,"body":"Old notes"},
              {"tag_name":"v0.3.0","draft":true,"body":"Draft notes"},
              {"tag_name":"v0.2.0","draft":false,"body":"New notes"}
            ]
            """;

        var newest = GitHubReleaseFeed.Newest(Encoding.UTF8.GetBytes(json), includePrereleases: true)!;

        Assert.Equal(("0.2.0", "New notes"), (newest.Version.ToString(), newest.Notes));
    }

    [Fact]
    public void AMissingNullOrNonTextBodyHasNoNotesButTheVersionIsStillOffered()
    {
        Assert.Null(GitHubReleaseFeed.Newest("""[{"tag_name":"v0.2.0","draft":false}]"""u8, includePrereleases: true)!.Notes);
        Assert.Null(Notes(null));
        Assert.Null(Notes(42));
        Assert.Null(Notes(" \r\n\t\u0000 "));
    }

    [Fact]
    public void NotesArePlainTextWithoutControlOrFormattingCharactersOrBlankLines()
    {
        Assert.Equal("## What's new\n- Faster [search](https://example.invalid) <b>now</b>\n[31ma b",
            Notes("\u202E## What's new\r\n\r\n  - Faster [search](https://example.invalid) <b>now</b>\u0007\r\n\u001b[31ma\tb\u200B"));
    }

    [Fact]
    public void ABodyThatIsNotValidTextHasNoNotesButTheVersionIsStillOffered()
    {
        var newest = GitHubReleaseFeed.Newest("""[{"tag_name":"v0.2.0","draft":false,"body":"\ud800"}]"""u8, includePrereleases: true)!;
        Assert.Equal(("0.2.0", null), (newest.Version.ToString(), newest.Notes));
    }

    [Fact]
    public void LongNotesAreCutAndMarked()
    {
        var notes = Notes(new string('x', 2 * GitHubReleaseFeed.MaxNotesLength))!;
        Assert.Equal(new string('x', GitHubReleaseFeed.MaxNotesLength) + "…", notes);

        var lines = string.Join("\n", Enumerable.Range(1, GitHubReleaseFeed.MaxNotesLines + 1));
        Assert.Equal(string.Join("\n", Enumerable.Range(1, GitHubReleaseFeed.MaxNotesLines)) + "…", Notes(lines));
        Assert.Equal("1\n2", Notes("1\n2"));
    }

    [Fact]
    public void ACutNeverSplitsASurrogatePair()
    {
        var notes = Notes(new string('x', GitHubReleaseFeed.MaxNotesLength - 1) + "😀😀")!;
        Assert.Equal(new string('x', GitHubReleaseFeed.MaxNotesLength - 1) + "…", notes);
    }

    [Fact]
    public void AnOversizedBodyInsideTheLimitIsCut()
    {
        var notes = Notes(new string('y', GitHubReleaseFeed.MaxBytes / 2))!;
        Assert.Equal(GitHubReleaseFeed.MaxNotesLength + 1, notes.Length);
    }

    [Fact]
    public void TheReleasePageIsBuiltFromTheVersionNotTakenFromTheResponse()
    {
        Assert.True(ReleaseVersion.TryParse("0.1.0-preview.4", out var version));

        Assert.Equal("https://github.com/DuckFard/SNU-watcher/releases/tag/v0.1.0-preview.4",
            GitHubReleaseFeed.ReleasePage(version!).AbsoluteUri);
    }
}
