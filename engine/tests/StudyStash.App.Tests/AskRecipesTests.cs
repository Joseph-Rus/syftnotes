using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using StudyStash.App.ViewModels;
using StudyStash.App.Views;
using StudyStash.Core.Ai;
using StudyStash.Core.Tests;

namespace StudyStash.App.Tests;

/// <summary>Recipes in the Ask bar, against a library run here (its AI a stand-in): a slash word shows the recipes it
/// could be and Tab takes the first; the Prompts list asks one at once; one of the student's own can be made, changed
/// and deleted there.</summary>
public class AskRecipesTests
{
    static async Task<AiAskModel> BarAsync(StudyLibrary lib)
    {
        var ask = new AiAskModel(lib.Remote) { LectureId = "v1", ClassName = "BIO 110" };
        await ask.Load();
        ask.Engine = "claude";
        return ask;
    }

    [AvaloniaFact]
    public async Task A_slash_word_offers_the_recipes_it_could_be_and_Tab_takes_the_first()
    {
        await using var lib = await StudyLibrary.StartAsync();
        var ask = await BarAsync(lib);

        Assert.Equal(Recipes.BuiltIns.Count(r => r.For != "meeting"), ask.Recipes.Count); // a class's list; / finds them all
        Assert.False(ask.ShowRecipeMatches);
        ask.Question = "/";
        Assert.Equal(Recipes.BuiltIns.Count, ask.RecipeMatches.Count);
        ask.Question = "/stu";
        Assert.True(ask.ShowRecipeMatches);
        Assert.Equal("/study-guide", ask.RecipeMatches[0].Slash);

        Assert.True(ask.PickFirstRecipeCommand.CanExecute(null));
        ask.PickFirstRecipeCommand.Execute(null);
        Assert.Equal("/study-guide ", ask.Question);
        Assert.False(ask.ShowRecipeMatches); // a space after it: done choosing
        Assert.False(ask.PickFirstRecipeCommand.CanExecute(null)); // so Tab moves on as it always does

        ask.Question = "/study-guide just veins";
        await ask.AskCommand.ExecuteAsync(null);
        Assert.Contains("Write a study guide for this.", lib.Claude.Prompts[^1]);
        Assert.Contains("Also, from the student: just veins", lib.Claude.Prompts[^1]);
        Assert.Equal("/study-guide just veins", ask.Turns[^1].Question);
        Assert.Equal("Arteries, capillaries and veins.", ask.Turns[^1].Answer);
    }

    [AvaloniaFact]
    public async Task A_recipe_pressed_in_the_list_is_asked_at_once()
    {
        await using var lib = await StudyLibrary.StartAsync();
        var ask = await BarAsync(lib);

        await ask.Recipes.First(r => r.Recipe.Id == "tldr").Run.ExecuteAsync(null);

        Assert.Equal("/tldr", ask.Turns.Single().Question);
        Assert.Contains("Sum this up in five bullets", lib.Claude.Prompts[^1]);
        Assert.Equal("", ask.Question);
    }

    [AvaloniaFact]
    public async Task A_prompt_of_your_own_is_made_changed_and_deleted()
    {
        await using var lib = await StudyLibrary.StartAsync();
        var ask = await BarAsync(lib);
        int before = ask.Recipes.Count;

        ask.Question = "Which of this is on the lab practical?";
        ask.NewRecipeCommand.Execute(null);
        Assert.Equal((true, "Which of this is on the lab practical?"), (ask.EditingRecipe, ask.RecipePrompt)); // starts from the bar
        Assert.False(ask.SaveRecipeCommand.CanExecute(null)); // no name yet
        ask.RecipeName = "Lab practical";
        await ask.SaveRecipeCommand.ExecuteAsync(null);
        Assert.False(ask.EditingRecipe);
        Assert.Equal(("/lab-practical", true), (ask.Recipes[0].Slash, ask.Recipes[0].CanDelete));
        Assert.False(ask.Recipes.First(r => r.Recipe.Id == "exam").CanDelete);

        // Another by that name doesn't quietly take its place.
        ask.NewRecipeCommand.Execute(null);
        (ask.RecipeName, ask.RecipePrompt) = ("Lab practical", "Something else.");
        await ask.SaveRecipeCommand.ExecuteAsync(null);
        Assert.True(ask.EditingRecipe);
        Assert.Contains("already have a prompt called Lab practical", ask.RecipeProblem);
        ask.CancelRecipeCommand.Execute(null);

        ask.Recipes[0].Edit.Execute(null);
        Assert.Equal("Which of this is on the lab practical?", ask.RecipePrompt);
        (ask.RecipeName, ask.RecipePrompt) = ("Lab test", "What's on the lab test?");
        await ask.SaveRecipeCommand.ExecuteAsync(null);
        Assert.Equal("What's on the lab test?", ask.Recipes.Single(r => r.CanDelete).Recipe.Prompt);

        await ask.Recipes[0].Delete.ExecuteAsync(null);
        Assert.Equal(before, ask.Recipes.Count);
    }

    /// <summary>A meeting offers a meeting's prompts, a class its own; what they made themselves is always there.</summary>
    [AvaloniaFact]
    public async Task The_list_and_the_recorders_buttons_suit_whats_recorded()
    {
        await using var lib = await StudyLibrary.StartAsync();
        Recipes.Save(lib.Cfg.Home, "Client update", "Write three lines for the client.");
        var ask = await BarAsync(lib);
        string[] Ids(IEnumerable<RecipeRow> rows) => [.. rows.Select(r => r.Recipe.Id)];

        ask.NameScopes(Nouns.Meeting, "Acme");
        Assert.Equal(["client-update", "catch-me-up", "action-items"], Ids(ask.QuickRecipes));
        Assert.Contains("follow-up-email", Ids(ask.Recipes));
        Assert.DoesNotContain("exam", Ids(ask.Recipes));
        ask.Question = "/exam";
        Assert.Empty(ask.RecipeMatches); // typed in full: Enter sends it
        ask.Question = "/exa";
        Assert.Equal(["exam"], Ids(ask.RecipeMatches)); // still there to type
        ask.Question = "";

        ask.NameScopes(Nouns.Lecture, "BIO 110");
        Assert.Contains("explain-simply", Ids(ask.QuickRecipes));
        Assert.DoesNotContain("action-items", Ids(ask.Recipes));
        ask.NameScopes(Nouns.Recording, null);
        Assert.Contains("exam", Ids(ask.Recipes));
        Assert.Contains("action-items", Ids(ask.Recipes));

        Assert.True(ask.ShowQuickRecipes);
        await ask.QuickRecipes[0].Run.ExecuteAsync(null);
        Assert.False(ask.ShowQuickRecipes); // the chat has the room
    }

    [AvaloniaFact]
    public async Task A_library_too_old_for_recipes_shows_no_Recipes_button()
    {
        var ask = new AiAskModel(new FakeAiLibrary { Overview = AiDemo.Overview() });
        await ask.Load();
        Assert.False(ask.HasRecipes);
        ask.Question = "/stu";
        Assert.False(ask.ShowRecipeMatches);
    }

    [AvaloniaTheory]
    [InlineData(SkinKind.Mac)]
    [InlineData(SkinKind.Win)]
    public async Task The_bar_shows_the_matches_over_it_and_the_Recipes_list_asks_the_one_clicked(SkinKind skin)
    {
        await using var lib = await StudyLibrary.StartAsync();
        var ask = await BarAsync(lib);
        Control bar = skin == SkinKind.Mac ? new MacAiAskBar { DataContext = ask } : new WinAiAskBar { DataContext = ask };
        var w = MenuPickTests.Host(bar, skin);
        try
        {
            var popup = bar.GetVisualDescendants().OfType<Popup>().Single(p => p.Name == "RecipeMatchesPopup");
            Assert.False(popup.IsOpen);
            ask.Question = "/ex";
            Dispatcher.UIThread.RunJobs();
            Assert.True(popup.IsOpen);
            Assert.Contains(popup.Child!.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "/exam");
            ask.Question = "";
            Dispatcher.UIThread.RunJobs();
            Assert.False(popup.IsOpen);

            var button = bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RecipesButton");
            Assert.True(button.IsEffectivelyVisible);
            var menu = MenuPickTests.OpenFlyout(button);
            var row = menu.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Key terms")
                .GetVisualAncestors().OfType<Button>().First();
            MenuPickTests.Click(row);
            for (int i = 0; i < 200 && ask.Busy | ask.Turns.Count == 0; i++)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Equal("/key-terms", ask.Turns.Single().Question);
            Assert.False(button.Flyout!.IsOpen);
        }
        finally
        {
            w.Close();
        }
    }
}
