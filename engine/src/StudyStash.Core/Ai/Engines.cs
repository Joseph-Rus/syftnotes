using System.Globalization;
using System.Text.RegularExpressions;

namespace StudyStash.Core.Ai;

/// <summary>
/// What the library's laptop and web app call to find out whether each AI is ready, without ever asking the AI
/// itself: a probe is a plain function so tests can fake every one of them and never touch a real account, a real
/// terminal, or <c>localhost:11434</c>.
/// </summary>
public sealed record EngineChecks
{
    /// <summary>Where a command lives, or null when it isn't on this computer (<see cref="AiProvider.Which"/>).</summary>
    public required Func<string, string?> Which { get; init; }
    /// <summary>Whether a file exists (a credential file's existence is a hint, never its contents).</summary>
    public required Func<string, bool> FileExists { get; init; }
    /// <summary>An environment variable's value, or null.</summary>
    public required Func<string, string?> Env { get; init; }
    public required Func<bool> OllamaInstalled { get; init; }
    /// <summary>Installed models, biggest first, or null when Ollama isn't answering.</summary>
    public required Func<string, Task<List<(string Name, double SizeGb)>?>> OllamaModels { get; init; }
    /// <summary>Start Ollama and wait for it to answer. True once it does.</summary>
    public required Func<string, Task<bool>> StartOllama { get; init; }
    /// <summary>Pull a model through Ollama's API, reporting bytes done and total as it goes.</summary>
    public required Func<string, string, Action<long, long>?, CancellationToken, Task<(bool Ok, string Why)>> PullModel { get; init; }
    /// <summary>Open a terminal on this computer running the sign-in command for a provider. What it said, or
    /// throws saying why not.</summary>
    public required Func<string, string, string, string> OpenSignIn { get; init; }
    public required Func<DateTime> Now { get; init; }
    /// <summary>Whether the student gave an engine an API key (<see cref="ApiKeys"/>): it's usable then, CLI or not.</summary>
    public Func<string, bool> HasKey { get; init; } = _ => false;
    /// <summary>Install the Ollama app on this computer from its maker's own download, reporting bytes done and total
    /// as it comes down. True when it's installed afterwards.</summary>
    public Func<Action<long, long>?, Task<bool>> InstallOllama { get; init; } = _ => Task.FromResult(false);
    /// <summary>This computer's memory in GB, or null when it can't be told: which free model it can run.</summary>
    public Func<double?> RamGb { get; init; } = () => null;
    /// <summary>Free room on the disk models are kept on, in GB, or null when it can't be told.</summary>
    public Func<double?> DiskFreeGb { get; init; } = () => null;

    /// <summary>Whether an AI's own status command says it's signed in, which asks nothing of the account; null when it
    /// can't be told (<see cref="AgentSignIn"/> looks the same way while a sign-in waits).</summary>
    public Func<string, bool?> SignedIn { get; init; } = _ => null;

    /// <summary>The real probes: this computer, its files, its environment, its Ollama, its terminals.</summary>
    public static readonly EngineChecks Machine = new()
    {
        Which = AiProvider.Which,
        FileExists = File.Exists,
        Env = Environment.GetEnvironmentVariable,
        OllamaInstalled = () => Ollama.Installed(),
        OllamaModels = host => Ollama.ListModelsAsync(host),
        StartOllama = host => Ollama.StartAsync(host),
        PullModel = (model, host, progress, ct) => Ollama.PullAsync(model, host, progress, ct: ct),
        InstallOllama = progress => Ready.InstallOllamaAsync(_ => { }, progress, StudyStash.Core.Machine.Platform, StudyStash.Core.Machine.Run, Ready.Download),
        RamGb = StudyStash.Core.Machine.TotalRamGb,
        DiskFreeGb = () => StudyStash.Core.Machine.DiskFreeGb(),
        OpenSignIn = (home, terminal, id) =>
        {
            // Gemini signs in to Syft Notes' own home for agy, the one its notes run in.
            var (exe, args) = id == "gemini" && AiProvider.Which(Antigravity.Binary) is { } agy
                ? Antigravity.InTerminal(agy, OperatingSystem.IsWindows())
                : Engines.SignInCommand(id);
            return $"Opened {Terminal.RunCommand(home, terminal, exe, [.. args])} to sign in to {Engines.Name(id)}.";
        },
        Now = () => DateTime.Now,
        SignedIn = id =>
        {
            // Gemini's lists its models over the internet, so no answer there says nothing about the sign-in.
            if (id is not ("claude" or "codex") || AiProvider.Which(AgentCli.Get(id).Binary) is not { } exe) return null;
            var cli = AgentCli.Get(id);
            return StudyStash.Core.Machine.Run(exe, cli.StatusArgs, TimeSpan.FromSeconds(20), cli.Env()) is { } r ? AgentCli.ReadStatus(id, r).SignedIn : null;
        },
    };

    /// <summary>Nothing is installed and no action does anything: for tests that don't care about AI at all.</summary>
    public static readonly EngineChecks Off = new()
    {
        Which = _ => null,
        FileExists = _ => false,
        Env = _ => null,
        OllamaInstalled = () => false,
        OllamaModels = _ => Task.FromResult<List<(string, double)>?>(null),
        StartOllama = _ => Task.FromResult(false),
        PullModel = (_, _, _, _) => Task.FromResult((false, "nothing here downloads a model")),
        OpenSignIn = (_, _, id) => throw new InvalidOperationException($"{Engines.Tool(id)} isn't installed on this computer."),
        Now = () => DateTime.Now,
    };
}

/// <summary>
/// The four AIs the library can pick from, in the order the design shows them, and whether each is ready right now
/// — installed, signed in, running, its model at hand — worked out from probes that never call an account.
/// </summary>
public static class Engines
{
    public static readonly string[] Order = ["ollama", "claude", "codex", "gemini"];

    /// <summary>An AI's name, as the person using Syft Notes knows it: who wrote a lecture's notes, who answered, who
    /// is at its limit. Claude and ChatGPT, not the tools Syft Notes reaches them through (<see cref="Tool"/>).</summary>
    public static string Name(string id) => id switch
    {
        "ollama" => "Ollama",
        "claude" => "Claude",
        "codex" => "ChatGPT",
        "gemini" => "Gemini",
        _ => id,
    };

    /// <summary>The tool Syft Notes reaches an AI through, for the few places that are about the tool itself (what
    /// is installed, what a terminal runs): Claude Code for Claude, Codex for ChatGPT.</summary>
    public static string Tool(string id) => id switch
    {
        "claude" => "Claude Code",
        "codex" => "Codex",
        "gemini" => "Antigravity CLI",
        _ => Name(id),
    };

    /// <summary>Which engine wrote a lecture's notes, from the model name the pipeline recorded
    /// (<see cref="AiJobs.Describe"/>: an Ollama model like "qwen3:30b", or "Claude sonnet", "ChatGPT", "Gemini …").</summary>
    public static string WhoWrote(string notesModel) => notesModel switch
    {
        // Notes the student brought back from a chat, or that an AI app saved without saying which it is.
        _ when notesModel.StartsWith(YourAi, StringComparison.Ordinal) => YourAi,
        SharedLecture.Writer => SharedLecture.Writer,
        _ when notesModel.StartsWith("Claude", StringComparison.Ordinal) => "Claude",
        _ when notesModel.StartsWith("ChatGPT", StringComparison.Ordinal) || notesModel.StartsWith("Codex", StringComparison.Ordinal) => "ChatGPT",
        _ when notesModel.StartsWith("Gemini", StringComparison.Ordinal) => "Gemini",
        { Length: > 0 } => "Ollama",
        _ => "",
    };

    /// <summary>Who wrote notes the library didn't write itself, when it can't say which AI: "your AI". The one place
    /// this name is said (pasted notes, an AI app that doesn't say which it is): change it here and it changes in the
    /// notes' byline, their file, the Undo line and History.</summary>
    public const string YourAi = "your AI";

    /// <summary>The writer of notes pasted from a chat ("Paste notes"), as the note's file and its byline name them.</summary>
    public const string PastedWriter = YourAi + " (pasted from a chat)";

    /// <summary>What a lecture's notes' byline names: the AI (<see cref="WhoWrote"/>), or, when another model than the
    /// one asked wrote them ("Gemini · Gemini 3.5 Flash-Lite (Flash's free daily limit is used up)"), that model and
    /// why.</summary>
    public static string WrittenBy(string notesModel) =>
        notesModel.IndexOf(" · ", StringComparison.Ordinal) is var at and > 0 && WhoWrote(notesModel) is { Length: > 0 } who && who != "Ollama"
            ? notesModel[(at + 3)..] : WhoWrote(notesModel);

    /// <summary>The command a terminal runs to sign in ("claude", "codex login"; Gemini's runs in Syft Notes' own home
    /// for agy, <see cref="Antigravity.InTerminal"/>, so "agy" here is only its name).</summary>
    public static (string Exe, string[] Args) SignInCommand(string id) => id switch
    {
        "codex" => ("codex", ["login"]),
        "gemini" => ("agy", []),
        _ => ("claude", []),
    };

    /// <summary>The sign-in as words to type: Gemini's in Syft Notes' own home for agy (<see cref="Antigravity.SignInLine"/>).</summary>
    public static string SignInWords(string id)
    {
        if (id == "gemini") return Antigravity.SignInLine(OperatingSystem.IsWindows());
        var (exe, args) = SignInCommand(id);
        return args.Length == 0 ? exe : exe + " " + string.Join(' ', args);
    }

    // --- reading an error for what it means, never for who's right -------------------------------------------

    // A sign-in that ran out is said without "log in" too: "OAuth token has expired. Please obtain a new token…".
    static readonly Regex AuthLike = new(@"not (logged|signed) in|log ?in|sign ?in|authenticat|unauthori[sz]ed|\b401\b|api key|credential|oauth|token (has )?(expired|been revoked)|session (has )?expired",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // A key that's turned down ("Invalid API key · Fix external API key") isn't fixed by signing in; a CLI that's signed
    // out says "api key" too, but with its /login.
    static readonly Regex KeyRefused = new(@"api key", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex LoginLike = new(@"log ?in", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Google's own words for an allowance that's used up ("RESOURCE_EXHAUSTED", "You have exhausted your capacity"):
    // matched as a limit too, though no real used-up Gemini account has been seen here yet.
    static readonly Regex LimitLike = new(@"usage limit|rate limit|quota|limit reached|too many requests|\b429\b|resets? (at|in)|resource.?exhausted|exhausted your|allowance (is |was |has been )?used up",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex InDuration = new(@"in (\d+)\s*(hour|minute)s?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex AtTime = new(@"at (\d{1,2})(?::(\d{2}))?\s*([ap]m)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool LooksLikeAuth(string error) => AuthLike.IsMatch(error);
    public static bool LooksLikeLimit(string error) => LimitLike.IsMatch(error);

    // Claude Code's sign-in was being renewed by another of its processes on this computer (or one that stopped halfway
    // left the renewal locked): "Failed to refresh OAuth token: another Claude Code process is refreshing it or exited
    // mid-refresh. This is usually transient; retry in a minute…", "Could not refresh your login because another Claude
    // Code process is refreshing it…". Not signed out: Anthropic's docs say to try again in a minute.
    static readonly Regex RefreshBusy = new(@"another Claude Code process is refreshing", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Whether Claude Code stopped only because another of its processes was renewing the sign-in, so the
    /// same run works again a little later (<see cref="ClaudeProvider.RefreshWait"/>).</summary>
    public static bool LooksLikeRefreshBusy(string error) => RefreshBusy.IsMatch(error);

    /// <summary>Whether an AI's error means the student has to sign in to it again (signed out, or its sign-in ran
    /// out): an auth error that isn't a turned-down API key.</summary>
    public static bool LooksSignedOut(string error) =>
        LooksLikeAuth(error) && !(KeyRefused.IsMatch(error) && !LoginLike.IsMatch(error));

    const string SignInAgain = " needs you to sign in again.";
    const string NotesBecause = "Your notes weren't written because ";
    const string RewriteBecause = "The notes weren't rewritten because ";

    /// <summary>Why a lecture has no notes when the AI that writes them needs signing in again, kept as the lecture's
    /// own reason so the app, the phone and the library's pages all say it. Once the AI answers again the library
    /// writes those notes by itself (<see cref="AiJobs.SignedInAgain"/>, <see cref="Store.RequeueSignedIn"/>).</summary>
    public static string NotesNeedSignIn(string name) =>
        $"{NotesBecause}{name}{SignInAgain} Sign in from Settings → Your AI, and they're written then.";

    /// <summary>An AI that couldn't be reached, as a student is told wherever it shows: the setup chats, Ask.</summary>
    public static string CouldntBeReached(string brand) => $"{brand} couldn't be reached. Check your internet connection.";

    /// <summary>An AI that stopped without an answer worth showing: the setup chats' words, and Ask's.</summary>
    public static string DidntAnswer(string brand) => $"{brand} didn't answer. Try again.";

    /// <summary>Why a lecture has no notes yet when no AI is chosen to write them: its reason on every page, until a first
    /// AI is chosen (<see cref="Store.RequeueNoAi"/> then writes them).</summary>
    public const string NotesNeedAnAi = "Your notes aren't written yet because no AI writes them. Choose one in Settings → Your AI, and they're written then.";

    const string WaitBecause = "Your notes aren't written yet because ";
    const string WaitThen = " They're written by themselves once it's back.";

    /// <summary>Why a lecture has no notes yet when the AI that writes them hit its usage limit (Gemini's free allowance
    /// used up for the week, say): kept as the lecture's reason, so every page says it, and the library writes those
    /// notes by itself once the limit is over (<see cref="Store.RequeueLimited"/>). <paramref name="until"/>, when
    /// it's known, is said in the student's time.</summary>
    public static string NotesWaitForLimit(string name, DateTime? until) =>
        $"{WaitBecause}{name}{(name == "Gemini" ? "'s allowance is used up" : " hit its usage limit")}"
        + (until is { } t ? $" until {UntilWords(t)}." : " for now.") + WaitThen;

    /// <summary>"Tue 3 Nov, 9:00 am", in this computer's time.</summary>
    public static string UntilWords(DateTime t) =>
        (t.Kind == DateTimeKind.Utc ? t.ToLocalTime() : t).ToString("ddd d MMM, h:mm tt", CultureInfo.InvariantCulture).Replace("AM", "am").Replace("PM", "pm");

    /// <summary>The AI a lecture's reason says hit its limit (<see cref="NotesWaitForLimit"/>), or null.</summary>
    public static string? WaitsForLimit(string why)
    {
        if (!why.StartsWith(WaitBecause, StringComparison.Ordinal)) return null;
        string rest = why[WaitBecause.Length..];
        int end = rest.IndexOf("'s allowance", StringComparison.Ordinal) is var a and > 0 ? a : rest.IndexOf(" hit its usage limit", StringComparison.Ordinal);
        return end > 0 ? rest[..end] : null;
    }

    /// <summary>When the limit in a lecture's reason ends, as it says it ("Tue 3 Nov, 9:00 am"), or "" for "for now".</summary>
    public static string LimitUntil(string why)
    {
        int at = why.IndexOf(" until ", StringComparison.Ordinal);
        int end = at < 0 ? -1 : why.IndexOf(WaitThen, at, StringComparison.Ordinal);
        return at > 0 && end > at ? why[(at + 7)..end].TrimEnd('.') : "";
    }

    /// <summary>The start every <see cref="NotesWaitForLimit"/> reason for <paramref name="name"/> has.</summary>
    public static string WaitPrefix(string name) => WaitBecause + name;

    /// <summary>The same for notes that were to be written again: the ones there stay as they were.</summary>
    public static string RewriteNeedsSignIn(string name) =>
        $"{RewriteBecause}{name}{SignInAgain} Sign in from Settings → Your AI, then rewrite them.";

    /// <summary>The AI a lecture's reason says needs signing in again (<see cref="NotesNeedSignIn"/>,
    /// <see cref="RewriteNeedsSignIn"/>), or null when the reason is anything else.</summary>
    public static string? NeedsSignIn(string why)
    {
        string start = why.StartsWith(NotesBecause, StringComparison.Ordinal) ? NotesBecause
            : why.StartsWith(RewriteBecause, StringComparison.Ordinal) ? RewriteBecause : "";
        int end = start.Length > 0 ? why.IndexOf(SignInAgain, start.Length, StringComparison.Ordinal) : -1;
        return end > start.Length ? why[start.Length..end] : null;
    }

    /// <summary>When a usage limit's error ("resets at 3pm", "at 3:00 PM", "in 2 hours") lasts until: that time
    /// today (tomorrow if it's already past), or an hour from now when nothing in the message says.</summary>
    public static DateTime UntilFrom(string error, DateTime now)
    {
        if (InDuration.Match(error) is { Success: true } d)
        {
            int n = int.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture);
            return d.Groups[2].Value.Equals("hour", StringComparison.OrdinalIgnoreCase) ? now.AddHours(n) : now.AddMinutes(n);
        }
        if (AtTime.Match(error) is { Success: true } a)
        {
            int hour = int.Parse(a.Groups[1].Value, CultureInfo.InvariantCulture) % 12;
            int minute = a.Groups[2].Success ? int.Parse(a.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            if (a.Groups[3].Value.Equals("pm", StringComparison.OrdinalIgnoreCase)) hour += 12;
            var t = new DateTime(now.Year, now.Month, now.Day, hour, minute, 0, now.Kind);
            return t <= now ? t.AddDays(1) : t;
        }
        return now.AddHours(1);
    }

    // --- credential-file hints (existence only: never read what's inside) --------------------------------------

    static string CodexAuthPath(EngineChecks checks) =>
        Path.Combine(checks.Env("CODEX_HOME") is { Length: > 0 } h ? h : Path.Combine(Py.UserHome(), ".codex"), "auth.json");
    static string GeminiCredsPath => Path.Combine(Py.UserHome(), ".gemini", "oauth_creds.json");

    /// <summary>Whether a not-yet-tested CLI looks signed in from files/env alone. Claude keeps its login in the
    /// Keychain on macOS, so its absence proves nothing: it always comes back unchecked, never not-signed-in.</summary>
    static bool? Hinted(string id, EngineChecks checks) => id switch
    {
        "codex" => checks.FileExists(CodexAuthPath(checks)) || checks.Env("OPENAI_API_KEY") is { Length: > 0 },
        // Gemini runs through Google's Antigravity (agy), in Syft Notes' own home for it, where agy 1.4.5 keeps its
        // sign-in in a file of its own (only whether it's there is looked at). Its absence proves nothing (another
        // version may keep it elsewhere): without it or a key in the environment, it's unchecked until tried.
        "gemini" => checks.Env("GEMINI_API_KEY") is { Length: > 0 } || checks.FileExists(GeminiCredsPath)
            || checks.FileExists(Path.Combine(Antigravity.Home(), ".gemini", "antigravity-cli", "antigravity-oauth-token")) ? true : null,
        _ => null, // claude
    };

    static bool LimitedNow(string id, AiSettings settings, EngineChecks checks) =>
        settings.Limits.TryGetValue(id, out string? until) && DateTime.TryParse(until, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
        && t > checks.Now();

    /// <summary>Whether a job whose AI can't answer may go to Ollama instead: Fallback is on, and Ollama is installed on
    /// this computer to take it (a student on Gemini alone never set it up). The one rule for Ask, the notes, and what
    /// Settings says about them.</summary>
    public static bool CanFallBack(AiSettings settings, EngineChecks checks) => settings.Fallback && checks.OllamaInstalled();

    /// <summary>
    /// Whether an engine (never Ollama, the fallback itself) is known unusable right now — not installed, not
    /// signed in, or over its usage limit — worked out without contacting an account, so it can be checked before
    /// a real run: Ask's up-front fallback and the notes-writing pre-flight fallback both call this, so they agree
    /// on when a job really runs on Ollama instead. Null when it looks fine to try.
    /// </summary>
    public static string? KnownUnusableWhy(string id, AiSettings settings, EngineChecks checks)
    {
        if (id is "ollama" or "") return null;
        var (state, _) = CliState(id, settings, checks);
        return state switch
        {
            "not_installed" => $"{Name(id)} isn't set up on your library's computer.",
            "not_signed_in" => $"{Name(id)} isn't signed in on your library.",
            "limited" => $"{Name(id)} hit its usage limit.",
            _ => null,
        };
    }

    /// <summary>Whether an AI is known to need signing in to, from what its last run or check said.</summary>
    public static bool SignedOut(string id, AiSettings settings, EngineChecks checks) =>
        id is not ("ollama" or "") && CliState(id, settings, checks).State == "not_signed_in";

    static (string State, string Until) CliState(string id, AiSettings settings, EngineChecks checks)
    {
        if (checks.Which(AiProviders.Get(id).Binary) is null && !checks.HasKey(id)) return ("not_installed", "");
        if (LimitedNow(id, settings, checks)) return ("limited", settings.Limits[id]);
        string test = settings.Tests.GetValueOrDefault(id, "");
        if (test == "works") return ("ready", "");
        if (test.Length > 0) return (LooksLikeAuth(test) ? "not_signed_in" : "failed", "");
        return (Hinted(id, checks) == false && !checks.HasKey(id) ? "not_signed_in" : "unchecked", "");
    }

    static async Task<EngineInfo> OllamaRowAsync(AiSettings settings, Config cfg, EngineChecks checks)
    {
        bool installed = checks.OllamaInstalled();
        var installedModels = installed ? await checks.OllamaModels(cfg.OllamaHost) : null;
        string usable = installedModels is null ? "" : UsableFreeModel(cfg, installedModels) ?? "";
        string state = !installed ? "not_installed"
            : installedModels is null ? "not_running"
            : usable.Length == 0 ? "model_missing"
            : "ready";
        var models = (installedModels ?? []).Select(m => new ModelOption(m.Name, $"{m.Name} ({Ollama.SizeLabel(m.SizeGb)})")).ToList();
        string wanted = FreeModel(cfg, checks);
        return new EngineInfo("ollama", Name("ollama"), state)
        {
            Installed = installed, Model = usable.Length > 0 ? usable : cfg.EffectiveSummaryModel, Models = models, Site = AiProviders.Get("ollama").Site,
            SetUpGb = state == "ready" ? 0 : Ollama.DownloadGb(wanted),
            Small = wanted == Ollama.SmallModel,
        };
    }

    /// <summary>Whether anyone chose the free AI's model on this library (in Settings, or setup's own download): a
    /// new library's is only the built-in default.</summary>
    public static bool FreeModelChosen(Config cfg) => cfg.SummaryModel.Length > 0 || cfg.OllamaModel != Config.DefaultOllamaModel;

    /// <summary>
    /// The model the free AI writes notes with as this computer is now (<paramref name="installed"/>, Ollama's list):
    /// the library's own when it's installed; for a library nobody chose a model for, any model already on this
    /// computer (the best of them, never a cloud one), as the notes themselves would use it; null when there's none,
    /// and "Set it up" downloads one.
    /// </summary>
    public static string? UsableFreeModel(Config cfg, IReadOnlyList<(string Name, double SizeGb)> installed)
    {
        if (Ollama.HasModel(installed.Select(m => m.Name).ToList(), cfg.EffectiveSummaryModel)) return cfg.EffectiveSummaryModel;
        return FreeModelChosen(cfg) ? null : Ollama.LocalPick(installed);
    }

    /// <summary>
    /// The model the free AI writes notes with on this library's computer: the one the library was told to use, or,
    /// for a library nobody has chosen one for, the one this computer's memory can run. (A new library starts on
    /// <see cref="Config.DefaultOllamaModel"/>, 24 GB to download and for a computer with 40 GB of memory: a student's
    /// laptop set up from the app was left to download that.)
    /// </summary>
    public static string FreeModel(Config cfg, EngineChecks checks) =>
        FreeModelChosen(cfg) ? cfg.EffectiveSummaryModel : Ollama.RecommendedModel(checks.RamGb());

    static EngineInfo CliRow(string id, AiSettings settings, EngineChecks checks)
    {
        var provider = AiProviders.Get(id);
        var (state, until) = CliState(id, settings, checks);
        string test = settings.Tests.GetValueOrDefault(id, "");
        return new EngineInfo(id, Name(id), state)
        {
            Installed = checks.Which(provider.Binary) is not null || checks.HasKey(id),
            HasKey = checks.HasKey(id),
            Model = settings.Models.GetValueOrDefault(id, ""),
            Models = provider.Models.Select(m => new ModelOption(m.Id, m.Label)).ToList(),
            Site = provider.Site,
            Until = until,
            Why = state is "failed" or "not_signed_in" ? test : "",
        };
    }

    /// <summary>Every engine's state, and the problems worth telling the student about right now.</summary>
    public static async Task<AiOverview> StatusAsync(AiSettings settings, Config cfg, EngineChecks checks)
    {
        var engines = new List<EngineInfo> { await OllamaRowAsync(settings, cfg, checks) };
        foreach (string id in Order.Skip(1))
        {
            var row = CliRow(id, settings, checks);
            engines.Add(row.HasKey ? row with { KeyHint = ApiKeys.Hint(cfg.Home, id) } : row);
        }

        var problems = new List<AiProblemInfo>();
        bool Dismissed(string id) => settings.Dismissed.Contains(id);
        var ollama = engines[0];
        // Nobody chosen yet (a fresh library): an Ollama that isn't running is no problem to report.
        bool ollamaMatters = (settings.Picked("notes") || settings.Picked("ask"))
            && (settings.For("notes").Provider == "ollama" || settings.For("ask").Provider == "ollama" || CanFallBack(settings, checks));
        if (ollamaMatters && ollama.State == "not_running" && !Dismissed("engine_offline:ollama"))
            problems.Add(new AiProblemInfo("engine_offline:ollama", "engine_offline", "ollama", ollama.Name));
        if (ollamaMatters && ollama.State == "model_missing" && !Dismissed("model_missing:ollama"))
            problems.Add(new AiProblemInfo("model_missing:ollama", "model_missing", "ollama", ollama.Name) { Model = cfg.EffectiveSummaryModel });

        foreach (string job in new[] { "notes", "ask" })
        {
            string id = settings.For(job).Provider;
            if (id is "ollama" or "") continue;
            string pid = $"not_signed_in:{id}";
            if (Dismissed(pid) || problems.Any(p => p.Id == pid)) continue;
            var row = engines.First(e => e.Id == id);
            if (row.State != "not_signed_in") continue;
            problems.Add(new AiProblemInfo(pid, "not_signed_in", id, row.Name) { FallbackTo = CanFallBack(settings, checks) ? Name("ollama") : "" });
        }

        foreach (var (id, until) in settings.Limits)
        {
            if (!DateTime.TryParse(until, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) || t <= checks.Now()) continue;
            string pid = $"usage_limit:{id}:{until}";
            if (Dismissed(pid)) continue;
            problems.Add(new AiProblemInfo(pid, "usage_limit", id, Name(id)) { Until = until });
        }

        // Who draws the diagrams now: nobody when they're off, the designer the pick comes to, else the notes engine
        // itself (as it writes), the one the notes really go to once a fallback is counted.
        string notesNow = settings.For("notes").Provider;
        if (notesNow.Length > 0 && notesNow != "ollama" && CanFallBack(settings, checks) && KnownUnusableWhy(notesNow, settings, checks) is not null) notesNow = "ollama";
        string diagrams = DiagramEngines.Normal(settings.Diagrams);
        string by = settings.Kinds() == RichKinds.None || !settings.NotesChosen ? ""
            : (await DiagramEngines.PickAsync(settings, cfg, checks, notesNow))?.Engine ?? notesNow;
        return new AiOverview(engines, settings.For("notes").Provider, settings.Picked("ask") ? settings.For("ask").Provider : "", settings.Fallback, problems)
        {
            Diagrams = diagrams, DiagramsBy = by,
            Rich = new RichNotesInfo(settings.RichNotes && diagrams != DiagramEngines.Off, settings.RichDiagrams, settings.RichPlots, settings.RichDrawings),
            Speed = AiSpeed.Normal(settings.Speed),
        };
    }
}
