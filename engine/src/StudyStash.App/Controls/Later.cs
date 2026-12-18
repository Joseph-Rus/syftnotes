using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Metadata;

namespace StudyStash.App.Controls;

/// <summary>
/// A page of a window with many (Settings' sections), built the first time it's shown and kept after that: opening the
/// window builds the page it opens on, not every page it has. <c>&lt;c:Later When="{Binding OnPhone}"&gt;…&lt;/c:Later&gt;</c>
/// Hidden, it takes no room. What's inside is in a name scope of its own (found by walking the view, not by a field).
/// </summary>
public sealed class Later : Panel
{
    public static readonly StyledProperty<bool> WhenProperty = AvaloniaProperty.Register<Later, bool>(nameof(When));

    public Later() => IsVisible = false;

    /// <summary>The page is the one showing.</summary>
    public bool When
    {
        get => GetValue(WhenProperty);
        set => SetValue(WhenProperty, value);
    }

    [Content, TemplateContent] public object? Page { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WhenProperty) Show();
    }

    // Its page may be set after When is.
    protected override void OnInitialized()
    {
        base.OnInitialized();
        Show();
    }

    void Show()
    {
        if (When && Children.Count == 0 && TemplateContent.Load(Page) is { Result: { } page }) Children.Add(page);
        IsVisible = When;
    }
}
