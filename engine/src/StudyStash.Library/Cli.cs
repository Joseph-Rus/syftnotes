using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using StudyStash.Core;
using StudyStash.Core.Ai;

namespace StudyStash.Library;

/// <summary>
/// The engine's commands (`studystash ...`, or the Syft Notes app given a command): the library, the laptop, and
/// both. The app runs its library and its MCP server through these, so the bundle has one program.
/// </summary>
public static class Cli
{
    /// <summary>The words that make the app the engine instead of opening its windows.</summary>
    public static readonly string[] Commands = ["run", "serve", "helper", "setup", "init", "doctor", "update", "autostart", "version", "mcp", "ai", "extension-zip"];

    /// <summary>What a command the engine doesn't know prints: every command there is.</summary>
    public const string Usage = "usage: studystash run | serve | setup --page [--no-browser] | init\n"
        + "       | helper [--keep-alive] | helper remove | helper status   (the library in the background, answering the phone)\n"
        + "       | doctor [--role server|client] | update [--check] [--force]\n"
        + "       | autostart install|uninstall|status --role server | version\n"
        + "       | mcp [--client claude-desktop|claude-code|codex|gemini]   (the MCP server for AI apps, over stdin and stdout)\n"
        + "       | extension-zip [--firefox] OUT.zip   (the Canvas extension, packed for the Chrome Web Store, or for Firefox)\n"
        + "       | ai [use PROVIDER [--job notes|sort|ask|agent] [--model M] | test [PROVIDER] | ask QUESTION]   (each takes --home DIR)";

    /// <summary>The app's login item for a settings folder, handed in by the app's own Main: the library it runs then
    /// lets Settings (on this computer or a laptop) turn starting at login on and off. Null: `serve` offers none.</summary>
    public static Func<string, LoginSwitch>? LoginItems { get; set; }

    /// <summary>The voices Listen can download for a settings folder (Kokoro), handed in by the app's own Main, which
    /// carries sherpa-onnx to speak with them. Null: `serve` reads listens with the computer's own voices only.</summary>
    public static Func<string, StudyStash.Core.Study.IVoicePack>? VoicePack { get; set; }

    /// <summary>Set to "1" by the app for the library it runs as its child: the library stops cleanly once its input
    /// ends, which is how the app asks it to on Windows (there's no SIGTERM there), and what happens by itself when the
    /// app is gone for good (ended in Task Manager, or crashed), so no library is ever left running without it.</summary>
    public const string StopWhenInputEndsEnv = "STUDYSTASH_STOP_WHEN_INPUT_ENDS";

    /// <summary>Reads (and ignores) this process's input until it ends, then asks the command to stop.</summary>
    static void StopWhenInputEnds(CancellationTokenSource stop) => _ = Task.Run(async () =>
    {
        try
        {
            using var input = Console.OpenStandardInput();
            var buffer = new byte[256];
            while (await input.ReadAsync(buffer) > 0)
            {
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException or UnauthorizedAccessException)
        {
        }
        try
        {
            stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The command already finished.
        }
    });

    /// <summary>An error that stopped the background library, as one line of its log: its type and words (and those of
    /// the error under it, a port in use under a failed start), then where it was thrown, its top frames.</summary>
    internal static string CrashLine(Exception e)
    {
        var inner = e.GetBaseException();
        string what = $"{e.GetType().FullName}: {e.Message}" + (inner != e ? $" (from {inner.GetType().FullName}: {inner.Message})" : "");
        var frames = (e.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("at ", StringComparison.Ordinal)).Take(4);
        return string.Join(" | ", [what.ReplaceLineEndings(" "), .. frames]);
    }

    /// <summary>True when these arguments name a command (options may come first: <c>--home DIR run</c>).</summary>
    public static bool IsCommand(IReadOnlyList<string> args)
    {
        string[] valued = ["--home", "--role", "--drive-folder", McpClients.Option];
        for (int i = 0; i < args.Count; i++)
        {
            if (valued.Contains(args[i])) { i++; continue; }
            if (args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            return Commands.Contains(args[i]);
        }
        return false;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        // The commands:
        //   The library:   run | serve | setup --page | init
        //   Claude and AI: mcp | ai
        //   Both:          doctor | update | autostart | version
        //   Publishing:    extension-zip
        string[] valued = ["--home", "--role", "--drive-folder", McpClients.Option];
        string? Option(string name) => Array.IndexOf(args, name) is int i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        bool Flag(string name) => args.Contains(name);
        // The command and its words, wherever the options are: a service runs `studystash --home DIR run`.
        var words = args.Where((a, i) => !a.StartsWith("--", StringComparison.Ordinal) && (i == 0 || !valued.Contains(args[i - 1]))).ToList();
        string home = Path.GetFullPath(Option("--home") is string h ? Py.ExpandUser(h) : Configs.DefaultHome);
        // Gemini's agy runs in a home of this library's own, inside its own home (--home included).
        StudyStash.Core.Ai.Antigravity.Home = () => StudyStash.Core.Ai.Antigravity.For(home);
        StudyStash.Core.Ai.Antigravity.Ready = StudyStash.Core.Ai.Antigravity.ReadyHere;
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

        // Ctrl+C, or the service manager's SIGTERM: stop cleanly, as the Python engine's web server does, so a setup page
        // takes its setup_port file with it.
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            stop.Cancel();
        });

        string command = words.FirstOrDefault() ?? "";
        // Run as another program's child, which stops it by ending its input: the app's own library, or the background
        // library kept going by its own `helper --keep-alive`.
        bool tied = false;
        if (Env(StopWhenInputEndsEnv) == "1")
        {
            // Not passed on: an AI this library starts may start `mcp`, which talks over its own input.
            Environment.SetEnvironmentVariable(StopWhenInputEndsEnv, null);
            tied = command is "serve" or "run" or "helper";
            if (tied) StopWhenInputEnds(stop);
        }
        if (command is not ("version" or "extension-zip" or "")) Directory.CreateDirectory(home);
        return command switch
        {
            "run" => await Library(updates: true),
            "serve" => await Library(updates: false),
            "helper" => await Helper(),
            "setup" when Flag("--page") => await Setup(),
            "init" => Print($"Config: {Configs.WriteExample(home)}\nEdit it, or run `studystash setup --page` for the guided version."),
            "mcp" => await Mcp(),
            "ai" => await AiCommand(),
            "doctor" => await Doctor.RunAsync(home, Option("--role"), DoctorHost.ThisComputer()),
            "update" => await Update(),
            "autostart" => AutostartCommand(),
            "version" => Print(Engine.Version),
            "extension-zip" => ExtensionZip(words.ElementAtOrDefault(1), Flag("--firefox")),
            _ => Print(Usage, 2),
        };

        // Where `mcp` reads the library: the laptop's library, or this computer's own.
        static (string? Url, string Key) McpTarget(string home)
        {
            var cc = Configs.LoadClient(home);
            if (cc.ServerUrl.Length > 0) return (cc.ServerUrl, cc.PoolKey);
            var cfg = Configs.Load(home);
            return File.Exists(cfg.ConfigPath) ? ($"http://127.0.0.1:{cfg.WebPort}", cfg.PoolPassword) : (null, "");
        }

        // The zip to upload to the Chrome Web Store (docs/chrome-web-store.md), or with --firefox the one Mozilla signs
        // (docs/firefox-add-on.md): the extension without a connection, which a student's copy gets by pasting a code
        // from Syft Notes.
        static int ExtensionZip(string? output, bool firefox)
        {
            if (output is null) return Print("usage: studystash extension-zip [--firefox] OUT.zip", 2);
            string path = Path.GetFullPath(Py.ExpandUser(output));
            var names = firefox ? StudyStash.Core.Canvas.Extension.PackForFirefox(path) : StudyStash.Core.Canvas.Extension.PackForStore(path);
            return Print($"Packed Syft Notes for Canvas {StudyStash.Core.Canvas.Extension.Version()} for {(firefox ? "Firefox" : "the Chrome Web Store")}: {path}\n  {string.Join(", ", names)}");
        }

        static int Print(string text, int code = 0)
        {
            (code == 0 ? Console.Out : Console.Error).WriteLine(text);
            return code;
        }

        // Windows has no service manager to keep a service running: the Startup file's copy hands over to a windowless one,
        // which runs the service as a child and starts it again whenever it stops. True when this copy was that handover.
        bool UnderWindowsKeepAlive(string role)
        {
            if (!OperatingSystem.IsWindows() || !Autostart.UnderService(Env) || Env(Autostart.ChildEnv) is not null) return false;
            if (Env(Autostart.SupervisorEnv) is null) Autostart.Detach(args);
            else Autostart.KeepAlive(home, role, args);
            return true;
        }

        // --- the library ----------------------------------------------------------------------------------------------

        // Its pages, the laptop API, the pipeline, Claude's door, and (for `run`) updates.
        async Task<int> Library(bool updates, bool background = false)
        {
            if (UnderWindowsKeepAlive("server")) return 0;
            var cfg = Configs.Load(home);
            if (!File.Exists(cfg.ConfigPath)) return Print($"Not set up yet: run `studystash setup --page` (no {cfg.ConfigPath}).", 1);
            if (cfg.AdminPassword.Length == 0) // configs from 0.1 have none; Settings needed one then
            {
                cfg.AdminPassword = Http.TokenUrlSafe(12);
                Configs.Save(cfg);
                Console.WriteLine($"Created an admin password for the Settings page (see {cfg.ConfigPath}).");
            }
            if (Flag("--no-ollama")) cfg.OllamaEnabled = false;
            Console.WriteLine($"studystash {Engine.Version}: pool '{cfg.PoolName}' on port {cfg.WebPort}");
            using var store = new Store(cfg.DbPath, cfg.PoolDir);
            // Notes, sorting and Ask use the AI picked in Settings (ai.json): Ollama unless another is chosen. A lecture is
            // filed as soon as its notes are written; their diagrams follow, one lecture at a time, never holding up notes,
            // and the diagram pass says in the log what it drew, or why nothing.
            var ai = new AiJobs(home, () => cfg.OllamaHost) { Log = Console.WriteLine, GeminiBack = Antigravity.Back };
            // A library from before "nobody chosen yet" whose Ollama was only the old default says so now (before anything saves ai.json).
            if (ai.MigrateAiSettings(store.HasNotesFromOllamaOrUnknown)) Console.WriteLine("[ai] Ollama was only the old default and isn't here: no AI is chosen to write the notes yet");
            Pipeline? writer = null; // the pipeline, below: the diagrams wait while it writes notes
            var diagrams = new DiagramJobs(cfg, store, ai) { NotesBusy = () => writer?.Writing == true };
            var pipeline = writer = new Pipeline(cfg, store, ai.SortAsync, ai.SummarizeAsync, notesModel: () => ai.Describe("notes", cfg), notesFast: ai.NotesInFastMode,
                filed: id => diagrams.AfterFiled(id, ai.TakeDiagramsFollow(id)), limitUntil: ai.LimitUntil, sortedWith: () => ai.SortedWith);
            // An AI that needed signing in again answers once more: the lectures it couldn't write notes for meanwhile
            // get them now, without the student asking for each.
            ai.NotesAiChosen += () =>
            {
                int n = store.RequeueNoAi();
                if (n == 0) return;
                Console.WriteLine($"[pipeline] an AI is chosen: writing the notes of {n} lecture(s) that were waiting for one");
                pipeline.Wake();
            };
            ai.SignedInAgain += id =>
            {
                int n = store.RequeueSignedIn(Engines.Name(id));
                if (n == 0) return;
                Console.WriteLine($"[pipeline] {Engines.Name(id)} is signed in again: writing the notes of {n} lecture(s) it couldn't before");
                pipeline.Wake();
            };
            // An AI over its usage limit (Gemini's free allowance used up for the week): the lectures it couldn't write
            // notes for are written once the limit's over, at that time (a timer set for it, not a look every so often),
            // or as soon as it answers again. A restart sets the timers again from what's recorded.
            var limitTimers = new System.Collections.Concurrent.ConcurrentDictionary<string, Timer>();
            void WriteLimited(string id, string why)
            {
                int n = store.RequeueLimited(Engines.Name(id));
                if (n == 0) return;
                Console.WriteLine($"[pipeline] {Engines.Name(id)} {why}: writing the notes of {n} lecture(s) it couldn't before");
                pipeline.Wake();
            }
            void WhenLimitEnds(string id, DateTime until)
            {
                // A minute after the limit's end, so it's really over by then; one already past runs at once.
                var due = until.ToUniversalTime() - DateTime.UtcNow + TimeSpan.FromMinutes(1);
                if (due < TimeSpan.Zero) due = TimeSpan.Zero;
                if (due > TimeSpan.FromDays(40)) due = TimeSpan.FromDays(40);
                var timer = new Timer(_ => WriteLimited(id, "is past its usage limit"), null, due, Timeout.InfiniteTimeSpan);
                if (limitTimers.TryGetValue(id, out var before)) before.Dispose();
                limitTimers[id] = timer;
            }
            ai.Limited += WhenLimitEnds;
            ai.LimitOver += id => WriteLimited(id, "answers again");
            foreach (var (id, until) in ai.LimitsNow()) WhenLimitEnds(id, until);
            var working = pipeline.Start(stop.Token);
            var designing = diagrams.Start(stop.Token);
            var signedIn = KeepSignInsChecked(ai, () => cfg.OllamaEnabled, stop.Token);
            Task updating = Task.CompletedTask;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(
                IPAddress.TryParse(cfg.WebHost, out var ip) ? ip : IPAddress.Any, cfg.WebPort, o => o.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1));
            // Settings' "Update now": on a Mac or Linux this restarts the service onto the new version, this copy included.
            // One record of who may read through Claude, for the library's Settings and for Claude's door alike.
            var access = new ClaudeAccess(home);
            // One count of wrong passwords, for the library's own doors and for Claude's.
            var tries = new PasswordTries();
            // Search over files that aren't lectures (the Canvas mirror, the AI's files, readable folders).
            var fileIndex = LibraryWeb.MakeFileIndex(cfg, store);
            var indexing = fileIndex.RunAsync(Console.WriteLine, stop.Token);
            // Canvas, through the Chrome extension: one queue for the sync and for AIs' reads.
            var canvas = new StudyStash.Core.Canvas.CanvasSync(home, c => store.ClassDir(c)) { KnownClass = c => cfg.ClassNames().Contains(c) };
            // After a sync, an AI explores each class it hasn't explored yet, and tries again where it failed (Settings can ask again).
            var scout = new StudyStash.Core.Canvas.Scout(home, c => store.ClassDir(c), ai);
            canvas.Synced += classes =>
            {
                if (ai.AgentReady().Ok)
                    scout.Queue(StudyStash.Core.Canvas.Scout.ToExplore(classes, StudyStash.Core.Canvas.CanvasSettings.Load(home).Scouts,
                        c => File.Exists(Path.Combine(store.ClassDir(c), "Canvas", "canvas-recipe.md")), DateTimeOffset.Now));
            };
            // The phone over Google Drive (docs/phone-google.md): its link runs here, in the library, so the phone is
            // answered whenever the library runs, the app open or not. It starts once the app has connected an account.
            string? driveFolder = Option("--drive-folder") is { Length: > 0 } df ? Path.GetFullPath(df) : null;
            using var phone = new StudyStash.Core.PhoneDrive.PhoneLink(home, () => ($"http://127.0.0.1:{cfg.WebPort}", cfg.PoolPassword),
                log: Console.WriteLine, folder: driveFolder);
            var app = LibraryWeb.Build(builder, cfg, store, pipeline, new LibraryWebOptions
            {
                Phone = phone, Background = background,
                // The background library never installs one itself: an update stops it first, which would cut it short. The
                // app installs updates, and starts it again on the new version.
                Apply = background ? null : (rel, h) => Updates.ApplyAsync(rel, h, UpdateHost.ThisComputer()), Claude = access, Reach = ClaudeReach.ThisComputer(), WebCheck = ReachCheck.ThisComputer(),
                AskChat = ai.Ask(() => cfg), Ai = ai, Diagrams = diagrams, Canvas = canvas, Scout = scout, Files = fileIndex,
                Inbox = new Inbox(cfg.PoolDir, () => cfg.ClassNames(), c => store.ClassDir(c), ai, new History(cfg.PoolDir)),
                StartAtLogin = LoginItems?.Invoke(home), Tries = tries, VoicePack = VoicePack?.Invoke(home),
            });
            await app.StartAsync(stop.Token);
            phone.Start();
            // Claude's door: MCP and its sign-in, on this computer only; Tailscale Serve or Funnel passes it on when that's on.
            var claudeBuilder = WebApplication.CreateSlimBuilder();
            claudeBuilder.Logging.ClearProviders();
            claudeBuilder.WebHost.ConfigureKestrel(k => ClaudeWeb.ListenHere(k, ClaudeWeb.PortFor(cfg)));
            var claude = ClaudeWeb.Build(claudeBuilder, cfg, new LibraryReader(cfg, store), access, canvas, fileIndex, tries);
            try
            {
                await claude.StartAsync(stop.Token);
            }
            catch (IOException e)
            {
                Console.WriteLine($"Claude's port {ClaudeWeb.PortFor(cfg)} is taken ({e.Message}); Claude can't connect until it's free.");
            }
            // Under launchd or systemd, a new version is installed and this copy stops: the service manager starts the new one.
            if (updates) updating = Updates.StartAutoUpdate(home, () => Configs.Load(home).AutoUpdate, _ => stop.Cancel(), Console.WriteLine, stop.Token);
            await Until(stop.Token);
            // Before the library stops, so nothing the phone asked is cut off by it.
            phone.Stop();
            await app.StopAsync(CancellationToken.None);
            await claude.StopAsync(CancellationToken.None);
            await Task.WhenAll(working, designing, updating, indexing, signedIn);
            return 0;
        }

        // The AIs' sign-ins, looked at now and then so the student hears one ran out before a lecture goes without notes:
        // every half hour, or every ten minutes while one is out, to notice it's back.
        static async Task KeepSignInsChecked(AiJobs ai, Func<bool> on, CancellationToken stop)
        {
            var wait = TimeSpan.FromMinutes(1); // the library starts first
            while (true)
            {
                try
                {
                    await Task.Delay(wait, stop);
                    if (on()) await ai.CheckSignInsAsync(stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e)
                {
                    Console.WriteLine($"[ai] couldn't check the sign-ins: {e.Message}");
                }
                wait = TimeSpan.FromMinutes(ai.SignedOutNow() is null ? 30 : 10);
            }
        }

        // --- the library in the background -------------------------------------------------------------------------------

        // `helper`: what the computer runs at login so the phone is answered with the app closed (BackgroundLibrary).
        // Under launchd or systemd it's the library itself, in this process; with --keep-alive (Windows' Run key, and
        // Linux's autostart where there's no user systemd) it keeps a library of its own going instead, as a child that
        // stops when this ends. `helper remove` takes the registration away (uninstall.sh, the self-test).
        async Task<int> Helper()
        {
            string? action = words.ElementAtOrDefault(1);
            if (action == "remove")
            {
                BackgroundLibrary.ThisComputer().Unregister(home);
                return Print("Removed.");
            }
            if (action == "status") return Print(BackgroundLibrary.ThisComputer().IsRegistered(home) ? "registered" : "not registered");
            if (action is not null) return Print("usage: studystash [--home DIR] helper [--keep-alive] | helper remove | helper status", 2);
            if (Flag("--keep-alive")) return await KeepLibraryAlive();
            if (!tied)
            {
                // Nobody reads what it prints: it goes to the library's log, as the app's own library's does.
                var log = LogWriter(Path.Combine(home, "logs", "library.log"));
                Console.SetOut(log);
                Console.SetError(log);
                BackgroundLibrary.WritePids(home, Environment.ProcessId);
            }
            Console.WriteLine($"[background] Syft Notes {Engine.Version} answers the phone with the app closed (process {Environment.ProcessId})");
            try
            {
                // An update's hand-off: the library before this one may hold the port a few seconds more (a Mac's launchd
                // starts this one the moment the new app is in place). Still taken after that, another copy answers: this
                // one steps aside, and the computer tries it again later (launchd after its ThrottleInterval, whatever
                // the exit code; systemd's Restart=on-failure only after a non-zero one, so it's 1).
                var cfg = Configs.Load(home);
                if (File.Exists(cfg.ConfigPath) && !await HostInfo.WaitPortFreeAsync(cfg.WebPort, TimeSpan.FromSeconds(15), stop.Token))
                    return Print($"[background] port {cfg.WebPort} is still in use: another copy is answering; this one steps aside", 1);
                return await Library(updates: false, background: true);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception e)
            {
                // Nothing else would say why: under launchd the runtime's own crash report goes nowhere.
                Console.WriteLine($"[background] stopped by an error: {CrashLine(e)}");
                return 1;
            }
        }

        // The library as a child that's started again whenever it stops (a growing pause if it keeps failing as it
        // starts), its output in the library's log. Asked to stop, its input ends and it stops cleanly; ended outright
        // (Task Manager, an uninstall), its input ends all the same.
        async Task<int> KeepLibraryAlive()
        {
            // One at a time: login and the app may both start one (the app finding it not yet up); the second goes.
            FileStream claim;
            try
            {
                claim = new FileStream(Path.Combine(home, "background.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return 0;
            }
            using var _claim = claim;
            string logPath = Path.Combine(home, "logs", "library.log");
            int[] pauses = [2, 5, 15, 60];
            int quick = 0;
            while (!stop.IsCancellationRequested)
            {
                using var log = LogWriter(logPath);
                var command = Autostart.EngineCommand();
                var psi = new System.Diagnostics.ProcessStartInfo(command[0])
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = home,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                };
                foreach (string a in command.Skip(1).Concat(["--home", home, "helper"])) psi.ArgumentList.Add(a);
                if (Option("--drive-folder") is { Length: > 0 } df)
                {
                    // The self-test's stand-in for Google Drive.
                    psi.ArgumentList.Add("--drive-folder");
                    psi.ArgumentList.Add(Path.GetFullPath(df));
                }
                psi.Environment[StopWhenInputEndsEnv] = "1";
                var began = System.Diagnostics.Stopwatch.StartNew();
                System.Diagnostics.Process? p;
                try
                {
                    p = System.Diagnostics.Process.Start(psi);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
                {
                    log.WriteLine($"[background] couldn't start the library: {e.Message}");
                    p = null;
                }
                if (p is not null)
                {
                    using var _ = p;
                    var gate = new Lock();
                    p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (gate) log.WriteLine(e.Data); };
                    p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (gate) log.WriteLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    BackgroundLibrary.WritePids(home, Environment.ProcessId, p.Id);
                    try
                    {
                        // Its own end, not its output's: something it started (git's background helpers) can hold the
                        // output open after it has gone, and the library was never started again (Windows).
                        await Machine.ExitedAsync(p, stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        try
                        {
                            p.StandardInput.Close();
                        }
                        catch (Exception e) when (e is IOException or InvalidOperationException)
                        {
                        }
                        if (!p.WaitForExit(TimeSpan.FromSeconds(10))) p.Kill(entireProcessTree: true);
                        break;
                    }
                    quick = began.Elapsed > TimeSpan.FromMinutes(1) ? 0 : quick + 1;
                    lock (gate) log.WriteLine($"[background] the library stopped (exit {p.ExitCode})");
                }
                else
                {
                    quick++;
                }
                int pause = pauses[Math.Min(Math.Max(quick - 1, 0), pauses.Length - 1)];
                log.WriteLine($"[background] starting it again in {pause} s");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(pause), stop.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            return 0;
        }

        // A log file to append to, started over (keeping one old copy) past 5 MB when it's opened; others may write it too.
        static StreamWriter LogWriter(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                if (new FileInfo(path) is { Exists: true, Length: > Autostart.LogLimit }) File.Move(path, path + ".1", overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        }

        // --- Claude -------------------------------------------------------------------------------------------------------

        // The MCP server over stdin/stdout, for Claude Code and Claude Desktop on this computer. A laptop reads its library
        // with the password it already has; the library's own computer reads itself. Each call re-checks AI tool
        // access (cached briefly, so the off switch and the reading toggles take effect without reconnecting).
        async Task<int> Mcp()
        {
            var (url, key) = McpTarget(home);
            if (url is null) return Print("Syft Notes isn't set up on this computer yet: open the Syft Notes app first.", 1);
            // Which AI app started this (Settings writes `--client ID` into each app's setup): Settings shows it connected.
            McpClients.Started(home, Option(McpClients.Option));
            var ai = new AiRemote(url, key);
            (bool On, ReadingScopes Reading) cached = (true, new ReadingScopes());
            DateTime cachedAt = DateTime.MinValue;
            async Task<(bool, ReadingScopes)> Access()
            {
                if (DateTime.UtcNow - cachedAt < TimeSpan.FromSeconds(30)) return cached;
                try
                {
                    var info = await ai.AccessAsync(); // null: an older library, without this route — no limits
                    cached = info is null ? (true, new ReadingScopes()) : (info.On, info.Reading);
                }
                catch (LibraryRefusedException) { /* keep the last known answer */ }
                cachedAt = DateTime.UtcNow;
                return cached;
            }
            // Notes it saves are named as that app's ("Written by Claude"); an app Settings didn't connect is named by
            // what it calls itself.
            string? client = Option(McpClients.Option);
            string? writer = client is not null && McpClients.Ids.Contains(client) ? McpClients.Writer(client) : null;
            await ClaudeTools.RunStdioAsync(new RemoteLibrary(url, key), stop.Token, tools => ToolAccess.Guard(tools, Access), writer);
            return 0;
        }

        // Which AI does the work: show it, pick one, or try one.
        async Task<int> AiCommand()
        {
            var settings = AiSettings.Load(home);
            string sub = words.ElementAtOrDefault(1) ?? "";
            if (sub == "use" && words.ElementAtOrDefault(2) is string pick)
            {
                if (AiProviders.All().All(p => p.Id != pick)) return Print($"There's no AI called {pick}: claude, codex, gemini or ollama.", 2);
                string model = Option("--model") ?? "";
                if (Option("--job") is string job)
                {
                    if (!AiSettings.Jobs.Contains(job)) return Print($"There's no kind of work called {job}: {string.Join(", ", AiSettings.Jobs)}.", 2);
                    settings.ByJob[job] = new AiChoice(pick, model);
                }
                else
                {
                    settings.Provider = pick;
                    if (model.Length > 0) settings.Models[pick] = model;
                }
                settings.Save(home);
            }
            else if (sub == "test")
            {
                string id = words.ElementAtOrDefault(2) ?? settings.Provider;
                var (ok, why) = await new AiJobs(home, () => Configs.Load(home).OllamaHost).TestAsync(id, Option("--model") ?? settings.Models.GetValueOrDefault(id, ""));
                return Print(ok ? $"{AiProviders.Get(id).Name} works." : $"{AiProviders.Get(id).Name} didn't answer: {why}", ok ? 0 : 1);
            }
            else if (sub == "ask" && words.Count > 2)
            {
                // As an agent, with the library's tools (Canvas too), reading this folder.
                var jobs = new AiJobs(home, () => Configs.Load(home).OllamaHost);
                bool wrote = false;
                await foreach (var e in jobs.AgentAsync(string.Join(" ", words.Skip(2)), Directory.GetCurrentDirectory(), write: false, job: Option("--job") ?? "agent", ct: stop.Token))
                {
                    if (e.Kind == "text") { Console.Write(e.Text); wrote = true; }
                    else if (e.Kind == "final" && !wrote) Console.Write(e.Text);
                    else if (e.Kind == "tool") Console.Error.WriteLine($"  [{e.Name}] {e.Path}");
                    else if (e.Kind == "error") return Print("\n" + e.Text, 1);
                }
                Console.WriteLine();
                return 0;
            }
            foreach (string job in AiSettings.Jobs)
            {
                var c = settings.For(job);
                Console.WriteLine($"{job,-6} {AiProviders.Get(c.Provider).Name}{(c.Model.Length > 0 ? " (" + c.Model + ")" : "")}");
            }
            foreach (var p in AiProviders.All())
                Console.WriteLine($"  {p.Id,-7} {(p.Available() ? "installed" : "not installed: " + p.Site)}{(settings.Tests.GetValueOrDefault(p.Id) is { Length: > 0 } t ? ", last test: " + t : "")}");
            return 0;
        }

        static async Task Until(CancellationToken token)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
            }
        }

        async Task<int> Setup()
        {
            await SetupWeb.ServeAsync(home, browser: !Flag("--no-browser"), stop: stop.Token);
            return 0;
        }

        // --- both -------------------------------------------------------------------------------------------------------

        async Task<int> Update()
        {
            Release? rel;
            try
            {
                rel = await Updates.LatestAsync();
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                return Print($"Could not check for updates: {e.Message}", 1);
            }
            if (rel is null) return Print("No releases are published yet.", 1);
            if (!Updates.IsNewer(rel) && !Flag("--force")) return Print($"studystash {Engine.Version} is the newest version.");
            Console.WriteLine($"studystash {Engine.Version} → {rel.Tag}  ({rel.Page})");
            if (Flag("--check")) return 0;
            return await Updates.ApplyAsync(rel, home, UpdateHost.ThisComputer()) ? 0 : 1;
        }

        int AutostartCommand()
        {
            string? action = words.ElementAtOrDefault(1), role = Option("--role");
            if (action is not ("install" or "uninstall" or "status") || role != "server")
                return Print("usage: studystash autostart install|uninstall|status --role server", 2);
            if (action == "status") return Print(Autostart.Status(role));
            if (action == "uninstall") return Print(Autostart.Uninstall(role, ServicePlaces.Default, Machine.Run) ? "Removed." : "Nothing to remove.");
            return Print("Installed: " + Autostart.Install(role, home, ServicePlaces.Default, Machine.Run));
        }
    }
}
