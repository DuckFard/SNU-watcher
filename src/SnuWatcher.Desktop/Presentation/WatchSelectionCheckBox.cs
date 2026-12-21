using System;
using System.Windows.Controls;

namespace SnuWatcher.Desktop.Presentation;

/// <summary>A watch checkbox that projects view-model state and requests a toggle only on activation.</summary>
public sealed class WatchSelectionCheckBox : CheckBox
{
    /// <summary>Raised by mouse, keyboard or UI Automation activation.</summary>
    public event EventHandler? ToggleRequested;

    // Bindings project the model's decision, including when it refuses the toggle.
    protected override void OnToggle() => ToggleRequested?.Invoke(this, EventArgs.Empty);
}
