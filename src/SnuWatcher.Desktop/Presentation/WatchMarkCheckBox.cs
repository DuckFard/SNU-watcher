using System;
using System.Windows.Controls;

namespace SnuWatcher.Desktop.Presentation;

/// <summary>A watch checkbox that projects view-model state and requests a toggle only on activation.</summary>
public sealed class WatchMarkCheckBox : CheckBox
{
    /// <summary>Raised by mouse, keyboard or UI Automation activation.</summary>
    public event EventHandler? ToggleRequested;

    // Binding changes can arrive during row recycling. Only activation may change the marked IDs.
    protected override void OnToggle() => ToggleRequested?.Invoke(this, EventArgs.Empty);
}
