using System.ComponentModel;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Search;

namespace SnuWatcher.Desktop.Presentation;

internal sealed class CourseResultRow(CourseSearchItem snapshot) : INotifyPropertyChanged
{
    public CourseSearchItem Snapshot { get; private set; } = snapshot;
    public SectionKey Key => Snapshot.Row.Key;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(CourseSearchItem snapshot)
    {
        if (ReferenceEquals(Snapshot, snapshot)) return;
        Snapshot = snapshot;
        PropertyChanged?.Invoke(this, new(nameof(Snapshot)));
    }

    public override string ToString() => Snapshot.ToString();
}
