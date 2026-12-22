using System;
using System.ComponentModel;
using SnuWatcher.Application.Presentation.Reads;
using SnuWatcher.Windows.Presentation.Watches;

namespace SnuWatcher.Desktop.Presentation;

internal sealed class WatchGridRow(WatchRow snapshot) : INotifyPropertyChanged
{
    public WatchRow Snapshot { get; private set; } = snapshot;
    public Guid Id => Snapshot.Id;
    public AcademicTermIdentity Term => Snapshot.Term;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(WatchRow snapshot)
    {
        if (Snapshot == snapshot) return;
        Snapshot = snapshot;
        PropertyChanged?.Invoke(this, new(nameof(Snapshot)));
    }

    public override string ToString() => Snapshot.ToString();
}
