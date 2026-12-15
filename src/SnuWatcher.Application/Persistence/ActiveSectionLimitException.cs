namespace SnuWatcher.Application.Persistence;

/// <summary>The transaction rejected a change that would exceed the active section limit.</summary>
public sealed class ActiveSectionLimitException() : InvalidOperationException("The active section limit would be exceeded.");
