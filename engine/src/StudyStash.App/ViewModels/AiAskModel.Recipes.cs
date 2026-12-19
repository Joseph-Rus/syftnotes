using StudyStash.App.Services;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyStash.Core.Ai;

namespace StudyStash.App.ViewModels;

/// <summary>One recipe in an Ask bar's Prompts list, or under a half-typed <c>/stu</c>: its name, the <c>/</c> word
/// that asks it, a line on what it does, and (one of the student's own) a change and a delete.</summary>
public sealed class RecipeRow(Recipe recipe, AiAskModel ask)
{
    public Recipe Recipe { get; } = recipe;
    public string Name => Recipe.Name;
    public string Slash => "/" + Recipe.Id;
    public string About => Recipe.About;
    public bool CanDelete => !Recipe.BuiltIn;
    public string DeleteSaid => $"Delete the prompt {Recipe.Name}";
    public string EditSaid => $"Change the prompt {Recipe.Name}";
    /// <summary>From the Prompts list: asked at once. Under a half-typed slash: put in the bar, to add to or send.</summary>
    public IAsyncRelayCommand Run { get; } = new AsyncRelayCommand(() => ask.RunRecipe(recipe));
    public IRelayCommand Pick { get; } = new RelayCommand(() => ask.PickRecipe(recipe));
    public IRelayCommand Edit { get; } = new RelayCommand(() => ask.EditRecipe(recipe));
    public IAsyncRelayCommand Delete { get; } = new AsyncRelayCommand(() => ask.DeleteRecipe(recipe));
}

public sealed partial class AiAskModel
{
    /// <summary>Every recipe the library has, the student's own first: what a slash word can be.</summary>
    readonly List<RecipeRow> everyRecipe = [];
    /// <summary>The Prompts list: the student's own, then what suits what the bar is about (a class's study prompts, a
    /// meeting's), or all of them where both are (Home, a recording in no folder).</summary>
    public ObservableCollection<RecipeRow> Recipes { get; } = [];
    public bool HasRecipes => everyRecipe.Count > 0;

    /// <summary>The few one press away in the recorder, before anything's asked: the student's newest two, then the
    /// likeliest for what's being recorded.</summary>
    public ObservableCollection<RecipeRow> QuickRecipes { get; } = [];
    public bool ShowQuickRecipes => QuickRecipes.Count > 0 && !HasLatest && !Busy;
    const int QuickOnes = 3;
    static readonly string[] QuickInMeeting = ["catch-me-up", "action-items", "decisions"], QuickInLecture = ["catch-me-up", "explain-simply", "key-terms"];

    /// <summary>The recipes a half-typed <c>/stu</c> could be, shown over the bar while it's typed.</summary>
    public ObservableCollection<RecipeRow> RecipeMatches { get; } = [];
    public bool ShowRecipeMatches => RecipeMatches.Count > 0;

    /// <summary>A prompt being made or changed, in the Prompts list's place: its name, and what it asks.</summary>
    [ObservableProperty] public partial bool EditingRecipe { get; set; }
    [ObservableProperty] public partial string RecipeName { get; set; } = "";
    [ObservableProperty] public partial string RecipePrompt { get; set; } = "";
    [ObservableProperty] public partial string RecipeProblem { get; set; } = "";
    /// <summary>The one being changed (its id); null for a new one.</summary>
    string? changing;
    public string EditRecipeTitle => changing is null ? "New prompt" : "Change prompt";
    public bool CanSaveRecipe => RecipeName.Trim().Length > 0 && RecipePrompt.Trim().Length > 0;

    /// <summary>Puts the caret back in the bar after a recipe is picked from under it (the view wires this).</summary>
    public Action? Refocus { get; set; }

    partial void OnRecipeNameChanged(string value) => RecipeTyped();
    partial void OnRecipePromptChanged(string value) => RecipeTyped();
    void RecipeTyped()
    {
        RecipeProblem = "";
        SaveRecipeCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A new prompt, starting from the question in the bar when there is one.</summary>
    [RelayCommand]
    void NewRecipe() => StartRecipe(null, "", Question.Trim().StartsWith('/') ? "" : Question.Trim());

    public void EditRecipe(Recipe recipe) => StartRecipe(recipe.Id, recipe.Name, recipe.Prompt);

    void StartRecipe(string? was, string name, string prompt)
    {
        changing = was;
        (RecipeName, RecipePrompt, EditingRecipe) = (name, prompt, true);
        OnPropertyChanged(nameof(EditRecipeTitle));
    }

    [RelayCommand] void CancelRecipe() => EditingRecipe = false;

    /// <summary>Reads the library's recipes (with the engines, when the bar opens). A library too old has none.</summary>
    public async Task LoadRecipesAsync()
    {
        List<Recipe> recipes;
        try
        {
            recipes = await library.RecipesAsync();
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-ask] LoadRecipesAsync"))
        {
            return;
        }
        ShowRecipes(recipes);
    }

    void ShowRecipes(IEnumerable<Recipe> recipes)
    {
        everyRecipe.Clear();
        everyRecipe.AddRange(recipes.Select(r => new RecipeRow(r, this)));
        OnPropertyChanged(nameof(HasRecipes));
        RecipesFollowPlace();
        Matched();
    }

    /// <summary>The list and the quick ones, for what the bar is about now.</summary>
    void RecipesFollowPlace()
    {
        string about = Scope == "all" || noun == Nouns.Recording ? "" : noun;
        Recipes.Clear();
        foreach (var r in everyRecipe.Where(r => !r.Recipe.BuiltIn || about.Length == 0 || r.Recipe.For.Length == 0 || r.Recipe.For == about)
            .OrderBy(r => r.Recipe.BuiltIn && about.Length > 0 && r.Recipe.For.Length == 0)) Recipes.Add(r); // what's for either comes last
        QuickRecipes.Clear();
        var likely = (noun == Nouns.Lecture ? QuickInLecture : QuickInMeeting).Select(id => everyRecipe.FirstOrDefault(r => r.Recipe.BuiltIn && r.Recipe.Id == id)).OfType<RecipeRow>();
        foreach (var r in everyRecipe.Where(r => !r.Recipe.BuiltIn).Take(QuickOnes - 1).Concat(likely).Take(QuickOnes)) QuickRecipes.Add(r);
        OnPropertyChanged(nameof(ShowQuickRecipes));
    }

    /// <summary>The question changed: the recipes it could be.</summary>
    void RecipesFollowQuestion() => Matched();

    void Matched()
    {
        var mine = Core.Ai.Recipes.Matching(Question, Recipes.Concat(everyRecipe.Except(Recipes)).Select(r => r.Recipe)); // what suits the place first
        // A slash word typed in full is left alone: Enter sends it.
        if (mine.Count == 1 && "/" + mine[0].Id == Question.Trim()) mine = [];
        RecipeMatches.Clear();
        foreach (var r in mine) RecipeMatches.Add(everyRecipe.First(x => x.Recipe == r));
        OnPropertyChanged(nameof(ShowRecipeMatches));
        PickFirstRecipeCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A recipe picked under a half-typed slash: its slash word goes in the bar, a space after it, to send as
    /// it is or with more said after it.</summary>
    public void PickRecipe(Recipe recipe)
    {
        Question = "/" + recipe.Id + " ";
        Refocus?.Invoke();
    }

    /// <summary>Tab in the bar while a slash word is typed: the first recipe it could be.</summary>
    [RelayCommand(CanExecute = nameof(ShowRecipeMatches))]
    void PickFirstRecipe()
    {
        if (RecipeMatches.Count > 0) PickRecipe(RecipeMatches[0].Recipe);
    }

    /// <summary>A recipe pressed in the Prompts list: asked now, about what the bar is on.</summary>
    public async Task RunRecipe(Recipe recipe)
    {
        CloseRecipes?.Invoke();
        if (Busy) return;
        Question = "/" + recipe.Id;
        await AskCommand.ExecuteAsync(null);
    }

    /// <summary>Closes the Recipes popup; the view wires this to the real flyout.</summary>
    public Action? CloseRecipes { get; set; }

    /// <summary>Keeps the prompt being made or changed. A new one never takes another's place without being told to.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveRecipe))]
    async Task SaveRecipe()
    {
        string id = Core.Ai.Recipes.IdFor(RecipeName);
        if (id != changing && everyRecipe.FirstOrDefault(r => !r.Recipe.BuiltIn && r.Recipe.Id == id) is { } taken)
        {
            RecipeProblem = $"You already have a prompt called {taken.Name}. Pick another name, or change that one.";
            return;
        }
        Recipe? saved;
        try
        {
            saved = await library.SaveRecipeAsync(RecipeName.Trim(), RecipePrompt.Trim(), changing);
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-ask] SaveRecipe"))
        {
            RecipeProblem = "It couldn't be saved. Check that your library is answering, then try again.";
            return;
        }
        if (saved is null)
        {
            RecipeProblem = "Your library runs an older Syft Notes. Update it, then try again.";
            return;
        }
        EditingRecipe = false;
        await LoadRecipesAsync();
    }

    public async Task DeleteRecipe(Recipe recipe)
    {
        List<Recipe>? left;
        try
        {
            left = await library.DeleteRecipeAsync(recipe.Id);
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-ask] DeleteRecipe"))
        {
            return;
        }
        if (left is not null) ShowRecipes(left);
        else await LoadRecipesAsync();
    }

}
