using SnuWatcher.Desktop.Runtime;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

public sealed class StudentUiSpaceReleaseTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "ui_addition_stale_mouse_state")]
    public async Task HeldSpaceReleaseRequiresWpfReleased(bool wpfStillPressed, string? expected)
    {
        var held = true;
        var result = await StudentUiSpaceRelease.WaitWhileHeldAsync(
            () => (held, held || wpfStillPressed),
            _ =>
            {
                held = false;
                return Task.CompletedTask;
            },
            TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.False(held);
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task PhysicallyHeldThroughDeadlineIsReported()
    {
        var result = await StudentUiSpaceRelease.WaitWhileHeldAsync(
            () => (true, true), token => Task.Delay(Timeout.InfiniteTimeSpan, token),
            TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.Equal("ui_addition_mouse_button_held", result);
    }
}
