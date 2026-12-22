using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WpfResourceCollection
{
    internal const string Name = "WPF presentation resources";
}
