namespace SnuWatcher.Windows.Hosting;

/// <summary>
/// Times the stages of the private runtime validation so a failed result can say where it stopped. It keeps only
/// fixed stage names, exception type names and milliseconds: never a message, path or profile value.
/// </summary>
/// <param name="clock">Timestamp source; the system clock when omitted.</param>
public sealed class RuntimeValidationStages(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, long> _finished = new(StringComparer.Ordinal);
    private string? _stage;
    private long _stageStarted;

    /// <summary>Finishes the running stage, if any, and starts the named one.</summary>
    public void Begin(string stage)
    {
        var now = _clock.GetTimestamp();
        if (_stage is not null) _finished[_stage] = Milliseconds(_stageStarted, now);
        _stage = stage;
        _stageStarted = now;
    }

    /// <summary>Describes a failure of the running stage by exception type names alone.</summary>
    public RuntimeValidationFailure Fail(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var ran = _stage is null ? 0 : Milliseconds(_stageStarted, _clock.GetTimestamp());
        return new(_stage, ran, new Dictionary<string, long>(_finished, StringComparer.Ordinal), TypeName(error),
            error.InnerException is { } inner ? TypeName(inner) : null);
    }

    private long Milliseconds(long started, long ended) => (long)_clock.GetElapsedTime(started, ended).TotalMilliseconds;
    private static string TypeName(Exception error) => error.GetType().FullName ?? error.GetType().Name;
}

/// <summary>Where a private runtime validation failed: fixed stage names, type names and milliseconds only.</summary>
/// <param name="Stage">The stage that was running, or null before the first stage.</param>
/// <param name="StageMilliseconds">How long that stage ran before it failed.</param>
/// <param name="FinishedStageMilliseconds">Each earlier stage and how long it took, in order.</param>
/// <param name="ExceptionType">Full type name of the failure, never its message.</param>
/// <param name="InnerExceptionType">Full type name of its inner exception, if any.</param>
public sealed record RuntimeValidationFailure(string? Stage, long StageMilliseconds,
    IReadOnlyDictionary<string, long> FinishedStageMilliseconds, string ExceptionType, string? InnerExceptionType);
