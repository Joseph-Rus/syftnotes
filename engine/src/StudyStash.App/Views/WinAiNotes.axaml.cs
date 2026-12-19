using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using StudyStash.App.ViewModels;

namespace StudyStash.App.Views;

public partial class WinAiNotes : UserControl
{
    public WinAiNotes()
    {
        InitializeComponent();
        AiNotesEditor.Attach(this, Editor);
        // Drawn in this window, not a window of its own: the notes could dim with no menu to be seen over them.
        if (RewriteButton.Flyout is PopupFlyoutBase menu) menu.Popup.ShouldUseOverlayLayer = true;
        DataContextChanged += (_, _) =>
        {
            if (DataContext is AiNotesModel m) m.CloseMenu = () => RewriteButton.Flyout?.Hide();
        };
    }

    // The "Rewrite notes with" flyout dims the notes behind it (17); nothing opens it in a
    // screenshot: AiShots sets AiNotesModel.MenuOpen directly for that picture instead.
    void OnMenuOpened(object? sender, EventArgs e)
    {
        if (DataContext is AiNotesModel m) m.MenuOpen = true;
    }

    void OnMenuClosed(object? sender, EventArgs e)
    {
        if (DataContext is AiNotesModel m) m.MenuOpen = false;
    }
}
