using Avalonia;
using StudyStash.App.Platform;
using StudyStash.Core;

namespace StudyStash.App;

/// <summary>
/// Syft Notes. With no command it's the app (in the menu bar or the tray); given one (serve, mcp, doctor, ...) it's
/// the engine, so the library's service and Claude's MCP server run from the same program.
/// </summary>
static class Program
{
    /// <summary>Where settings, recordings and the model live (~/.study-stash, or --home).</summary>
    public static string Home { get; internal set; } = Configs.DefaultHome; // tests point it at a temp folder

    /// <summary>Started at login: stay in the menu bar or tray, open no window.</summary>
    public static bool Background { get; private set; }

    /// <summary>A lecture a friend shared that this copy was started with (Windows opens a .syft file so), or null.</summary>
    public static string? OpenedFile { get; private set; }

    static RollingLog? log;

    /// <summary>A line in logs/app.log (from any thread).</summary>
    public static void Log(string line) =>
        LazyInitializer.EnsureInitialized(ref log, () => new RollingLog(Path.Combine(Home, "logs", "app.log"))).Write(line);

    [STAThread]
    public static int Main(string[] args)
    {
        // First of all, so an error that ends any of what follows (Velopack's hooks, the engine's commands, the
        // background library among them) leaves a line in logs/app.log: only its folder is needed, and only then.
        int at = Array.IndexOf(args, "--home");
        if (at >= 0 && at + 1 < args.Length) Home = Path.GetFullPath(Py.ExpandUser(args[at + 1]));
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // Made only on a crash: the self-test checks --home is a new, empty folder before anything touches it.
            try
            {
                Directory.CreateDirectory(Path.Combine(Home, "logs"));
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
            }
            Log($"[crash] {e.ExceptionObject}");
        };
        // Velopack's installer and updater hooks first, as it asks (they end the process); nothing else is applied here.
        VelopackHooks.Run();
        // Linux: an AppImage copy takes itself off this account (it has no uninstaller of its own).
        if (args is ["--uninstall"]) return VelopackHooks.LinuxUninstall(Console.WriteLine);
        if (StudyStash.Library.Cli.IsCommand(args))
        {
            // No window here: nothing may check this process in with Launch Services as the app (a Mac), or opening Syft
            // Notes would find it "running" and show nothing. PDFKit did, as the library read a PDF.
            StudyStash.Core.Ai.DocumentText.UsePdfKit = false;
            // The library this app runs starts at login the way the app does: its login item, only when asked.
            StudyStash.Library.Cli.LoginItems = home => new(() => Desktop.StartsAtLogin(home), on => Desktop.StartAtLogin(on, home));
            // Listen's downloadable voices: Kokoro, through the sherpa-onnx the app already carries for Parakeet.
            StudyStash.Library.Cli.VoicePack = home => new StudyStash.Audio.KokoroVoices(home);
            return StudyStash.Library.Cli.RunAsync(args).GetAwaiter().GetResult();
        }
        // Gemini's agy (setup's sign-in, its check) runs in the same home of Syft Notes' own as the library's notes.
        StudyStash.Core.Ai.Antigravity.Home = () => StudyStash.Core.Ai.Antigravity.For(Home);
        StudyStash.Core.Ai.Antigravity.Ready = StudyStash.Core.Ai.Antigravity.ReadyHere;
        Background = args.Contains("--background");
        // CI's self-test, once the app it ran has quit: does the library still answer the phone? (No window.)
        if (SelfTest.Dir is not null && Environment.GetEnvironmentVariable("STUDYSTASH_SELFTEST_AFTER_QUIT") == "1") return SelfTest.AfterQuit(Home);
        // STUDYSTASH_SELFTEST: before anything touches --home (even making its logs folder, which would fail the
        // "new, empty folder" check), refuse a bad setup or start the self-test's own library and AI engine, so the
        // run that follows never reaches the real network.
        if (SelfTest.Prepare(Home) is int refusal) return refusal;
        Directory.CreateDirectory(Path.Combine(Home, "logs"));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log($"[error] a background task failed: {e.Exception}");
            e.SetObserved();
        };
        // One copy at a time: a second one asks the first to show itself (or record), then goes. One started at login
        // has nothing to show, so it just goes.
        int show = Array.IndexOf(args, "--show"), open = Array.IndexOf(args, "--open");
        // A .syft file opened in Explorer: Windows starts the program with its path.
        OpenedFile = args.FirstOrDefault(a => SyftFile.Is(a) && File.Exists(a)) is { } shared ? Path.GetFullPath(shared) : null;
        // "--open LINK": Windows opened a studystash: link, for a click on one of the app's notifications.
        string? word = open >= 0 && open + 1 < args.Length && NoticeLinks.WordFor(args[open + 1]) is { } click ? click
            : OpenedFile is not null ? Desktop.OpenWord(OpenedFile)
            : args.Contains("--record") ? "record"
            : show >= 0 && show + 1 < args.Length ? args[show + 1]
            : Background ? null : "show";
        // A Mac copy opened while an older one holds the folder (its menu bar copy, started at login before the update)
        // takes over from it instead (Desktop.TakeOver: never while a lecture is being recorded or written down there), so
        // the student sees the version just installed, and the move and the rename below find the old one gone.
        bool claimed = Desktop.Claim(Home) || word == "show" && Desktop.TakeOver(Home, Log);
        // A Mac copy opened from its DMG or Downloads offers once to move into Applications; moved, it opens there.
        if (MoveSheet.Run(Home, Background)) return 0;
        // The bundle's own name is Syft Notes.app now: one an older copy's updater left as Study Stash.app renames
        // itself, and opens again from there (MacRename.cs).
        if (MoveSheet.Rename(args)) return 0;
        if (!claimed)
        {
            if (word is null) Log("[app] Syft Notes is already running for this folder; this copy, started at login, goes");
            else if (Desktop.HandOff(Home, word)) Log($"[app] Syft Notes is already running for this folder: handed it \"{word}\"");
            else
            {
                Log("[app] Syft Notes is already running for this folder but didn't answer in 5 seconds; this copy goes");
                // Not nothing at all (a Mac): the system's own dialog says so, and what to do.
                Desktop.SayNotAnswering();
            }
            return 0;
        }
        Skin.Current = Skin.FromEnvironment();
        Log($"[app] Syft Notes {Engine.Version} starting ({Home})");
        // A Mac with its screen asleep: Avalonia can't start drawing and would end the app (MacDisplay.cs).
        MacDisplay.WaitUntilAwake(Log);
        int code = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        Log($"[app] quit ({code})");
        return code;
    }

    // AVALONIA_X11_CSD: Avalonia marks drawn decorations on X11 experimental. Without them a Linux window shows the
    // window manager's title bar above ours; if they're ever removed, that's what comes back, and nothing breaks.
#pragma warning disable AVALONIA_X11_CSD
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .With(new MacOSPlatformOptions { ShowInDock = false })
        // Linux: the app draws its windows' title bars itself, as on Windows (one bar, ours, with the minimise, maximise
        // and close buttons on the right), wherever a window extends into its decorations; the rest keep the system's.
        .With(new X11PlatformOptions { EnableDrawnDecorations = true })
        .LogToTrace();
#pragma warning restore AVALONIA_X11_CSD
}

/// <summary>
/// A log file that several threads (and a second copy handing off) write to, one whole line at a time. Past
/// <see cref="Limit"/> bytes it becomes app.log.1 and a new one starts, so it never fills the disk.
/// </summary>
sealed class RollingLog(string path, long limit = RollingLog.Limit)
{
    public const long Limit = 5 * 1024 * 1024;

    readonly Lock gate = new();
    StreamWriter? file;

    public void Write(string line)
    {
        lock (gate)
        {
            try
            {
                if (file is null || file.BaseStream.Length > limit)
                {
                    file?.Dispose();
                    file = null;
                    Roll();
                    // Delete lets another copy roll the file while this one has it open (Windows).
                    file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1)) { AutoFlush = true };
                }
                // To the end as it is now: another copy (handing off) may have written since, and a stream only knows
                // where it last wrote.
                file.BaseStream.Seek(0, SeekOrigin.End);
                file.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Nowhere to say it: a full disk or a folder gone. The app carries on, and tries a new file next time.
                try
                {
                    file?.Dispose();
                }
                catch (IOException)
                {
                }
                file = null;
            }
        }
    }

    void Roll()
    {
        try
        {
            if (new FileInfo(path) is { Exists: true } f && f.Length > limit) File.Move(path, path + ".1", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another copy has it open without letting it go (an older version); roll next time.
        }
    }
}
