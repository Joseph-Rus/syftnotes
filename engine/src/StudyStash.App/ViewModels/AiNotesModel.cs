using StudyStash.App.Services;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StudyStash.Core;
using StudyStash.Core.Ai;
using StudyStash.Core.Rich;
using StudyStash.App.Services.Stores;

namespace StudyStash.App.ViewModels;

/// <summary>Where a lecture's notes stand: nothing running, an engine writing a fresh draft, a draft ready to
/// choose, the two side by side, or the last attempt failed. Never <c>Comparing</c> from the library itself — that's
/// this model's own "Compare" button, since the library only ever says none/working/ready/failed/cancelled.</summary>
public enum RewriteState { Idle, Rewriting, Ready, Comparing, Failed }

/// <summary>
/// The lecture's notes with "Rewrite notes" (design 17): the current notes never change on screen until "Use new" is
/// pressed, however long a rewrite takes or however it ends. Polls the library while a rewrite is running so a job
/// started elsewhere (another device, or before the app was last opened) still shows up here. The notes arrive before
/// their diagrams: while the library adds those, the byline says so quietly and the library is asked now and then, and
/// the diagrams appear in the notes on screen where they go, the rest of the page as it was. "Edit" turns the current
/// notes into a text editor (<see cref="NoteEdit"/>: their Markdown, a line for each diagram) until Save or Cancel.
/// Reads and drives one library's AI (<see cref="IAiLibrary"/>); the view is just this.
/// </summary>
public sealed partial class AiNotesModel : ObservableObject, IDisposable
{
    readonly IAiLibrary library;
    CancellationTokenSource? pollCts;
    string lastEngine = "";
    /// <summary>The lecture's notes as the library keeps them: "" while it has written none, when the notes on the page
    /// are what the student typed while it recorded (or the ones the lecture came with).</summary>
    string written = "";

    public AiNotesModel(IAiLibrary library) => this.library = library;

    public string LectureId { get; private set; } = "";
    /// <summary>The lecture's notes as the library keeps them ("" while it has written none): what's pasted in their
    /// place is based on them.</summary>
    public string Written => written;
    /// <summary>The engine id that wrote the notes on screen right now (<see cref="CurrentByline"/>'s engine): the
    /// "Rewrite notes with" menu shows it last, marked "Wrote the current notes".</summary>
    public string WriterId { get; private set; } = "ollama";

    /// <summary>What the lecture's Ask answer quotes, for the notes to highlight (the page links it to its Ask bar's:
    /// <see cref="AiAskModel.Highlights"/>); null until it does.</summary>
    [ObservableProperty] public partial NoteHighlights? Highlights { get; set; }

    [ObservableProperty] public partial RewriteState State { get; set; } = RewriteState.Idle;
    [ObservableProperty] public partial string CurrentMarkdown { get; set; } = "";
    [ObservableProperty] public partial string CurrentByline { get; set; } = "";
    [ObservableProperty] public partial string DraftMarkdown { get; set; } = "";
    [ObservableProperty] public partial string DraftByline { get; set; } = "";
    /// <summary>The engine rewriting (or that just finished, or failed): the bar's "Rewriting with Claude Code…".</summary>
    [ObservableProperty] public partial string EngineName { get; set; } = "";
    [ObservableProperty] public partial string Error { get; set; } = "";
    /// <summary>The "Rewrite notes with" menu's pick, before a rewrite starts (starts on the writer).</summary>
    [ObservableProperty] public partial string Engine { get; set; } = "ollama";
    [ObservableProperty] public partial bool MenuOpen { get; set; }
    /// <summary>Closes the "Rewrite notes with" popup once an engine is picked; the view wires this to the real flyout.</summary>
    public Action? CloseMenu { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }
    /// <summary>A refusal from the library (already installed, already running, …): a passing word, not a card.</summary>
    [ObservableProperty] public partial string? Say { get; set; }
    [ObservableProperty] public partial bool Offline { get; set; }
    [ObservableProperty] public partial bool OlderLibrary { get; set; }

    /// <summary>What the notes area shows: the draft once it's ready (or while comparing), the current notes
    /// otherwise — either way with a leading "Summary" heading dropped, since the header row already says it.</summary>
    public string ShownMarkdown => State is RewriteState.Ready or RewriteState.Comparing ? DraftBody
        : OnlyMine && HasMine ? TypedNotes.Only(CurrentBody) : CurrentBody;

    /// <summary>"Only my notes": what the student typed, and nothing that was added from the recording.</summary>
    [ObservableProperty] public partial bool OnlyMine { get; set; }
    partial void OnOnlyMineChanged(bool value) => OnPropertyChanged(nameof(ShownMarkdown));
    /// <summary>Some of the notes are the student's own words (typed while recording, or changed by hand since).</summary>
    public bool HasMine => TypedNotes.HasMarks(CurrentMarkdown);
    /// <summary>Every word of the notes is the student's own (what they typed while it recorded, when no notes were
    /// written from the recording): the line over them says just "What you wrote".</summary>
    public bool AllMine => TypedNotes.IsAllMine(CurrentMarkdown);
    /// <summary>Some of the notes are the student's and some were added from the recording: "Only my notes" has
    /// something to hide.</summary>
    public bool SomeMine => HasMine && !AllMine;
    /// <summary>Who wrote the rest, as the line over the notes names them ("Claude"); "" for an older lecture that doesn't say.</summary>
    public string Writer { get; private set; } = "";
    /// <summary>The line over the notes saying whose words are whose: with some of the student's, "What you wrote" in
    /// ink beside "Added by Claude from the recording" in grey; with none, just who wrote them.</summary>
    public string LegendAi => (HasMine ? "Added" : "Written") + (Writer.Length > 0 ? $" by {Writer}" : "") + " from the recording";
    [RelayCommand] void ToggleOnlyMine() => OnlyMine = !OnlyMine;
    public string ShownByline => State is RewriteState.Ready or RewriteState.Comparing ? DraftByline
        : DiagramsLine.Length == 0 ? CurrentByline : CurrentByline.Length == 0 ? DiagramsLine : $"{CurrentByline} · {DiagramsLine}";

    /// <summary>Who wrote the notes and when, on hover over the line that says whose words are whose.</summary>
    public string? BylineTip => ShownByline.Length > 0 ? ShownByline : null;

    /// <summary>"Adding diagrams…" while the library adds the current notes' diagrams (they follow the notes by a few
    /// minutes), "Diagrams added" once they've appeared, until the lecture is left; "" otherwise. On the byline.</summary>
    [ObservableProperty] public partial string DiagramsLine { get; set; } = "";
    public bool AddingDiagrams { get; private set; }
    /// <summary>The notes when the diagrams were first seen on their way: different once they're in.</summary>
    string beforeDiagrams = "";

    partial void OnDiagramsLineChanged(string value)
    {
        OnPropertyChanged(nameof(ShownByline));
        OnPropertyChanged(nameof(BylineTip));
    }
    /// <summary>The current and draft notes, each with a leading "Summary" heading dropped: what the compare
    /// view's two columns show side by side.</summary>
    public string CurrentBody => AiWords.DropLeadingSummary(CurrentMarkdown);
    public string DraftBody => AiWords.DropLeadingSummary(DraftMarkdown);
    public bool ShowRewriteButton => State == RewriteState.Idle && !Editing && !HistoryOpen;
    /// <summary>"Edit" sits beside "Rewrite notes", and goes when it does: the notes are edited while nothing else is
    /// changing them. That includes their diagrams, which follow the notes by a few minutes: an edit begun before they
    /// arrive has no line for them, so saving it would put notes without them over the ones that have them.</summary>
    public bool ShowEditButton => State == RewriteState.Idle && !Editing && !AddingDiagrams && !HistoryOpen;
    /// <summary>The notes as they read: not while the two are compared side by side, or the editor has their place.</summary>
    public bool ShowNotes => !IsComparing && !Editing && !HistoryOpen;
    public bool ShowBar => State is RewriteState.Rewriting or RewriteState.Ready or RewriteState.Failed;
    public bool Dimmed => MenuOpen;
    public bool IsRewriting => State == RewriteState.Rewriting;
    public bool IsReady => State == RewriteState.Ready;
    public bool IsComparing => State == RewriteState.Comparing;
    public bool IsFailed => State == RewriteState.Failed;

    /// <summary>The failed bar's words, built the same way the matching problem card would be, so the two agree.</summary>
    public string FailedTitle => AiWords.ProblemTitle(AiProblemKind.RewriteFailed, EngineName, "");
    public string FailedMessage => AiWords.ProblemMessage(AiProblemKind.RewriteFailed, EngineName, "", "", 0, Error);
    public string RewritingLead => $"Rewriting with {EngineName}…";
    /// <summary>What follows the lead: the current notes stay; or, while the library isn't answering the page's checks,
    /// that it's still trying (the rewrite goes on in the library either way).</summary>
    public string RewritingDetail => Offline ? " Can't reach your library right now. Still trying." : " Your current notes stay until the new ones are ready.";
    public string ReadyLead => $"New notes from {EngineName} are ready.";
    public string DraftHeading => $"New notes from {EngineName}";

    public EngineMenuModel Menu { get; } = new() { Header = "Rewrite notes with", Width = 280, FooterText = "Keeps your current notes until you choose" };

    /// <summary>Fired once "Use new" saves the draft as the lecture's notes: the host reloads the lecture.</summary>
    public event Action? NotesChanged;
    /// <summary>How long to wait between polls while working (2 s; 5 s while only diagrams are on their way); tests
    /// make this instant.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;
    /// <summary>What "now" is, for the draft's "just now"/"5 min ago" byline; tests can fix it.</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.Now;

    static string FindEngineId(string engineName) => Engines.Order.FirstOrDefault(id => Engines.Name(id) == engineName, "ollama");

    partial void OnStateChanged(RewriteState value)
    {
        OnPropertyChanged(nameof(ShownMarkdown));
        OnPropertyChanged(nameof(ShownByline));
        OnPropertyChanged(nameof(BylineTip));
        OnPropertyChanged(nameof(ShowRewriteButton));
        OnPropertyChanged(nameof(ShowEditButton));
        OnPropertyChanged(nameof(ShowNotes));
        OnPropertyChanged(nameof(ShowBar));
        OnPropertyChanged(nameof(IsRewriting));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(IsComparing));
        OnPropertyChanged(nameof(IsFailed));
    }

    partial void OnEngineNameChanged(string value)
    {
        OnPropertyChanged(nameof(FailedTitle));
        OnPropertyChanged(nameof(FailedMessage));
        OnPropertyChanged(nameof(RewritingLead));
        OnPropertyChanged(nameof(ReadyLead));
        OnPropertyChanged(nameof(DraftHeading));
    }

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(FailedMessage));

    partial void OnOfflineChanged(bool value) => OnPropertyChanged(nameof(RewritingDetail));

    partial void OnMenuOpenChanged(bool value) => OnPropertyChanged(nameof(Dimmed));

    partial void OnEngineChanged(string value)
    {
        foreach (var i in Menu.Items) i.Selected = i.Id == value;
    }

    /// <summary>Sets the notes as they stand right now (from the lecture the host already has), then reads the
    /// library once to build the "Rewrite notes with" menu and pick up any job already running.
    /// <paramref name="typed"/>: the library has written no notes for the lecture, and these are what the student
    /// typed while it recorded, which the page shows as theirs.</summary>
    public async Task Load(string lectureId, string markdown, string notesModel, string updatedAt, bool typed = false)
    {
        LectureId = lectureId;
        written = typed ? "" : markdown;
        SetCurrent(markdown, Engines.WrittenBy(notesModel), updatedAt);
        Engine = WriterId;
        await Refresh();
    }

    void SetCurrent(string markdown, string engineName, string updatedAt)
    {
        bool changed = markdown != CurrentMarkdown;
        CurrentMarkdown = markdown;
        CurrentByline = AiWords.WrittenByline(engineName, updatedAt);
        WriterId = FindEngineId(engineName);
        Writer = engineName;
        OnPropertyChanged(nameof(CurrentBody));
        OnPropertyChanged(nameof(HasMine));
        OnPropertyChanged(nameof(AllMine));
        OnPropertyChanged(nameof(SomeMine));
        OnPropertyChanged(nameof(LegendAi));
        OnPropertyChanged(nameof(ShownMarkdown));
        OnPropertyChanged(nameof(ShownByline));
        OnPropertyChanged(nameof(BylineTip));
        // Notes that changed under an editor nobody has typed in yet: it starts again from them. Typed in, it keeps
        // the student's words, and Save hears from the library that the notes changed.
        if (changed && Editing && !EditDirty) BeginEdit();
    }

    [RelayCommand]
    public Task Refresh() => LoadOnce();

    async Task LoadOnce()
    {
        AiOverview? overview;
        RewriteInfo? info;
        try
        {
            overview = await library.EnginesAsync();
            info = await library.RewriteAsync(LectureId);
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] LoadOnce"))
        {
            Offline = true;
            return;
        }
        if (overview is null || info is null)
        {
            OlderLibrary = true;
            return;
        }
        OlderLibrary = false;
        Offline = false;
        Apply(info);
        BuildMenu(overview);
    }

    void BuildMenu(AiOverview overview)
    {
        var usable = overview.Engines.Where(e => AiStatusStore.StateOf(e) != AiEngineState.NotInstalled).ToList();
        var others = usable.Where(e => e.Id != WriterId);
        var ordered = others.Where(e => e.Id == Engine).Concat(others.Where(e => e.Id != Engine));
        var writer = usable.FirstOrDefault(e => e.Id == WriterId);
        var full = writer is null ? ordered : ordered.Append(writer);

        Menu.Items.Clear();
        foreach (var e in full)
        {
            bool isWriter = e.Id == WriterId;
            var state = AiStatusStore.StateOf(e);
            var item = new EngineMenuItem(e.Id, e.Name, AiWords.RewriteEngineSubtitle(e.Id, state, isWriter), isWriter, AiWords.EngineUsable(state));
            item.Command = new AsyncRelayCommand(() => Rewrite(item.Id));
            Menu.Items.Add(item);
        }
        if (Menu.Items.All(i => i.Id != Engine)) Engine = WriterId;
        foreach (var i in Menu.Items) i.Selected = i.Id == Engine;
    }

    void Apply(RewriteInfo info)
    {
        Offline = false; // the library answered
        if (info.Current is { } cur)
        {
            written = cur.Markdown;
            // The library has written no notes for this lecture (a recording too short for them, say): what's on the
            // page is what the student typed (or the notes it came with), and it stays there.
            if (cur.Markdown.Length > 0 || CurrentMarkdown.Length == 0) SetCurrent(cur.Markdown, cur.By, cur.At);
        }
        EngineName = info.EngineName;
        Error = info.Error;
        if (info.Engine.Length > 0) lastEngine = info.Engine;
        if (info.Draft is { } d)
        {
            DraftMarkdown = d.Markdown;
            DraftByline = AiWords.DraftByline(d.By, d.At, Now());
            OnPropertyChanged(nameof(DraftBody));
            OnPropertyChanged(nameof(ShownMarkdown));
        }
        State = info.State switch
        {
            "working" => RewriteState.Rewriting,
            "ready" => RewriteState.Ready,
            "failed" => RewriteState.Failed,
            _ => State == RewriteState.Comparing ? RewriteState.Comparing : RewriteState.Idle,
        };
        Change = info.Change;
        bool was = AddingDiagrams;
        AddingDiagrams = info.Diagrams == "adding";
        if (AddingDiagrams != was) OnPropertyChanged(nameof(ShowEditButton));
        if (AddingDiagrams && !was) beforeDiagrams = CurrentMarkdown;
        if (AddingDiagrams) DiagramsLine = "Adding diagrams…";
        else if (was) DiagramsLine = CurrentMarkdown != beforeDiagrams ? "Diagrams added" : "";
        if (Polls) { if (pollCts is null) StartPolling(); }
        else StopPolling();
    }

    /// <summary>The library is asked again while a rewrite runs or diagrams are on their way.</summary>
    bool Polls => State == RewriteState.Rewriting || AddingDiagrams;

    void StartPolling()
    {
        var cts = new CancellationTokenSource();
        pollCts = cts;
        _ = PollLoop(cts.Token);
    }

    void StopPolling()
    {
        pollCts?.Cancel();
        pollCts = null;
    }

    /// <summary>Asks again every few seconds while <see cref="Polls"/>. A call that doesn't reach the library shows Offline and
    /// is tried again on the next tick (Offline clears when one works); one the library refuses stops it; however the loop ends, it clears <c>pollCts</c> if that is still
    /// its own, so the next <see cref="Apply"/> can start it again.</summary>
    async Task PollLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && Polls)
            {
                await Delay(TimeSpan.FromSeconds(State == RewriteState.Rewriting ? 2 : 5), ct);
                if (ct.IsCancellationRequested) return;
                RewriteInfo? info;
                try
                {
                    info = await library.RewriteAsync(LectureId);
                }
                catch (LibraryRefusedException ex)
                {
                    // The library answered, and said no (the lecture was deleted on another device, say): asking again
                    // wouldn't change that, so the page stops checking and says what it said.
                    Offline = false; // it answered
                    Say = ex.Message;
                    return;
                }
                catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] PollLoop"))
                {
                    // Not reached this time: the next check tries again.
                    Offline = true;
                    continue;
                }
                if (ct.IsCancellationRequested) return;
                if (info is null)
                {
                    OlderLibrary = true;
                    return;
                }
                Apply(info);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancel()/Dispose() stopped this on purpose.
        }
        finally
        {
            if (pollCts is { } mine && mine.Token == ct) pollCts = null;
        }
    }

    [RelayCommand]
    async Task Rewrite(string engine)
    {
        if (Busy) return;
        Busy = true;
        Say = null;
        lastEngine = engine;
        // The pick shows as picked, and the menu goes: the bar under the notes says what happens next.
        Engine = engine;
        CloseMenu?.Invoke();
        try
        {
            var info = await library.RewriteStartAsync(LectureId, engine);
            MenuOpen = false;
            if (info is null) { OlderLibrary = true; return; }
            Apply(info);
        }
        catch (LibraryRefusedException ex)
        {
            Say = ex.Message;
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] Rewrite"))
        {
            Offline = true;
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    async Task Cancel()
    {
        Busy = true;
        try
        {
            var info = await library.RewriteCancelAsync(LectureId);
            if (info is null) { OlderLibrary = true; return; }
            Apply(info);
        }
        catch (LibraryRefusedException ex)
        {
            Say = ex.Message;
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] Cancel"))
        {
            Offline = true;
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    async Task KeepOld()
    {
        Busy = true;
        try
        {
            var info = await library.RewriteKeepAsync(LectureId);
            if (info is null) { OlderLibrary = true; return; }
            Apply(info);
        }
        catch (LibraryRefusedException ex)
        {
            Say = ex.Message;
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] KeepOld"))
        {
            Offline = true;
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    void Compare()
    {
        if (State == RewriteState.Ready) State = RewriteState.Comparing;
    }

    [RelayCommand]
    void BackFromCompare()
    {
        if (State == RewriteState.Comparing) State = RewriteState.Ready;
    }

    [RelayCommand]
    async Task UseNew()
    {
        Busy = true;
        try
        {
            var info = await library.RewriteUseAsync(LectureId);
            if (info is null) { OlderLibrary = true; return; }
            Apply(info);
            NotesChanged?.Invoke();
        }
        catch (LibraryRefusedException ex)
        {
            Say = ex.Message;
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] UseNew"))
        {
            Offline = true;
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    Task TryAgain() => Rewrite(lastEngine.Length > 0 ? lastEngine : WriterId);

    // --- Notes from an AI Syft Notes doesn't run, and putting earlier notes back ---------------------------------------

    /// <summary>The last change to the notes (what made it, who, when) and whether Undo or Redo can follow: the line
    /// over the notes ("Notes replaced by Claude · Undo") while it's recent.</summary>
    [ObservableProperty] public partial NotesChange? Change { get; set; }
    partial void OnChangeChanged(NotesChange? value)
    {
        OnPropertyChanged(nameof(ChangeLine));
        UndoChanged();
    }

    /// <summary>How long after a change its Undo line stays over the notes (⌘Z and History do any time).</summary>
    public static readonly TimeSpan UndoLineFor = TimeSpan.FromMinutes(30);

    /// <summary>The change whose line the student put away (×).</summary>
    string dismissedChange = "";

    public bool CanUndo => Change is { CanUndo: true } && !Busy && !Editing;
    public bool CanRedo => Change is { CanRedo: true } && !Busy && !Editing;
    public string ChangeLine => Change is { } c ? AiWords.ChangeWords(c.Kind, c.By) : "";
    /// <summary>The Undo line shows right after a change (one made in the last <see cref="UndoLineFor"/>, here or by an
    /// AI app while the student was away) that can be undone or redone, until it's put away.</summary>
    public bool ShowChange => Change is { } c && (c.CanUndo || c.CanRedo) && c.Id != dismissedChange && !Editing && !HistoryOpen
        && AiWords.ParseUntil(c.At) is { } at && Now() - at < UndoLineFor;

    [RelayCommand]
    void DismissChange()
    {
        dismissedChange = Change?.Id ?? "";
        OnPropertyChanged(nameof(ShowChange));
    }

    /// <summary>Undo: the notes before the last change, put back (a change of its own, so Redo, or Undo again, takes it
    /// back).</summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    Task Undo() => PutBack(() => library.UndoNotesAsync(LectureId, Change?.Id));

    [RelayCommand(CanExecute = nameof(CanRedo))]
    Task Redo() => PutBack(() => library.RedoNotesAsync(LectureId, Change?.Id));

    async Task PutBack(Func<Task<RewriteInfo?>> ask)
    {
        if (Busy || Editing) return;
        CloseMenu?.Invoke();
        Busy = true;
        Say = null;
        try
        {
            var info = await ask();
            if (info is null) { OlderLibrary = true; return; }
            Apply(info);
            NotesChanged?.Invoke();
        }
        catch (LibraryRefusedException ex) when (ex.Status == 412)
        {
            // Changed on another device or in another app since this page last looked: nothing was undone, and the
            // page shows the notes as they are now, with their own Undo.
            Say = AiWords.ChangedElsewhere;
            NotesChanged?.Invoke();
        }
        catch (LibraryRefusedException ex)
        {
            Say = ex.Message;
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] PutBack"))
        {
            Offline = true;
        }
        finally
        {
            Busy = false;
        }
    }

    // --- History: every version of the notes, any of them put back ----------------------------------------------------

    /// <summary>What History is, under its title.</summary>
    public const string HistoryLine = "Every change to these notes is kept: the library writing them, your edits, AI apps, pastes and undos. Pick one to see what it would change, then restore it.";

    /// <summary>History is open in the notes' place: the versions, newest first, and the one picked against the notes now.</summary>
    [ObservableProperty] public partial bool HistoryOpen { get; set; }
    partial void OnHistoryOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowNotes));
        OnPropertyChanged(nameof(ShowEditButton));
        OnPropertyChanged(nameof(ShowRewriteButton));
        OnPropertyChanged(nameof(ShowChange));
    }

    public ObservableCollection<VersionRow> Versions { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPicked), nameof(PickedIsNow))]
    public partial VersionRow? Picked { get; set; }
    public bool HasPicked => Picked is not null;
    public bool PickedIsNow => Picked is { Current: true };
    /// <summary>What putting the picked version back would change: lines it brings back, lines it takes away.</summary>
    public ObservableCollection<DiffRow> PickedChanges { get; } = [];
    [ObservableProperty] public partial string PickedSummary { get; set; } = "";
    /// <summary>The picked version's words, when it's the notes now (nothing to compare).</summary>
    [ObservableProperty] public partial string PickedMarkdown { get; set; } = "";

    [RelayCommand]
    public async Task OpenHistory()
    {
        if (Editing || Busy) return;
        CloseMenu?.Invoke();
        Say = null;
        try
        {
            var versions = await library.NotesVersionsAsync(LectureId);
            if (versions is null) { OlderLibrary = true; Say = "Your library runs an older Syft Notes. Update it to see these notes' history."; return; }
            Versions.Clear();
            foreach (var v in versions) Versions.Add(new VersionRow(v, Now()));
            HistoryOpen = true;
            await Pick(Versions.Skip(1).FirstOrDefault() ?? Versions.FirstOrDefault());
        }
        catch (LibraryRefusedException ex)
        {
            Say = ex.Message;
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] OpenHistory"))
        {
            Offline = true;
        }
    }

    [RelayCommand]
    void CloseHistory()
    {
        HistoryOpen = false;
        Picked = null;
        PickedChanges.Clear();
    }

    /// <summary>Shows one version against the notes now.</summary>
    [RelayCommand]
    public async Task Pick(VersionRow? row)
    {
        foreach (var r in Versions) r.Selected = ReferenceEquals(r, row);
        Picked = row;
        PickedChanges.Clear();
        PickedSummary = "";
        PickedMarkdown = "";
        if (row is null) return;
        try
        {
            if (await library.NotesVersionAsync(LectureId, row.Id) is not { } version || !ReferenceEquals(Picked, row)) return;
            if (row.Current)
            {
                PickedMarkdown = AiWords.DropLeadingSummary(version.Markdown);
                PickedSummary = "These are the notes now.";
                return;
            }
            var changes = NoteDiff.Lines(written, version.Markdown);
            foreach (var line in changes) PickedChanges.Add(new DiffRow(line));
            int added = changes.Count(l => l.Kind == DiffKind.Added), removed = changes.Count(l => l.Kind == DiffKind.Removed);
            PickedSummary = AiWords.DiffSummary(added, removed);
        }
        catch (LibraryRefusedException ex)
        {
            PickedSummary = ex.Message;
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] Pick"))
        {
            Offline = true;
        }
    }

    /// <summary>Puts the picked version back as the notes, a new version of its own (undone like any change).</summary>
    [RelayCommand]
    async Task RestorePicked()
    {
        if (Picked is not { Current: false } row) return;
        await PutBack(() => library.RestoreNotesAsync(LectureId, row.Id));
        if (!Offline && Say is null) CloseHistory();
    }

    /// <summary>"Copy for your AI", from the Rewrite menu (the page's <see cref="FreeAiModel"/> does it); null leaves it out.</summary>
    public Action? OnCopyForAi
    {
        get;
        set
        {
            field = value;
            BuildActions();
        }
    }

    /// <summary>"Paste notes", from the Rewrite menu: the page's paste box opens; null leaves it out.</summary>
    public Action? OnPasteNotes
    {
        get;
        set
        {
            field = value;
            BuildActions();
        }
    }

    /// <summary>The Rewrite menu's actions under its engines: copy these notes' lecture for a free chat, paste notes a chat
    /// wrote, and the notes' History.</summary>
    void BuildActions()
    {
        Menu.Actions.Clear();
        if (OnCopyForAi is { } copy)
            Menu.Actions.Add(new MenuAction("content_copy", "Copy for your AI", "For ChatGPT, Claude or Gemini", new RelayCommand(() =>
            {
                CloseMenu?.Invoke();
                copy();
            })));
        if (OnPasteNotes is { } paste)
            Menu.Actions.Add(new MenuAction("content_paste", "Paste notes", "Notes a chat wrote, in place of these", new RelayCommand(() =>
            {
                CloseMenu?.Invoke();
                paste();
            })));
        Menu.Actions.Add(new MenuAction("history", "History", "Every version, to put one back", OpenHistoryCommand));
    }

    // --- Editing the notes by hand --------------------------------------------------------------------------------

    NoteEdit? edit;
    /// <summary>The notes the edit started from, whole.</summary>
    string editFrom = "";
    /// <summary>The library's own notes when the edit started (<see cref="written"/>): the library is told, so it never
    /// saves over other ones unseen.</summary>
    string editBase = "";

    /// <summary>The student is editing the current notes: the notes area is a text editor until Save or Cancel.</summary>
    [ObservableProperty] public partial bool Editing { get; set; }
    /// <summary>The editor's text: the notes' Markdown without the leading "Summary" heading (the header row says it),
    /// each diagram one line (<see cref="NoteEdit"/>).</summary>
    [ObservableProperty] public partial string EditText { get; set; } = "";
    /// <summary>Why the last Save didn't save, said in the editor (what was typed is still there); "" otherwise.</summary>
    [ObservableProperty] public partial string EditProblem { get; set; } = "";
    public bool HasEditProblem => EditProblem.Length > 0;
    /// <summary>The notes have diagrams, each a "[Diagram 1]" line in the editor: it says what those lines are.</summary>
    public bool EditHasDiagrams => edit?.HasDiagrams == true;
    /// <summary>Something's been typed that isn't saved: the host keeps these notes when their lecture is left.</summary>
    public bool EditDirty => Editing && edit is not null && EditText.ReplaceLineEndings("\n") != editStart;
    public bool CanSaveEdit => !Busy && EditText.Trim().Length > 0;

    partial void OnEditingChanged(bool value)
    {
        UndoChanged();
        OnPropertyChanged(nameof(ShowRewriteButton));
        OnPropertyChanged(nameof(ShowEditButton));
        OnPropertyChanged(nameof(ShowNotes));
        OnPropertyChanged(nameof(EditDirty));
    }

    partial void OnEditTextChanged(string value)
    {
        OnPropertyChanged(nameof(EditDirty));
        OnPropertyChanged(nameof(CanSaveEdit));
    }

    partial void OnEditProblemChanged(string value) => OnPropertyChanged(nameof(HasEditProblem));

    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSaveEdit));
        UndoChanged();
    }

    /// <summary>Undo and Redo (their buttons, and ⌘Z) follow the last change, and whether anything else is going on.</summary>
    void UndoChanged()
    {
        OnPropertyChanged(nameof(ShowChange));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The editor's text as the edit began: the notes without the marks round the student's own words (they
    /// read as they do on the page; <see cref="TypedNotes.Remark"/> puts the marks back when it's saved).</summary>
    string editStart = "";

    void BeginEdit()
    {
        editFrom = CurrentMarkdown;
        editBase = written;
        edit = NoteEdit.Begin(CurrentBody);
        editStart = TypedNotes.Unmarked(edit.Text);
        EditText = editStart;
        OnPropertyChanged(nameof(EditHasDiagrams));
        OnPropertyChanged(nameof(EditDirty));
    }

    [RelayCommand]
    void Edit()
    {
        if (Editing || State != RewriteState.Idle || AddingDiagrams) return;
        EditProblem = "";
        BeginEdit();
        Editing = true;
    }

    /// <summary>What's typed and not saved, to keep for later (the host writes it down, so it outlives the app): the
    /// notes the edit started from, and the editor's text. Null when nothing is.</summary>
    public (string From, string Text)? Unsaved => EditDirty ? (editFrom, EditText) : null;

    /// <summary>Puts back typing kept from before (<see cref="Unsaved"/>): the editor opens with it, as an edit of the
    /// notes it started from. If the lecture's notes are other ones by now, Save says so, as it does for any edit.</summary>
    public void RestoreEdit(string from, string text)
    {
        if (Editing || State != RewriteState.Idle) return;
        editFrom = from;
        editBase = from == CurrentMarkdown ? written : from;
        edit = NoteEdit.Begin(AiWords.DropLeadingSummary(from));
        editStart = TypedNotes.Unmarked(edit.Text);
        EditProblem = "";
        EditText = text;
        Editing = true;
        OnPropertyChanged(nameof(EditHasDiagrams));
        OnPropertyChanged(nameof(EditDirty));
    }

    [RelayCommand]
    void CancelEdit()
    {
        Editing = false;
        EditProblem = "";
        edit = null;
        EditText = "";
    }

    /// <summary>Saves what's in the editor as the lecture's notes. With nothing typed, it just closes. When the library
    /// has other notes by now (their diagrams arrived, or another device changed them) nothing is saved: the editor
    /// says so and stays, and Save again is the student's choice to put theirs over them.</summary>
    [RelayCommand]
    async Task SaveEdit()
    {
        if (!Editing || edit is null || Busy || !CanSaveEdit) return;
        if (!EditDirty)
        {
            CancelEdit();
            return;
        }
        Busy = true;
        try
        {
            // The leading "Summary" heading the editor leaves out goes back as it was.
            string head = editFrom[..(editFrom.Length - AiWords.DropLeadingSummary(editFrom).Length)];
            // A line left as it was keeps whose it was; one the student changed or added is theirs.
            var info = await library.EditNotesAsync(LectureId, head + edit.End(TypedNotes.Remark(EditText, edit.Text)), Notes.Fingerprint(editBase));
            if (info is null)
            {
                OlderLibrary = true;
                EditProblem = AiWords.EditNeedsNewerLibrary;
                return;
            }
            CancelEdit();
            Apply(info);
            NotesChanged?.Invoke();
        }
        catch (LibraryRefusedException ex) when (ex.Status == 412)
        {
            EditProblem = await SeeWhatChanged() ? AiWords.EditNotesChanged : AiWords.EditOffline;
        }
        catch (LibraryRefusedException ex)
        {
            EditProblem = AiWords.EditRefused(ex.Status, ex.Message);
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] SaveEdit"))
        {
            Offline = true;
            EditProblem = AiWords.EditOffline;
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>The notes as the library has them now become what the edit is based on, the typing untouched: so the
    /// next Save says so truthfully. False when the library couldn't be asked.</summary>
    async Task<bool> SeeWhatChanged()
    {
        try
        {
            if (await library.RewriteAsync(LectureId) is not { } info) return false;
            Apply(info);
            editFrom = CurrentMarkdown;
            editBase = written;
            return true;
        }
        catch (Exception e) when (LibraryCall.Handled(e, "[ai-notes] SeeWhatChanged"))
        {
            return false;
        }
    }

    [RelayCommand]
    void Dismiss()
    {
        if (State == RewriteState.Failed) { State = RewriteState.Idle; Error = ""; }
    }

    public void Dispose() => StopPolling();
}

/// <summary>One version in a lecture's notes' History: what made it and who, in plain words ("Written by Claude", "Your
/// edit", "Pasted from a chat", "Put back"), and when.</summary>
public sealed partial class VersionRow(NotesKept version, DateTime now) : ObservableObject
{
    public string Id { get; } = version.Id;
    public bool Current { get; } = version.Current;
    public string Words { get; } = AiWords.VersionWords(version.Kind, version.By);
    public string When { get; } = AiWords.VersionWhen(version.At, now) + (version.Current ? " · now" : "");
    [ObservableProperty] public partial bool Selected { get; set; }
}

/// <summary>A line of History's comparison as it's shown: one the version would bring back (marked green), one it
/// would take away (pink, struck through), one the same, or a fold of unchanged ones ("…").</summary>
public sealed class DiffRow(DiffLine line)
{
    public string Text { get; } = line.Text.Length == 0 ? " " : line.Text;
    public bool Added { get; } = line.Kind == DiffKind.Added;
    public bool Removed { get; } = line.Kind == DiffKind.Removed;
}
