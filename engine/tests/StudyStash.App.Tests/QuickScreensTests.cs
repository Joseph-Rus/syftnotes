using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using StudyStash.App.Services;
using StudyStash.App.ViewModels;
using StudyStash.App.Views;
using StudyStash.Core.Ai;

namespace StudyStash.App.Tests;

/// <summary>What kept the app from answering a click: Settings built every page it has, in both looks, each time it opened;
/// and picking an AI made every card, menu and key box on its page again. And the small recorder can be put away.</summary>
public class QuickScreensTests
{
    static bool Has<T>(Visual root) => root.GetVisualDescendants().OfType<T>().Any();

    [AvaloniaFact]
    public async Task Settings_builds_only_the_page_showing_and_keeps_it()
    {
        ((App)Application.Current!).UseSkin(SkinKind.Mac);
        var host = new AppHost(new TempHome().Path);
        var library = new FakeLibrarySettings();
        var model = SettingsModel.Make(host, ai: AiDemo.DemoLibrary(), canvas: CanvasFixtures.Context(Scenes.ConnectedLibrary()), library: () => library.Call);
        await model.Engines.Load();
        model.Section = "General";
        var view = new SettingsView { DataContext = model };
        var w = new Window { Width = 1000, Height = 860, RequestedThemeVariant = ThemeVariant.Light, Content = view };
        w.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.False(Has<MacAiEngines>(view) || Has<MacCanvasSettings>(view) || Has<MacPhones>(view));

        model.Section = "AI";
        Dispatcher.UIThread.RunJobs();
        var ais = Assert.Single(view.GetVisualDescendants().OfType<MacAiEngines>());
        Assert.True(ais.IsEffectivelyVisible);
        Assert.False(Has<WinAiEngines>(view));

        model.Section = "Recording";
        Dispatcher.UIThread.RunJobs();
        Assert.False(ais.IsEffectivelyVisible);
        // The small recorder's switch, kept when it's pressed.
        var pill = view.GetVisualDescendants().OfType<CheckBox>().Single(b => b.Name == "ShowPill");
        Assert.True(pill.IsChecked);
        pill.IsChecked = false;
        Assert.False(host.Settings.ShowPill);

        model.Section = "AI";
        Dispatcher.UIThread.RunJobs();
        Assert.Same(ais, Assert.Single(view.GetVisualDescendants().OfType<MacAiEngines>()));
        w.Close();
    }

    [AvaloniaFact]
    public async Task Picking_who_writes_notes_changes_only_the_cards_that_say_so()
    {
        var all = AiTestData.MixedOverview();
        var lib = new FakeAiLibrary { Overview = all with { Engines = [.. all.Engines.Select(e => e with { State = "ready", Installed = true })] } };
        lib.OnDefaults = (notes, ask, _) => lib.Overview = lib.Overview! with { Notes = notes ?? lib.Overview.Notes, Ask = ask ?? lib.Overview.Ask };
        using var model = new AiEnginesModel(lib) { Here = true };
        await model.Load();
        AiEngineRow Row(string id) => model.Engines.Single(r => r.Id == id);
        var (claude, gemini, codex, keys, choices) = (Row("claude"), Row("gemini"), Row("codex"), model.Keys.ToList(), model.NotesChoices);
        model.Keys[0].Draft = "half a key";

        model.SelectedNotes = "codex";
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Writes your notes", Row("codex").About);
        Assert.NotSame(codex, Row("codex"));
        Assert.Same(claude, Row("claude"));
        Assert.Same(gemini, Row("gemini"));
        Assert.Equal(keys, model.Keys);
        Assert.Equal("half a key", model.Keys[0].Draft);
        Assert.Same(choices, model.NotesChoices);
        Assert.True(model.NotesChoices.Single(c => c.Current).Id == "codex");
    }

    [AvaloniaTheory]
    [InlineData(SkinKind.Mac)]
    [InlineData(SkinKind.Win)]
    public void The_recorder_can_be_put_away_from_the_pill_and_from_the_open_recorder(SkinKind skin)
    {
        try
        {
            ((App)Application.Current!).UseSkin(skin);
            var model = Demo.Recorder();
            int hidden = 0;
            model.OnHide = () => hidden++;
            Control view = skin == SkinKind.Mac ? new MacRecorder { DataContext = model } : new WinRecorder { DataContext = model };
            var w = new Window { Width = 420, Height = 600, RequestedThemeVariant = ThemeVariant.Light, Content = view };
            w.Show();
            Dispatcher.UIThread.RunJobs();
            var pill = view.FindControl<Border>("Pill")!;
            var menu = Assert.IsType<MenuFlyout>(pill.ContextFlyout);
            menu.ShowAt(pill);
            Dispatcher.UIThread.RunJobs();
            var item = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
            Assert.Equal(RecorderModel.HideWords, item.Header);
            item.Command!.Execute(null);
            menu.Hide();
            model.Expanded = true;
            Dispatcher.UIThread.RunJobs();
            var button = view.FindControl<Button>("HideRecorder")!;
            Assert.True(button.IsEffectivelyVisible);
            button.Command!.Execute(null);
            Assert.Equal(2, hidden);
            w.Close();
        }
        finally
        {
            ((App)Application.Current!).UseSkin(SkinKind.Mac);
        }
    }
}
