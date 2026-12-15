using System.Text.Json;
using SnuWatcher.Windows.Hosting;
using Xunit;

namespace SnuWatcher.Windows.Tests.Hosting;

public sealed class RuntimeValidationStagesTests
{
    [Fact]
    public void FailureNamesTheRunningStageAndTimesEachFinishedStage()
    {
        var clock = new StepClock();
        var stages = new RuntimeValidationStages(clock);
        stages.Begin("openHost");
        clock.Advance(1200);
        stages.Begin("createWatch");
        clock.Advance(35);
        stages.Begin("waitForAlert");
        clock.Advance(23765);

        var failure = stages.Fail(new TaskCanceledException());

        Assert.Equal("waitForAlert", failure.Stage);
        Assert.Equal(23765, failure.StageMilliseconds);
        Assert.Equal([KeyValuePair.Create("openHost", 1200L), KeyValuePair.Create("createWatch", 35L)],
            failure.FinishedStageMilliseconds.ToArray());
        Assert.Equal("System.Threading.Tasks.TaskCanceledException", failure.ExceptionType);
        Assert.Null(failure.InnerExceptionType);
    }

    [Fact]
    public void FailureKeepsExceptionTypeNamesButNeverTheirMessages()
    {
        var stages = new RuntimeValidationStages(new StepClock());
        stages.Begin("openHost");

        var failure = stages.Fail(new InvalidOperationException(@"C:\Users\student\watches.sqlite3 is locked",
            new IOException("private inner detail")));

        Assert.Equal("System.InvalidOperationException", failure.ExceptionType);
        Assert.Equal("System.IO.IOException", failure.InnerExceptionType);
        var json = JsonSerializer.Serialize(failure);
        Assert.DoesNotContain("student", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("locked", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private inner detail", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FailureBeforeTheFirstStageNamesNoStage()
    {
        var failure = new RuntimeValidationStages(new StepClock()).Fail(new TimeoutException());

        Assert.Null(failure.Stage);
        Assert.Equal(0, failure.StageMilliseconds);
        Assert.Empty(failure.FinishedStageMilliseconds);
        Assert.Equal("System.TimeoutException", failure.ExceptionType);
    }

    private sealed class StepClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(long milliseconds) => _ticks += milliseconds * TimeSpan.TicksPerMillisecond;
    }
}
