using StudyStash.App.Services.Kit;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using StudyStash.App.Controls;
using StudyStash.App.Platform;
using StudyStash.App.Services;
using StudyStash.App.ViewModels;
using StudyStash.App.ViewModels.Kit;
using StudyStash.App.Views;
using StudyStash.App.Windows;
using StudyStash.Audio;
using StudyStash.Core;
using StudyStash.Core.Setup;
using StudyStash.Library;

namespace StudyStash.App;

/// <summary>
/// The running app: the menu bar (or tray) icon and the windows it opens, the shortcuts, and the models the windows
/// show, kept up to date from the <see cref="AppHost"/>.
/// </summary>
public static partial class Shell
{
    static App app = null!;
    static IClassicDesktopStyleApplicationLifetime life = null!;
    /// <summary>The app's container (<see cref="AppServices"/>): what the shell uses, it resolves from here.</summary>
    static ServiceProvider services = null!;
    static AppHost host = null!;
    /// <summary>Makes the ask bars, already connected to Settings and the notifications.</summary>
    static AskFactory asks = null!;
    /// <summary>Makes Connect Canvas, the first run's sync and its add-on step over the one Canvas link.</summary>
    static CanvasModels canvasModels = null!;
    static TrayIcon? tray;
    static bool trayRecording;
    static readonly CancellationTokenSource stop = new();

    static readonly PanelModel panel = new();
    static readonly RecorderModel recorder = new();
    /// <summary>The lecture the student has been told is falling behind (once is enough).</summary>
    static string? behindToldFor;
    static readonly QuickModel quick = new();
    static readonly LibraryModel library = new();
    static SetupModel? setup;
    static MicCheck? micCheck;

    static Floating? panelWindow, recorderWindow, quickWindow;
    static Window? mainWindow, setupWindow, settingsWindow;
    static DispatcherTimer? ticker;
    /// <summary>Quitting has begun: windows close for real, and nothing refreshes.</summary>
    static bool quitting;
    static DateTime lastOops;
    /// <summary>Kept for the app's life: a registration nobody refers to is collected, and stops listening.</summary>
    static PosixSignalRegistration? terminate;
    static int terminations;

    /// <summary>The class Record will use, picked by hand; "" (the default) lets the library sort the lecture by what
    /// was said in it.</summary>
    static string chosenClass = "";
    static string? liveId;
    /// <summary>What's wrong right now (from <see cref="Problems"/>), so the panel's Fix button knows what to do.</summary>
    static AppProblem? currentProblem;
    static LibraryState lastLibraryState = LibraryState.NotSetUp;
    static bool hotkeysOn;
    /// <summary>The library window opened as the app starts plays the splash over itself while the library is first read.</summary>
    static bool splashAtLaunch;
    static SyftSplash? librarySplash;
    static HotkeyResult hotkeys;

    public static AppHost Host => host;

    public static void Start(App application, IClassicDesktopStyleApplicationLifetime desktop)
    {
        app = application;
        life = desktop;
        string home = Program.Home;
        // Built and checked before anything else: a registration that can't be made stops the app here, not later.
        services = AppServices.Build(new AppStart(home, Program.Log));
        // First, so a copy started a moment after this one finds it listening (what it says waits for the UI thread).
        Desktop.Listen(home, OnHandOff, stop.Token);
        Dispatcher.UIThread.UnhandledException += OnUnhandled;
        // What services, view models and the toolkit ask of the app comes as messages: listened for before any is sent.
        Listen(services.GetRequiredService<IMessenger>());
        // Work started and not waited for that fails unexpectedly is said the same way; every window's Window menu and
        // ⌘, (the library, Settings), and the Dock following which are open.
        services.GetRequiredService<ToolkitHooks>().Connect();
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        // The system quitting the app: tidy up and let it go on. The student's own (⌘Q, the app menu's or the Dock's
        // Quit) while a lecture records asks first, as closing the window keeps it recording; logging out, restarting
        // or shutting down is never held up.
        desktop.ShutdownRequested += (_, e) =>
        {
            if (!quitting && host?.Recorder.Current is not null && Desktop.StudentQuits())
            {
                e.Cancel = true;
                QuitAsking();
                return;
            }
            CleanUp();
        };
        // Told to stop (kill, launchd): quit properly, so a lecture being recorded is saved. Told twice, just stop.
        if (!OperatingSystem.IsWindows())
            terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c =>
            {
                if (Interlocked.Increment(ref terminations) > 1) return;
                c.Cancel = true;
                Dispatcher.UIThread.Post(() => Quit());
            });
        // A Mac: opening the app again (Finder, Spotlight, the Dock) while it runs, or a lecture a friend shared opened in
        // Finder.
        if (application.TryGetFeature<IActivatableLifetime>() is { } activatable)
            activatable.Activated += (_, e) =>
            {
                if (e.Kind == ActivationKind.Reopen) OnHandOff("show");
                else if (e is FileActivatedEventArgs opened)
                    foreach (var file in opened.Files)
                        if (file.TryGetLocalPath() is { } path && SyftFile.Is(path)) AddShared(path, "");
            };
        else if (OperatingSystem.IsMacOS())
            Program.Log("[app] this Mac doesn't say when the app is opened again; a second copy still hands off");
        // The library's dropdown names the laptops that reach it.
        RemoteLibrary.Computer = Environment.MachineName;
        host = services.GetRequiredService<AppHost>();
        asks = services.GetRequiredService<AskFactory>();
        canvasModels = services.GetRequiredService<CanvasModels>();
        canvasLink = services.GetRequiredService<CanvasLink>();
        canvasLink.Made += OnCanvasMade;
        Skin.UseTheme(ColourThemes.Find(host.Settings.Theme));
        // Before any window shows, so it never opens in the wrong mode and then flips.
        Skin.UseAppearance(host.Settings.Appearance);
        host.Changed += RequestRefresh;
        host.Heard += (l, _) => ShowLiveSoon(l.Id);
        host.LiveWords += l => ShowLiveSoon(l.Id);
        host.Filed += l => Dispatcher.UIThread.Post(() =>
        {
            var (title, text, action) = NoticeWords.Filed(l.FiledClass, l.FiledTitle, l.Error);
            // Notes that wait for a sign-in: the button goes to where it's done; the lecture's page says the same.
            Toast(title, text, action, Core.Ai.Engines.NeedsSignIn(l.Error) is null ? () => OpenLecture(l.Id) : () => ShowSettings("AI"));
            RequestLibraryReload();
        });
        host.Problem += (title, why) => Dispatcher.UIThread.Post(() =>
        {
            if (title == AppHost.RecordingPaused) SayRecordingPaused(why);
            else Toast(title, why, null, null);
        });
        // Granola has a lecture Syft Notes doesn't: said once, with Transfer.
        host.Granola.Found += found => Dispatcher.UIThread.Post(() => SayGranolaHas(found));
        if (host.PretendMic) Program.Log("[app] recording from a pretend microphone (STUDYSTASH_MIC_FILE)");
        Wire();
        host.Start();
        Run(() => SuggestLighterModelAsync(), "SuggestLighterModel");
        // The program may have moved (Velopack's install, the Mac bundle's new name): what names the old one is put right.
        // An AI app that's open isn't written to: Home asks to close it first (Close Claude), once.
        UiTasks.RunQuietly(async () =>
        {
            if (await Task.Run(() => NewPlace.RunHere(host.Home, host.Settings.StartAtLogin)) is [var open, ..]) AskToCloseForRepair(open);
        }, "put right what names the app's old place");
        AppUpdates.Start(host, stop.Token, SayUpdate, () => TypingNotes || SettingUp, LibraryWindowOpen);
        if (AppUpdates.Current is { } updater)
            updater.FoundChanged += () => Dispatcher.UIThread.Post(() =>
            {
                panel.UpdateIsMove = updater.FoundIsMove;
                panel.UpdateVersion = updater.Found is { } r ? string.Join('.', r.Version) : null;
            });
        MakeTray();
        // A Mac's app menu (About, Settings… ⌘,, and the system's Hide and Quit ⌘Q) while a window is in front.
        Keybindings.Saved = () => host.Settings.Keys;
        if (OperatingSystem.IsMacOS()) AppMenu.Use(app, AppMenu.ShowAbout, SettingsFromAnywhere);
        ApplyShortcutsSetting(force: true);
        ticker = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Tick());
        // The waveforms read the newest levels themselves, more often than the tick, while one is on screen.
        Controls.Waveform.Live = () => host.Recorder.Current is null ? null : host.Recorder.Levels();
        ticker.Start();
        Refresh();
        SayIfUpdated();
        if (!host.Settings.SetupDone) ShowSetup();
        else if (!Program.Background)
        {
            // Not for the self-test, which looks at the window straight away.
            splashAtLaunch = SelfTest.Dir is null;
            ShowLibrary();
        }
        if (host.Settings.SetupDone) AskWhichNotesFolderSoon();
        // Windows: a .syft file opens in the installed app (a Mac's Info.plist says so for it).
        if (OperatingSystem.IsWindows() && InstalledHere)
            UiTasks.RunQuietly(() => Task.Run(() =>
            {
                if (OperatingSystem.IsWindows()) WinFileTypes.Register(Desktop.Program);
            }), "say that .syft files open in Syft Notes");
        // Started by opening a lecture a friend shared (Windows starts the program with its path).
        if (Program.OpenedFile is { } shared)
        {
            if (host.Settings.SetupDone) AddShared(shared, "");
            else sharedAfterSetup.Add(shared);
        }
        if (SelfTest.Dir is not null) SelfTest.Run();
    }

    /// <summary>The windows, for the self-test.</summary>
    public static class Windows
    {
        public static Window? Setup => setupWindow;
        public static Window? Main => mainWindow;
        public static Window? Panel => panelWindow;
        public static Window? Quick => quickWindow;
        public static Window? Recorder => recorderWindow;
        public static Window? Settings => settingsWindow;
        public static Window? CanvasConnect => canvasConnectWindow;
        /// <summary>Setup's own view model, while its window is open: what the self-test drives (steps, connect,
        /// find, add a class) the same way the view's bindings would.</summary>
        public static ViewModels.SetupModel? SetupModel => setup;
        /// <summary>Guided setup's model, while setup's window is open.</summary>
        public static ViewModels.GuidedSetupModel? Guided => guidedSetup;
            /// <summary>The first run's funnel, while its window is open.</summary>
        public static ViewModels.FunnelModel? Funnel => funnel;
        /// <summary>Home's "Ready when class starts", while it shows.</summary>
        public static ViewModels.WelcomeCardModel? WelcomeCard => library.Welcome;
        /// <summary>The look round Home's buttons, while it runs.</summary>
        public static TourModel? Tour => library.Tour;
        public static void TogglePanel() => Shell.TogglePanel();
        public static void ToggleQuick() => Shell.ToggleQuick();
        public static void Record() => ToggleRecording();
        public static void StopRecording() => Shell.StopRecording();
        public static void TogglePause() => Shell.TogglePause();
        public static void ShowRecorder(bool expanded) => Shell.ShowRecorder(expanded);
        public static void ShowLibrary() => Shell.ShowLibrary();
        /// <summary>The frozen setup by hand in place of a first run's one page: how the self-test still proves a laptop
        /// connecting to a library elsewhere (a student reaches that from Settings → Connection).</summary>
        public static void SetupByHand()
        {
            if (setupWindow is { } w && setup is { OneButton: true }) w.Close();
            ShowSetup(byHand: true);
        }
        /// <summary>One step of dragging the recorder, as the pointer would take it: the self-test's check that it
        /// goes right up to a Mac's menu bar and down to Windows' taskbar.</summary>
        public static void DragRecorder(PixelPoint at, PixelPoint pointer)
        {
            if (recorderWindow is not null) MoveRecorder(recorderWindow, at, pointer);
        }
        /// <summary>Record the way the global shortcut would, so the self-test exercises that path too (setup first,
        /// if it isn't done).</summary>
        public static void RecordViaShortcut() => OnShortcut(Shortcut.Record);
        /// <summary>Opens a lecture's notes (or transcript) in the library window, as clicking it would.</summary>
        public static void OpenLecture(string id, bool transcript = false) => Shell.OpenLecture(id, transcript);
        /// <summary>Searches the quick panel, as typing in it would.</summary>
        public static Task Search(string query) => SearchAsync(query);
        public static QuickModel QuickModel => quick;
        public static PanelModel PanelModel => panel;
        public static RecorderModel RecorderModel => recorder;
        /// <summary>The notifications on screen, newest first, and the display they're on.</summary>
        public static ToastShelf Toasts => Shelf();

        /// <summary>Opens the dropdown the way clicking the real icon would (a Mac's status item; Windows' tray
        /// otherwise), and how far its centre landed from the icon's own, in points — the self-test's placement
        /// check ("panel under the icon"). Null off a Mac, or before the icon exists.</summary>
        public static double? OpenPanelViaIcon()
        {
            if (!OperatingSystem.IsMacOS())
            {
                Shell.TogglePanel();
                return null;
            }
            double? iconCentre = MacStatusItem.ButtonFrame() is { } f ? f.X + f.Width / 2 : null;
            MacStatusItem.PerformClick();
            return iconCentre is double x && panelWindow is { } w ? Math.Abs(w.Position.X + w.Bounds.Width / 2 - x) : null;
        }
    }

    static void OnHandOff(string message)
    {
        if (quitting) return;
        Program.Log($"[app] another copy said \"{message}\"");
        // A click on one of Windows' notifications. One this run of the app said: what the click does is that notice's
        // to say (it may open nothing at all). One from before (it sat in Windows' list while the app restarted): the
        // library opens, as it does for any second copy.
        if (NoticeLinks.IsWord(message))
        {
            if (OperatingSystem.IsWindows() && NoticeLinks.Parse(message) is { } click && systemNotices?.Knows(click.Id) == true)
            {
                WinNotifications.Opened(message);
                return;
            }
            message = "show";
        }
        // A lecture a friend shared: before setup is done, it's kept until it is.
        if (Desktop.OpenedFile(message) is { } shared) AddShared(shared, "");
        else if (!host.Settings.SetupDone) ShowSetup();
        else if (message == "record") ToggleRecording();
        // "--show panel" / "--show quick": open the dropdown or the quick panel without the menu bar or the shortcut
        // (to look at them, or when another copy of the app owns the shortcuts).
        else if (message == "panel") TogglePanel();
        else if (message == "quick") ToggleQuick();
        // "--show settings" opens Settings, "--show settings:Library" at one of its pages.
        else if (message == "settings" || message.StartsWith("settings:", StringComparison.Ordinal))
            ShowSettings(message.Length > "settings:".Length ? message["settings:".Length..] : null);
        else if (message.StartsWith("snap:", StringComparison.Ordinal)) MacSnap.Save(message["snap:".Length..]);
        else ShowLibrary();
    }

    /// <summary>Something the app didn't expect, on the UI thread: it's written down and said, and the app carries on.</summary>
    static void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Program.Log($"[error] {e.Exception}");
        e.Handled = true;
        SayOops();
    }

    /// <summary>Something unexpected went wrong (already written in the log): the student is told once, not a toast for
    /// each of a burst, and not while quitting.</summary>
    static void SayOops()
    {
        if (quitting || DateTime.UtcNow - lastOops < TimeSpan.FromSeconds(10)) return;
        lastOops = DateTime.UtcNow;
        try
        {
            // The exception is in the log already; the student gets what happened, not the stack's words.
            Toast("Something went wrong", "Syft Notes carried on. If something looks wrong, quit it and open it again.", null, null);
        }
        catch (Exception again)
        {
            Program.Log($"[error] couldn't say so: {again.Message}");
        }
    }

    /// <summary>Starts <paramref name="work"/> without waiting for it; an unexpected failure is logged with
    /// <paramref name="what"/> and said (<see cref="UiTasks"/>), never lost.</summary>
    static void Run(Func<Task> work, string what) => UiTasks.Run(work, what);

    static void OnShortcut(Shortcut s)
    {
        if (!host.Settings.SetupDone)
        {
            ShowSetup();
            return;
        }
        if (s == Shortcut.Quick) ToggleQuick();
        else ToggleRecording();
    }

    /// <summary>The Shortcuts toggle in Settings applies at once, without restarting: turned off, both let go;
    /// turned back on, they're asked for again (and the app says if either is taken).</summary>
    static void ApplyShortcutsSetting(bool force = false)
    {
        bool wanted = host.Settings.Shortcuts && !shortcutsPaused;
        var quickKeys = Keybindings.Of(KeyAction.Quick);
        var recordKeys = Keybindings.Of(KeyAction.Record);
        string keys = $"{quickKeys} {recordKeys}";
        AppMenu.UseSettingsKeys(Keybindings.Of(KeyAction.Settings));
        if (!force && wanted == hotkeysOn && keys == hotkeysKeys) return;
        if (hotkeysOn) Hotkeys.Unregister();
        hotkeysOn = wanted;
        hotkeysKeys = keys;
        if (wanted)
        {
            hotkeys = Hotkeys.Register(OnShortcut, quickKeys, recordKeys);
            if (!hotkeys.All) Program.Log("[app] a shortcut is taken by another app");
        }
        else
        {
            Hotkeys.Unregister();
            hotkeys = new HotkeyResult(true, true);
        }
    }

    /// <summary>The shortcuts registered last, so a change to them re-registers.</summary>
    static string hotkeysKeys = "";
    /// <summary>Settings is listening for a new shortcut: the system's hold on the current ones is let go meanwhile,
    /// or pressing one would do it rather than reach Settings.</summary>
    static bool shortcutsPaused;

    /// <summary>Settings → Shortcuts listening for keys (true), or done (false).</summary>
    public static void PauseShortcuts(bool paused)
    {
        shortcutsPaused = paused;
        ApplyShortcutsSetting();
    }

    /// <summary>Settings' words about the shortcuts: which one (if any) another app already has.</summary>
    public static string? ShortcutsSay()
    {
        if (!hotkeysOn) return null;
        string quick = Keybindings.Show(KeyAction.Quick);
        string record = Keybindings.Show(KeyAction.Record);
        string icon = OperatingSystem.IsMacOS() ? "menu bar" : "tray";
        if (hotkeys.Unsupported) return $"Your desktop (Wayland) doesn't let apps have shortcuts of their own, so search and record from the {icon}, or give {quick} and {record} to Syft Notes in your desktop's keyboard settings.";
        if (!hotkeys.Quick) return $"{quick} is taken by another app, so search from the {icon}.";
        if (!hotkeys.Record) return $"{record} is taken by another app, so record from the {icon}.";
        return null;
    }

    /// <summary>Quit Syft Notes, with an exit code (the self-test's pass or fail). Only the first call counts.</summary>
    public static void Quit(int code = 0)
    {
        if (quitting) return;
        LeaveAnyway(code);
        CleanUp();
        life.Shutdown(code);
    }

    /// <summary>The student's own Quit while a lecture records asks first, always over the library window; "Keep
    /// recording" leaves it recording. Quit again while it asks opens the library window, where the question is, as the
    /// menu's Open does.</summary>
    static readonly QuitWhileRecording quitWhileRecording = new(() => host.Recorder.Current is not null, AskOverLibraryAsync, ShowLibrary);

    /// <summary>Asks over the library window: it comes to the front first (shown and activated, as the menu's Open does)
    /// and the question waits until the shared Confirm would pick it. Activation lands a moment later, and Settings
    /// can still count as in front meanwhile: asked at once, the question went there. After a second it asks anyway,
    /// over the window in front.</summary>
    static async Task<bool> AskOverLibraryAsync(ConfirmAsk ask)
    {
        ShowLibrary();
        if (mainWindow is { } w && !await Poll.UntilAsync(() => ConfirmLayer.Pick() == ConfirmLayer.For(w), TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1)))
            Program.Log("[app] the library window didn't come to the front for the quit question; asking over the window in front");
        return await library.Confirmer.AskAsync(ask);
    }

    /// <summary>The student's own Quit: asked first while a lecture records (a yes saves it as Stop would: quitting
    /// stops the recorder); at once otherwise.</summary>
    static void QuitAsking() => Run(async () =>
    {
        if (await quitWhileRecording.MayQuitAsync()) Quit();
    }, "Quit");

    /// <summary>How long quitting may take before the app goes regardless.</summary>
    static readonly TimeSpan QuitLimit = TimeSpan.FromSeconds(30);

    /// <summary>Quitting that hangs somewhere doesn't keep the app half-gone: once <see cref="QuitLimit"/> has passed it
    /// ends for good, so an update's waiter opens the new copy (one quit for an update once hung for two hours, the
    /// library and a lecture's notes down all that time).</summary>
    static void LeaveAnyway(int code) => new Thread(() =>
    {
        Thread.Sleep(QuitLimit);
        Program.Log($"[app] still quitting after {QuitLimit.TotalSeconds:0} s (last step: {quitStep}): leaving now");
        Environment.Exit(code);
    }) { IsBackground = true, Name = "quit limit" }.Start();

    /// <summary>The step quitting is on, for the log if it hangs.</summary>
    static volatile string quitStep = "starting";

    /// <summary>One step of quitting, named so a hang says where it was, and timed: a slow one is written down.</summary>
    static void QuitStep(string name, Action step)
    {
        quitStep = name;
        var took = System.Diagnostics.Stopwatch.StartNew();
        step();
        if (took.Elapsed > TimeSpan.FromSeconds(1)) Program.Log($"[app] quitting: {name} took {took.Elapsed.TotalSeconds:0.0} s");
    }

    /// <summary>Everything quitting does before the app goes, once: the recording is saved, Whisper and the sender stop,
    /// the icon goes, and the settings are written.</summary>
    static void CleanUp()
    {
        if (quitting) return;
        quitting = true;
        ticker?.Stop();
        // What's typed in a lecture's notes and not saved is written down: it's back in its editor next time. What's
        // typed in a recording's notes goes with the recording.
        QuitStep("keeping drafts", () => { KeepDrafts(); FlushTyped(); });
        QuitStep("closing notifications", CloseAllToasts);
        QuitStep("stopping Canvas", StopCanvas);
        stop.Cancel();
        QuitStep("stopping the engine", () =>
        {
            try
            {
                // The container owns the host (and the stores it made): this stops them.
                services.Dispose();
            }
            catch (Exception e)
            {
                Program.Log($"[error] stopping: {e}");
            }
        });
        QuitStep("closing the floating windows", Floating.UnpanelAll);
        QuitStep("removing the icon", () =>
        {
            tray?.Dispose();
            tray = null;
            if (OperatingSystem.IsMacOS()) MacStatusItem.Destroy();
        });
        QuitStep("stopping playback", Player.Stop);
        QuitStep("saving settings", () =>
        {
            SaveLibraryPlace();
            host.Save(_ => { });
        });
        Program.Log("[app] quitting");
    }

    // --- the tray ---------------------------------------------------------------------------------------------------

    /// <summary>The icon, as PNG bytes: the pixel s — black on a Mac (a template image the menu bar tints, or, while
    /// recording, in the menu bar's own ink so its red cell stays red), black or white on Windows by theme — with its
    /// top-right cell red while recording.</summary>
    static byte[] TrayImageBytes(bool recording)
    {
        if (OperatingSystem.IsMacOS())
            return TrayMark.Png(36, recording && (trayDark = MacStatusItem.DarkMenuBar()) ? Brushes.White : Brushes.Black, recording);
        IBrush ink = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light ? Brushes.Black : Brushes.White;
        return TrayMark.Png(32, ink, recording);
    }

    /// <summary>The Mac menu bar was dark when the recording icon was last drawn.</summary>
    static bool trayDark;
    /// <summary>This recording's menu bar icon has been written to the log once.</summary>
    static bool trayLogged;

    static WindowIcon TrayImage(bool recording)
    {
        var stream = new MemoryStream(TrayImageBytes(recording));
        return new WindowIcon(stream);
    }

    static void MakeTray()
    {
        if (OperatingSystem.IsMacOS())
        {
            // Avalonia's own TrayIcon never raises Clicked on macOS, so the menu bar icon is a real NSStatusItem.
            MacStatusItem.Create(leftClick: x => TogglePanel(new PixelPoint((int)x, 0)),
                record: host.Settings.Role == AppRole.Library ? null : ToggleRecording, search: ToggleQuick, open: ShowLibrary, settings: SettingsFromAnywhere, quit: QuitAsking);
            MacStatusItem.SetIcon(TrayImageBytes(false));
            // Once the menu bar has laid it out: where it is, and whether the student can see it at all.
            DispatcherTimer.RunOnce(CheckMenuBarIcon, TimeSpan.FromSeconds(2));
            return;
        }
        tray = new TrayIcon { Icon = TrayImage(false), ToolTipText = "Syft Notes", IsVisible = true };
        tray.Clicked += (_, _) => TogglePanel();
        trayRole = host.Settings.Role;
        tray.Menu = TrayMenu(host.Settings.Role);
        TrayIcon.SetIcons(app, new TrayIcons { tray });
        // The tray's ink is black or white depending on the theme; redraw it when that changes.
        app.ActualThemeVariantChanged += (_, _) => tray.Icon = TrayImage(trayRecording);
    }

    /// <summary>The role the tray's menu was made for: setup (or Settings) changing it makes the menu again.</summary>
    static AppRole? trayRole;

    /// <summary>The tray icon's right-click menu (Windows). Record is there on every computer that records: a laptop,
    /// and just this computer; a library-only computer doesn't record.</summary>
    internal static NativeMenu TrayMenu(AppRole role)
    {
        var menu = new NativeMenu();
        void Item(string title, Action act)
        {
            var i = new NativeMenuItem(title);
            i.Click += (_, _) => act();
            menu.Add(i);
        }
        if (role != AppRole.Library) Item("Record", ToggleRecording);
        Item("Search notes and lectures", ToggleQuick);
        Item("Open Syft Notes", ShowLibrary);
        Item("Settings…", SettingsFromAnywhere);
        menu.Add(new NativeMenuItemSeparator());
        Item("Quit Syft Notes", QuitAsking);
        return menu;
    }

    /// <summary>The menu bar had no room to show the S. when it was last checked.</summary>
    static bool iconHidden;

    /// <summary>Writes where the menu bar icon is to the log; one the menu bar hides (full, or behind the camera notch)
    /// is said once, with how to reach the app anyway, when setup's done.</summary>
    static void CheckMenuBarIcon()
    {
        if (quitting || !OperatingSystem.IsMacOS() || MacStatusItem.Check() is not { } p) return;
        Program.Log($"[tray] menu bar icon: {p}");
        bool hidden = !p.Seen;
        if (hidden && !iconHidden && host.Settings.SetupDone) SayWhereTheIconIs();
        iconHidden = hidden;
    }

    /// <summary>The hidden S.'s "Show it": the menu bar puts it just right of the notch (and remembers that), and the
    /// log says where it landed.</summary>
    static void MoveIconIntoView()
    {
        if (!OperatingSystem.IsMacOS()) return;
        MacStatusItem.MoveIntoView();
        Program.Log("[tray] moving the menu bar icon into view");
        DispatcherTimer.RunOnce(CheckMenuBarIcon, TimeSpan.FromSeconds(1.5));
    }

    /// <summary>A notification saying where the S. lives (after setup, and when a full menu bar hides it).</summary>
    static void SayWhereTheIconIs()
    {
        bool mac = OperatingSystem.IsMacOS();
        bool hidden = mac && MacStatusItem.Check() is { Seen: false };
        if (!IconWords.WorthSaying(hidden, panelWindow?.IsVisible == true)) return;
        var (title, text) = IconWords.WhereItIs(mac, hidden, Core.Machine.Linux);
        // Longer than most: it's the one way to find the app when its icon can't be seen.
        Toast(title, text, hidden ? IconWords.ShowIt : null, hidden ? MoveIconIntoView : null, hidden ? NoticeTimes.Advice : TimeSpan.FromSeconds(12));
    }

    // --- what the buttons do ---------------------------------------------------------------------------------------

    static void Wire()
    {
        // A sign-in the library runs whose page ends on a code (Gemini's): the box for it, whichever button started it.
        host.AiStatus.WantsCodeChanged += SignInCodeWanted;
        panel.OnRecord = ToggleRecording;
        panel.OnStop = () => StopRecording();
        panel.OnPause = TogglePause;
        panel.OnShowRecorder = () => ShowRecorder(expanded: true);
        panel.OnSearch = () =>
        {
            panelWindow?.Hide();
            ToggleQuick();
        };
        panel.OnOpenApp = () =>
        {
            panelWindow?.Hide();
            ShowLibrary();
        };
        panel.OnSettings = SettingsFromAnywhere;
        panel.OnUpdate = () =>
        {
            panel.UpdateVersion = null;
            Run(() => UpdateNowAsync(), "UpdateNow");
        };
        panel.OnSwitchClass = PickClass;
        panel.OnPickClass = name =>
        {
            panel.ClassesOpen = false;
            chosenClass = name;
            Program.Log($"[panel] class picked: {(name.Length == 0 ? "let the library sort it" : name)}");
            Refresh();
        };
        panel.ComingUp.OnRecord = id =>
        {
            panelWindow?.Hide();
            Run(() => RecordEventAsync(id), "RecordEvent");
        };
        panel.OnFixProblem = FixProblem;
        panel.OnOpenLecture = OpenRecentLecture;

        recorder.OnPause = TogglePause;
        recorder.OnStop = () => StopRecording();
        // The pointer on the pill: its card quotes the last lines heard, so the live words come while it's there.
        recorder.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(RecorderModel.Hovered)) return;
            host.WatchLiveWords(WatchingWords());
            ShowPillCard();
        };
        recorder.OnExpand = expanded =>
        {
            RecorderTakesKeyboard(expanded);
            recorderWindow?.Refit(PlaceRecorder);
            host.WatchLiveWords(WatchingWords());
        };
        recorder.Busy = () => recorderWindow?.Refitting == true;

        quick.OnQuery = q => Run(() => SearchAsync(q), "Search");
        quick.OnAsk = AskQuick;
        quick.OnOpen = OpenQuickRow;
        quick.OnClose = () => quickWindow?.Hide();

        library.OnClass = c =>
        {
            Remember();
            if (c.IsHome)
            {
                // Home from the sidebar is every note again, whatever its filter was on.
                homeUnsorted = false;
                Run(() => ShowHomeAsync(), "ShowHome");
            }
            else if (c.IsDue)
            {
                dueOnly = null;
                Run(() => ShowDuePageAsync(), "ShowDuePage");
            }
            else Run(() => ShowFolderAsync(c.Name), "ShowFolder");
        };
        library.OnStudy = () =>
        {
            Remember();
            Run(() => ShowStudyAsync(), "ShowStudy");
        };
        library.OnMoveToFolder = MoveToFolderAsync;
        library.OnFolder = name =>
        {
            Remember();
            Run(() => ShowFolderAsync(name), "ShowFolder");
        };
        library.OnLeaveNote = LeaveNote;
        library.PickerForNote = () => library.Note is { Live: false } note ? PickerFor(note.Id, note.ClassName) : null;
        library.OnUndoMove = move => MoveNoteAsync(move.Id, move.To, move.From, say: false);
        library.OnOpenRecording = OpenRecording;
        library.ComingUp.OnRecord = id => Run(() => RecordEventAsync(id), "RecordEvent");
        library.ComingUp.OnFile = row => Run(() => FileEventAsync(row), "FileEvent");
        panel.ComingUp.OnFile = row => Run(() => FileEventAsync(row), "FileEvent");
        library.OnGoBack = GoBack;
        library.OnGoForward = GoForward;
        library.SidebarHidden = host.Settings.SidebarHidden;
        library.OnSidebarToggled = hidden => host.Save(s => s.SidebarHidden = hidden);
        library.OnSearch = ToggleQuick;
        library.OnSettings = ShowSettings;
        library.OnAddClass = () => ShowSettings("Classes");
        library.OnDelete = DeleteLectureAsync;
        library.OnUndo = UndoDeleteAsync;
        library.OnExport = () => Run(() => ExportAsync(), "Export");
        library.OnMore = MoreMenu;
        library.OnSupportAnswer = answer => SupportAsk.Answer(host, answer, url => Dialogs.OpenUrl(url), DateTimeOffset.Now);
        // A diagram in a lecture's notes asks about its boxes in the lecture's Ask bar and finds them in its transcript;
        // how to explore one is shown once, ever.
        library.Diagrams = new LectureDiagrams(library, id => File.Exists(host.Lectures.AudioPath(id)), (id, at) => Play(id, at));
        Controls.Rich.DiagramExplorer.HintWasSeen = () => host.Settings.DiagramHintSeen;
        Controls.Rich.DiagramExplorer.RememberHint = () => host.Save(s => s.DiagramHintSeen = true);
    }

    // --- recording ----------------------------------------------------------------------------------------------------

    /// <summary>The class picked for Record, while the library still has it; otherwise "" (the library sorts it).</summary>
    static string RecordClass() => chosenClass.Length > 0 && host.Classes().Any(c => c.Name == chosenClass) ? chosenClass : "";

    static void TogglePause()
    {
        if (host.Recorder.Current is not { } l) return;
        if (l.State == LectureState.Paused) host.Resume();
        else host.Pause();
        Refresh();
    }

    static void StopRecording() => StopRecording(stay: false);

    /// <summary>Stops what's recording. Its page (if the window is on it) becomes the note's own, saying where its
    /// notes are on their way; <paramref name="stay"/> leaves the window where it is (another recording starts next).</summary>
    static void StopRecording(bool stay)
    {
        // What was typed in its notes goes with it.
        FlushTyped();
        bool onPage = library.Note is { Live: true } && pageState.Lecture is not null;
        string? id = host.Recorder.Current?.Id;
        var l = host.StopRecording(out var how);
        chosenClass = "";
        recorderWindow?.Hide();
        UpdateDock();
        // Stopped before there was enough to keep: nothing is saved (or, for a note picked up again, added), and it says so.
        if (NoticeWords.NotKept(how) is var (title, text)) Toast(title, text, null, null);
        else if (l is { State: LectureState.Failed }) Toast(l.Error, "Its sound file is damaged, so it can't be written down.", null, null);
        else if (l is not null && host.Settings.AskNotificationsAtStop && SystemNotifications() is { } system)
        {
            // The first Stop after a first run: the Mac asks for its notifications now, with the app's own card saying
            // why beside its question (it used to ask cold, a second after setup closed).
            host.Save(s => s.AskNotificationsAtStop = false);
            Shelf().Show(new Notice
            {
                Title = "Recording saved",
                Text = NoticeWords.Saved(host.Library, OperatingSystem.IsMacOS(), WillHaveNotes(l), NotesOff) + " " + NoticeWords.AllowToHear,
            });
            system.Ask();
        }
        else if (l is not null) Toast("Recording saved", NoticeWords.Saved(host.Library, OperatingSystem.IsMacOS(), WillHaveNotes(l), NotesOff), null, null);
        if (onPage)
        {
            // The page it was on isn't a place to go back to: it's the note's page now (or, too short to keep, gone).
            library.Note = null;
            library.Ask = null;
            if (l is not null && !stay) Run(() => ShowLectureAsync(l.Id), "ShowLecture");
            else if (!stay) LeaveNote();
        }
        if (id is not null) backPlaces.RemoveAll(p => p.Lecture == id && l is null);
        Refresh();
    }

    /// <summary>A menu in the app's look (Styles.axaml): on a Mac the system draws its soft shadow round the rounded
    /// panel, as it does for its own menus.</summary>
    internal static ContextMenu Menu() => new() { WindowManagerAddShadowHint = OperatingSystem.IsMacOS() };

    /// <summary>The dropdown's class picker, hung under its button: a check on what Record will do now, and a pick
    /// changes Record's label and the line under it at once.</summary>
    static void PickClass()
    {
        // On a Mac the picker opens in the dropdown: a menu hung under the button opened behind the dropdown.
        if (OperatingSystem.IsMacOS())
        {
            if (!panel.ClassesOpen)
            {
                var classes = host.Classes().ToList();
                bool sorted = chosenClass.Length == 0 || classes.All(c => c.Name != chosenClass);
                panel.ClassChoices.Clear();
                panel.ClassChoices.Add(new ClassChoice("", ClassPicker.SortLabel, null, sorted));
                foreach (var c in classes) panel.ClassChoices.Add(new ClassChoice(c.Name, c.Name, Skin.ClassDot(c.Color), c.Name == chosenClass));
            }
            panel.ClassesOpen = !panel.ClassesOpen;
            return;
        }
        var menu = ClassPicker.Build([.. host.Classes().Select(c => (c.Name, c.Color))], chosenClass, name =>
        {
            chosenClass = name;
            Program.Log($"[panel] class picked: {(name.Length == 0 ? "let the library sort it" : name)}");
            Refresh();
            // The dropdown stays up, showing Record's new label and the line under it.
            panelWindow?.Activate();
        });
        if (panelWindow is null) return;
        var dropdown = panelWindow;
        dropdown.HoldOpen = true;
        menu.Closed += (_, _) =>
        {
            dropdown.HoldOpen = false;
            // Closed by a click somewhere else altogether: the dropdown goes too, as it would have.
            DispatcherTimer.RunOnce(() =>
            {
                if (dropdown.IsVisible && !dropdown.IsActive) dropdown.Hide();
            }, TimeSpan.FromMilliseconds(150));
        };
        var button = panelWindow.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Command == panel.SwitchClassCommand && b.IsEffectivelyVisible);
        if (button is null)
        {
            if (panelWindow.Content is Control c) menu.Open(c);
            return;
        }
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        menu.VerticalOffset = 6;
        menu.Open(button);
    }

    /// <summary>The panel's Fix button: what to do depends on which problem is showing right now.</summary>
    static void FixProblem() => FixProblem(currentProblem?.Kind);

    /// <summary>What a problem's button does (the dropdown's Fix, or a problem's notification).</summary>
    static void FixProblem(ProblemKind? kind)
    {
        switch (kind)
        {
            case ProblemKind.MicDenied:
                Dialogs.OpenUrl(host.MicSettingsUrl);
                break;
            case ProblemKind.WhisperFailed:
                Run(() => host.RedownloadModel(), "host.RedownloadModel");
                break;
            case ProblemKind.DownloadFailed or ProblemKind.NoModel:
                Run(() => host.DownloadModelAsync(), "host.DownloadModel");
                break;
            case ProblemKind.LibraryStopped:
                Run(() => host.RefreshLocalLibraryAsync(), "host.RefreshLocalLibrary");
                break;
            case ProblemKind.WrongPassword or ProblemKind.NotSetUp:
                ShowSettings("Connection");
                break;
        }
    }

    /// <summary>A click on one of the dropdown's recent lectures: the live one opens the recorder, a failed one is
    /// tried again, one still on its way just says where it is, and a filed one (or one being written up) opens.</summary>
    static void OpenRecentLecture(LectureItem item)
    {
        panelWindow?.Hide();
        if (item.Id == liveId)
        {
            ShowRecorder(expanded: true);
            return;
        }
        switch (item.State)
        {
            case LectureState.Failed:
                host.Retry(item.Id);
                Toast("Trying again", item.Title, null, null);
                break;
            case LectureState.Transcribing or LectureState.Sending:
                Toast(item.Title, item.Detail, null, null);
                break;
            default:
                OpenLecture(item.Id);
                break;
        }
    }

    /// <summary>A show is waiting on the UI thread: more news before it runs is shown by that one.</summary>
    static int liveShowPending;

    /// <summary>New words for a lecture (the live words, every second or so, or the transcript's own lines): shown once
    /// the UI thread gets to it, however many came meanwhile.</summary>
    static void ShowLiveSoon(string id)
    {
        if (Interlocked.Exchange(ref liveShowPending, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref liveShowPending, 0);
            if (id == liveId) ShowLive();
        });
    }

    /// <summary>
    /// The recorder's transcript: what's been said so far (<see cref="AppHost.LiveLines"/>, the transcript's own lines
    /// and the live words after them), its last 200 lines. Only what changed changes (<see cref="RecorderModel.ShowHeard"/>):
    /// the live words' newest line grows in place, so a selection in it stays.
    /// </summary>
    static void ShowLive()
    {
        // The live words turned off for being too slow in this lecture: the waiting line says when the transcript's lines come.
        recorder.QuickWords = host.LiveWordsNow;
        var lines = host.LiveLines();
        if (lines.Count > 200) lines = lines[^200..];
        recorder.ShowHeard(lines);
        if (lines.Count > 0) panel.LastLine = $"“…{Trim(lines[^1].Text, 90)}”";
    }

    static string Trim(string s, int n) => s.Length <= n ? s : s[..n].TrimEnd() + "…";

    /// <summary>The recorder's chat for a new lecture: asks about what's been said so far, with any engine (the
    /// library's default for questions until another is picked).</summary>
    static AiAskModel LiveAsk()
    {
        string cls = host.Recorder.Current?.ClassName is { Length: > 0 } c && c != Configs.Unsorted ? c : "";
        var ask = asks.Create();
        // What's been said so far: the transcript as far as it has got, and the live words after it.
        ask.Live = host.LiveTranscript;
        ask.LiveTitle = $"{(cls.Length > 0 ? cls : "This lecture")}, now";
        // The scope's "This lecture" is this recording and nothing else in the library; its folder and All notes look
        // further, as they do under a note.
        ask.LectureId = liveId;
        ask.ClassName = cls.Length > 0 ? cls : null;
        // Kept under the recording's own id, the lecture's once it's filed: after Stop it's on the lecture's page.
        ask.Place = new Core.Ai.AskPlace("lecture", liveId, cls.Length > 0 ? cls : null);
        ask.OnSource = s =>
        {
            Play(s.Id ?? liveId, s.At ?? 0);
            // A moment of this recording, with its page in the window: what's been heard so far shows at that line.
            if ((s.Id ?? liveId) == liveId && s.At is double at && library.ShowNotePage && library.Note is { Live: true } page && page.Id == liveId) page.ShowAt(at);
        };
        // A recording in no folder has no folder to ask about.
        if (cls.Length == 0) ask.OnlyScopes("lecture", "all");
        ask.NameScopes(Nouns.For(cls, cls.Length > 0 ? host.GroupOf(cls) : ""), cls.Length > 0 ? ClassNames.Display(cls) : null);
        Run(() => ask.Load(), "ask.Load");
        return ask;
    }

    static async Task Answer(ChatMessage into, Func<RemoteLibrary, Task<JsonObject>> ask)
    {
        if (host.Remote() is not { } lib)
        {
            into.Thinking = false;
            into.Text = "Connect to your library first (Settings → Library).";
            return;
        }
        try
        {
            var r = await ask(lib);
            into.Text = r["answer"]?.GetValue<string>() ?? "";
            foreach (var s in (r["sources"] as JsonArray ?? []).OfType<JsonObject>())
                if (s["at"] is JsonValue v && v.TryGetValue(out double at))
                    into.Sources.Add(new SourceChip { Label = TimedText.Clock(at), At = at, LectureId = s["id"]?.GetValue<string>() });
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or LibraryRefusedException)
        {
            into.Text = e is LibraryRefusedException r ? r.Message : "Your library didn't answer. Is it on?";
        }
        into.Thinking = false;
    }

    // --- the windows -----------------------------------------------------------------------------------------------

    static Control PanelView() => Skin.Current == SkinKind.Mac ? new MacPanel { DataContext = panel } : new WinPanel { DataContext = panel };

    /// <summary>Opens or closes the dropdown. <paramref name="near"/> is where the icon was clicked, when that's
    /// known outright (the Mac status item hands its own icon's position); otherwise the pointer's own position is
    /// asked for (a Windows tray click, or the shortcut).</summary>
    static void TogglePanel(PixelPoint? near = null)
    {
        if (panelWindow?.IsVisible == true)
        {
            panelWindow.Hide();
            return;
        }
        panel.ClassesOpen = false;
        // The click that opens it follows the deactivate that just closed it (one gesture, two events): don't reopen.
        if (panelWindow is not null && DateTime.UtcNow - panelWindow.LastDeactivateHide < Floating.ToggleDebounce) return;
        if (panelWindow is null)
        {
            panelWindow = AppWindows.MakeFloating(new WindowSpec("panel", "Syft Notes", PanelView()) { CloseOnDeactivate = true, KeepClear = true });
            AppMenu.AddSettingsKey(panelWindow, SettingsFromAnywhere);
        }
        Refresh();
        // NSEvent's mouse location is in points, in the same coordinate space Avalonia's screens report: no
        // rescaling (a display's own scale factor doesn't change where its menu bar sits in that shared space).
        var pointer = near ?? Floating.Pointer();
        var (_, scale) = panelWindow.WorkArea(pointer);
        var size = panelWindow.Measured(scale);
        int room = (int)(Floating.ShadowRoom * scale);
        var anchor = pointer ?? new PixelPoint(0, 0);
        panelWindow.Put(OperatingSystem.IsMacOS()
            ? Placement.MacDropdown(anchor, panelWindow.ScreenList(), size, room)
            : Placement.TrayFlyout(anchor, panelWindow.ScreenList(), size, room));
        panelWindow.Show();
        panelWindow.Activate();
        Desktop.Activate();
        host.WatchLiveWords(true);
    }

    /// <summary>The live words can be seen: the recorder is open on screen, or the menu's panel (its last line) is.</summary>
    static bool WatchingWords() => ((recorder.Expanded || recorder.Hovered) && recorderWindow?.IsVisible == true) || panelWindow?.IsVisible == true
        || (mainWindow?.IsVisible == true && library.Note is { Live: true } && library.ShowNotePage);

    /// <summary>Windows and a Mac: the small pill never takes the keyboard from the app you're typing in. On Windows the
    /// shortcut starts a recording from Word or a browser, the pill came up as the window in front, and what was typed
    /// next went to it. On a Mac a window shown activated brings the whole app forward (Avalonia asks macOS to), so the
    /// student who clicked into their slides found the library back in front of them, the pill over it. Opened up, it's
    /// a window you asked for, with a box to ask in.</summary>
    static void RecorderTakesKeyboard(bool expanded)
    {
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && recorderWindow is { } w) w.ShowActivated = expanded;
    }

    static void ShowRecorder(bool expanded)
    {
        recorderWindow ??= MakeRecorderWindow();
        RecorderTakesKeyboard(expanded);
        bool changed = recorder.Expanded != expanded;
        recorder.Expanded = expanded;
        if (recorderWindow.IsVisible)
        {
            // On screen already: a change of size goes through Refit, never a resize in view.
            if (changed) recorderWindow.Refit(PlaceRecorder);
            host.WatchLiveWords(WatchingWords());
            return;
        }
        recorderWindow.SizeToContent = SizeToContent.WidthAndHeight;
        PlaceRecorder();
        recorderWindow.Show();
        Dispatcher.UIThread.Post(PlaceRecorder, DispatcherPriority.Loaded);
        host.WatchLiveWords(WatchingWords());
    }

    /// <summary>The card beside the Mac's pill while the pointer is on it.</summary>
    static Floating? pillCard;

    /// <summary>Shows the pill's card beside it (to its left, or its right where the screen ends) while the pointer is on
    /// the small pill, and hides it otherwise. A window that never takes the keyboard or the clicks.</summary>
    static void ShowPillCard()
    {
        if (!recorder.Hovered || recorder.Expanded || Skin.Current != SkinKind.Mac || recorderWindow?.Panel() is not { } pill)
        {
            pillCard?.Hide();
            return;
        }
        pillCard ??= AppWindows.MakeFloating(new WindowSpec("recorder-card", "Syft Notes recorder card", new PillCard { DataContext = recorder }) { OverFullScreen = true, ShowActivated = false, ClickThrough = true });
        var (area, scale) = pillCard.WorkArea(pill.Center);
        var size = pillCard.Measured(scale);
        int room = (int)(Floating.ShadowRoom * scale), gap = (int)(10 * scale), width = size.Width - 2 * room;
        int x = pill.X - gap - width >= area.X ? pill.X - gap - width : pill.Right + gap;
        pillCard.MoveTo(new PixelPoint(x - room, pill.Y - room), area, scale);
        if (!pillCard.IsVisible) pillCard.Show();
    }

    static Floating MakeRecorderWindow()
    {
        var view = Skin.Current == SkinKind.Mac ? (Control)new MacRecorder { DataContext = recorder } : new WinRecorder { DataContext = recorder };
        var w = AppWindows.MakeFloating(new WindowSpec("recorder", "Syft Notes recorder", view) { KeepClear = true, SteadySize = true, OverFullScreen = true, ClicksOnPanelOnly = true });
        // Gone from the screen: its card goes with it.
        w.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.IsVisibleProperty && !w.IsVisible) recorder.Hovered = false;
        };
        AppMenu.AddSettingsKey(w, SettingsFromAnywhere);
        // Drag it anywhere by its background; where it lands is saved once the drag ends, not on every pixel moved.
        // It moves by hand, not by the system's own window drag, so it can go right up to a Mac's menu bar (see
        // Placement.Dragged). On the small pill a press that never moves is a click, which opens the recorder.
        PixelPoint? grabbed = null;
        PixelPoint grabbedAt = default;
        bool moved = false;
        view.PointerPressed += (_, e) =>
        {
            if (e.Source is TextBox || w.Refitting || !e.GetCurrentPoint(view).Properties.IsLeftButtonPressed || w.Panel() is not { } panel) return;
            // All in screen pixels: the window's clear room goes from one side to the other at the display's edges as
            // it moves, which shifts the pill inside it, so a point on the pill itself wouldn't stay put.
            grabbed = view.PointToScreen(e.GetPosition(view));
            int room = (int)(Floating.ShadowRoom * w.DesktopScaling);
            grabbedAt = new PixelPoint(panel.X - room, panel.Y - room);
            moved = false;
            e.Pointer.Capture(view);
        };
        view.PointerMoved += (_, e) =>
        {
            if (grabbed is not { } from) return;
            var now = view.PointToScreen(e.GetPosition(view));
            var by = now - from;
            if (!moved && Math.Abs(by.X) + Math.Abs(by.Y) < 4 * w.DesktopScaling) return;
            moved = true;
            // The pill follows the pointer, so the pointer stays over the same spot of it.
            MoveRecorder(w, grabbedAt + by, now);
        };
        view.PointerReleased += (_, e) =>
        {
            if (grabbed is null) return;
            grabbed = null;
            e.Pointer.Capture(null);
            if (moved) SaveRecorderPosition();
            else if (!recorder.Expanded) recorder.ToggleCommand.Execute(null);
        };
        w.Closing += (_, e) =>
        {
            if (quitting) return;
            e.Cancel = true;
            w.Hide();
            SaveRecorderPosition();
        };
        // A display is unplugged, or one's plugged back in: put it back where it belongs, or on screen at least.
        w.Screens.Changed += (_, _) => PlaceRecorder();
        return w;
    }

    /// <summary>One step of dragging the recorder: to <paramref name="at"/> (its top left with the whole shadow room),
    /// with the pill kept on the usable part of the display under <paramref name="pointer"/>.</summary>
    static void MoveRecorder(Floating w, PixelPoint at, PixelPoint pointer)
    {
        var screens = w.ScreenList();
        double scale = Placement.Pick(screens, pointer).Scaling;
        w.Put(Placement.Dragged(at, pointer, screens, w.Measured(scale), (int)(Floating.ShadowRoom * scale)));
    }

    /// <summary>Remembers the recorder's top right corner, so it comes back there next time (a drag just ended, or
    /// the window is about to hide or the app to quit).</summary>
    static void SaveRecorderPosition()
    {
        if (recorderWindow is not { IsVisible: true } w || w.Panel() is not { } panel) return;
        var (_, scale) = w.WorkArea(w.Position);
        // Where the window's top right would be with its whole shadow room, however that room lies round it now.
        int room = (int)(Floating.ShadowRoom * scale);
        host.Save(s =>
        {
            s.RecorderX = panel.Right + room;
            s.RecorderY = panel.Y - room;
        });
    }

    /// <summary>The recorder keeps its top right corner where you left it (a corner by default) as it grows and
    /// shrinks, on whichever display it was on — or the default corner, if that display is gone.</summary>
    static void PlaceRecorder()
    {
        if (recorderWindow is null) return;
        var (_, scale) = recorderWindow.WorkArea(recorderWindow.Position);
        var size = recorderWindow.Measured(scale);
        int room = (int)(Floating.ShadowRoom * scale);
        PixelPoint? saved = host.Settings.RecorderX is double rx && host.Settings.RecorderY is double ry ? new PixelPoint((int)rx, (int)ry) : null;
        recorderWindow.Put(Placement.KeepOnScreen(saved, recorderWindow.ScreenList(), size, OperatingSystem.IsMacOS(), room));
    }

    static void ToggleQuick()
    {
        if (quickWindow?.IsVisible == true)
        {
            quickWindow.Hide();
            return;
        }
        if (quickWindow is not null && DateTime.UtcNow - quickWindow.LastDeactivateHide < Floating.ToggleDebounce) return;
        var view = quickWindow?.Content;
        if (quickWindow is null)
        {
            view = Skin.Current == SkinKind.Mac ? new MacQuick { DataContext = quick } : new WinQuick { DataContext = quick };
            quickWindow = AppWindows.MakeFloating(new WindowSpec("quick", "Syft Notes search", (Control)view!) { CloseOnDeactivate = true, KeepClear = true });
            AppMenu.AddSettingsKey(quickWindow, SettingsFromAnywhere);
        }
        quick.Answering = false;
        quick.Query = "";
        Run(() => SearchAsync(""), "Search");
        var pointer = Floating.Pointer();
        var (area, scale) = quickWindow.WorkArea(pointer);
        quick.FitTo(area.Height / scale, Floating.ShadowRoom);
        var size = quickWindow.Measured(scale);
        int room = (int)(Floating.ShadowRoom * scale);
        quickWindow.Put(Placement.QuickPanel(pointer, quickWindow.ScreenList(), size, room));
        quickWindow.Show();
        quickWindow.Activate();
        Desktop.Activate();
        if (view is MacQuick mq) mq.FocusQuery();
        else if (view is WinQuick wq) wq.FocusQuery();
    }

    static Window MainWindow()
    {
        if (mainWindow is not null) return mainWindow;
        Control view = Skin.Current == SkinKind.Mac ? new MacLibrary { DataContext = library } : new WinLibrary { DataContext = library };
        // Where it was left, at the size it was left; the first time, centred at 1280 × 800.
        var w = AppWindows.Make(new WindowSpec("library", "Syft Notes", view) { Kind = WindowKind.Main, Size = WindowSize.Placed, MinSize = new Size(600, 560) });
        if (!PutWhereLeft(w)) AppWindows.Centre(w, new Size(1280, 800));
        if (splashAtLaunch) Splash(w);
        AddLibraryKeys(w);
        // The menu bar, read back once, so the log shows the app menu really has Settings… ⌘, and Quit ⌘Q.
        if (OperatingSystem.IsMacOS())
        {
            bool described = false;
            w.Activated += (_, _) =>
            {
                if (described) return;
                described = true;
                DispatcherTimer.RunOnce(() => Program.Log($"[menu] {AppMenu.Describe()}"), TimeSpan.FromMilliseconds(500));
            };
        }
        // The small recorder floats only while this window isn't the one in front. Avalonia says Activated before the
        // window counts as active (IsActive is set just after), so on a Mac the look waits until it is: made at once,
        // it found the library behind, and the pill stayed over the library the student had just clicked back into.
        w.Activated += (_, _) =>
        {
            if (OperatingSystem.IsMacOS()) Dispatcher.UIThread.Post(ShowRecorderIfAway);
            else ShowRecorderIfAway();
        };
        // Back from another app (the Claude app, a chat in the browser): the note on the page is read again, so notes
        // written for it meanwhile show. (Read the same, the page stays as it is.)
        w.Activated += (_, _) =>
        {
            if (library.ShowNotePage && library.Note is { Live: false, Local: false, Planned: false } && library.Notes is not { Editing: true }) RequestLibraryReload();
        };
        w.Deactivated += (_, _) => ShowRecorderIfAway();
        w.Closing += (_, e) =>
        {
            library.WalkAwayFromSupport();
            if (quitting) return;
            SaveLibraryPlace();
            e.Cancel = true;
            w.Hide();
            UpdateDock();
        };
        return mainWindow = w;
    }

    /// <summary>The library window is on screen right now (not hidden to the tray, not minimized): an update's restart
    /// brings it back. Asked from the updater's thread, so it's read on the UI thread's, for 2 seconds at most: a UI
    /// thread that doesn't answer in time counts as no window (the app comes back quietly) rather than holding the
    /// update's hand-off.</summary>
    static bool LibraryWindowOpen()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() => answer.TrySetResult(mainWindow is { IsVisible: true } w && w.WindowState != WindowState.Minimized));
        return answer.Task.Wait(TimeSpan.FromSeconds(2)) && answer.Task.Result;
    }

    /// <summary>The library window opens where it was left, at the size it was left (or zoomed), if that spot is
    /// still on a display (true); otherwise it's for the caller to centre it.</summary>
    static bool PutWhereLeft(Window w)
    {
        if (host.Settings.LibraryWindow is not { } place) return false;
        var screens = w.Screens.All.Select(s => new ScreenGeometry(s.Bounds, s.WorkingArea, s.Scaling, s.IsPrimary)).ToList();
        var at = new PixelPoint(place.X, place.Y);
        double scale = Placement.Pick(screens, at).Scaling;
        var size = new PixelSize((int)(Math.Max(place.Width, w.MinWidth) * scale), (int)(Math.Max(place.Height, w.MinHeight) * scale));
        if (Placement.Restore(at, size, screens, out var fitted) is not { } spot) return false;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Position = spot;
        w.Width = fitted.Width / scale;
        w.Height = fitted.Height / scale;
        if (place.Zoomed) w.Opened += (_, _) => w.WindowState = WindowState.Maximized;
        return true;
    }

    /// <summary>Remembers where the library window is and its size, so it opens there next time (it's being hidden,
    /// or the app is quitting). Zoomed, it keeps the size it had before, and full screen isn't remembered.</summary>
    static void SaveLibraryPlace()
    {
        if (mainWindow is not { IsVisible: true } w || w.WindowState is WindowState.FullScreen or WindowState.Minimized) return;
        bool zoomed = w.WindowState == WindowState.Maximized;
        var place = zoomed && host.Settings.LibraryWindow is { } before
            ? before with { Zoomed = true }
            : new WindowPlace(w.Position.X, w.Position.Y, w.ClientSize.Width, w.ClientSize.Height, zoomed);
        host.Save(s => s.LibraryWindow = place);
    }

    public static void ShowLibrary()
    {
        if (!host.Settings.SetupDone)
        {
            ShowSetup();
            return;
        }
        // Lectures a friend shared, opened before setup was done (setup ends here).
        string[] opened = [.. sharedAfterSetup];
        sharedAfterSetup.Clear();
        foreach (string shared in opened) AddShared(shared, "");
        var w = MainWindow();
        library.DrawChrome = false;
        w.Show();
        UpdateDock();
        AppWindows.Raise(w);
        Desktop.Activate();
        // The library in front: the small pill goes now, not only once macOS says the app is active (it may not, when
        // another app was in front), and comes back when the library is left.
        if (recorderWindow?.IsVisible == true && !recorder.Expanded) recorderWindow.Hide();
        Run(async () =>
        {
            try
            {
                await LoadLibraryAsync();
            }
            finally
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (librarySplash is { } splash) splash.IsReady = true;
                });
            }
        }, "LoadLibrary");
    }

    /// <summary>Settings → General's Show me around: the next time the library is read, it goes Home and shows the tour.</summary>
    static bool tourAgain;

    static void ShowTourAgain()
    {
        settingsWindow?.Close();
        tourAgain = true;
        ShowLibrary();
    }

    /// <summary>The look round Home's buttons (<see cref="HomeTour"/>), once the library window has read the library:
    /// the first time it shows Home after a first run or an update that never had it, until it's seen through, and again
    /// when asked. A library that can't be read yet has no Home to point at, so it waits for the load that can.</summary>
    static async Task TourIfDueAsync()
    {
        bool again = tourAgain;
        tourAgain = false;
        if ((!again && host.Settings.TourSeen) || library.Tour is not null || mainWindow?.IsVisible != true) return;
        if (again && library.Overview is not { IsHome: true }) await ShowHomeAsync();
        if (library.Overview is not { IsHome: true }) return;
        var tour = new TourModel(HomeTour.Steps);
        tour.Ended += seen =>
        {
            if (library.Tour == tour) library.Tour = null;
            // Seen through (Done, Skip tour, or a button used): never again by itself. One whose buttons never drew tries
            // again on a later load. Either way, "Ready when class starts" it held back can show now.
            if (seen && !host.Settings.TourSeen) host.Save(s => s.TourSeen = true);
            RequestRefresh();
        };
        library.Tour = tour;
    }

    /// <summary>
    /// The splash over the library window opened at launch: Sort In in a dark window, Sieve Drop in a light one
    /// (Controls/Syft/SyftSplash.cs), played once while the library is read the first time, then faded out and gone; at
    /// least 1.2 s, at most 4, whether the library has answered or not. The page goes on loading underneath. A drag on it
    /// moves the window; on Windows the title bar, with its buttons, stays above it, and a Mac's traffic lights are the
    /// system's, over everything. Opened later (from the menu bar, with the library long read) it has no splash.
    /// </summary>
    static void Splash(Window w)
    {
        splashAtLaunch = false;
        if (w.Content is not Control view) return;
        var splash = new SyftSplash();
        WindowHeader.SetMovesWindow(splash, true);
        if (Skin.Current == SkinKind.Win) splash.Margin = new Thickness(0, 32, 0, 0);
        var layers = new Panel();
        w.Content = layers;
        layers.Children.Add(view);
        layers.Children.Add(splash);
        librarySplash = splash;
        splash.Finished += () =>
        {
            layers.Children.Remove(splash);
            librarySplash = null;
        };
    }

    /// <summary>Settings → General's Run setup again: Settings makes way, and setup opens (guided, straight to the chat
    /// when the AI picked before is still signed in; <paramref name="byHand"/>: setup by hand, on its welcome) with
    /// what's already set up filled in. The computer counts as set up throughout, so closing it part-way changes
    /// nothing.</summary>
    public static void RunSetupAgain(bool byHand = false)
    {
        settingsWindow?.Close();
        ShowSetup(byHand);
    }

    public static void ShowSetup() => ShowSetup(false);

    /// <summary>Setup's window (guided setup, setup by hand or the first run's funnel) is open: its answers are only in
    /// the window, so an update (or the move to Velopack's install) waits for it as it waits for a lecture, instead of
    /// restarting the app to the welcome page. Not "setup unfinished": a student who never finishes it must still get
    /// updates. Asked from the updater's thread: a field, nothing of the window itself.</summary>
    static bool SettingUp => setupWindow is not null;

    /// <summary>
    /// Setup's window: guided setup (pick an AI, install it, sign in, then the chat), or setup by hand when
    /// <paramref name="byHand"/>. Both are over one <see cref="SetupModel"/>, swapped in the same window, so nothing
    /// done in one is lost in the other. The setup tools' door opens with the window and closes with it.
    /// </summary>
    public static void ShowSetup(bool byHand)
    {
        if (setupWindow is { IsVisible: true })
        {
            AppWindows.Raise(setupWindow);
            return;
        }
        // A first run on just this computer: one page, one button. Setup by hand (and guided setup from it) stays for
        // Run setup again, an old library installer, and a laptop already connected to a library elsewhere.
        if (!byHand && Setup.OneButtonFits(host))
        {
            ShowWelcome();
            return;
        }
        library.Support = null; // the ask for a tip never shows during setup
        bool again = host.Settings.SetupDone;
        setup = Setup.Make(host);
        setup.Again = again;
        var model = setup;
        var manualView = Skin.Current == SkinKind.Mac ? (Control)new MacSetup { DataContext = setup, DrawChrome = false } : new WinSetup { DataContext = setup, DrawChrome = false };
        var guided = guidedSetup = MakeGuided(model);
        var guidedView = Skin.Current == SkinKind.Mac ? (Control)new MacGuidedSetup { DataContext = guided, DrawChrome = false } : new WinGuidedSetup { DataContext = guided, DrawChrome = false };
        if (byHand)
        {
            guided.Screen = GuidedScreen.Manual;
            model.GuidedLabel = "Set up with an AI instead";
        }
        var view = byHand ? manualView : guidedView;
        SetupMcpHost? door = null;
        bool closed = false;
        AppWindows.Open(new WindowSpec("setup", byHand ? setup.HeaderTitle : "Set up Syft Notes", view), w =>
        {
            var mic = micCheck = new MicCheck();
            setup.OnFinish = () =>
            {
                Setup.Finish(model, host);
                w.Close();
                ShowLibrary();
                // A Study Stash folder that already has notes (a new laptop through OneDrive or iCloud, a reinstall) shows them.
                AskWhichNotesFolderSoon();
                // The first run ends by saying where the S. lives (or that a full menu bar hides it).
                if (!again) DispatcherTimer.RunOnce(SayWhereTheIconIs, TimeSpan.FromSeconds(1));
            };
            guided.OnFinish = () => model.OnFinish?.Invoke();
            setup.OnEnter = step => EnterSetupStep(model, step);
            setup.OnCopy = text => Run(() => w.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask, "Copy");
            // Setup by hand's link back to the guided setup, named for the AI when it's ready.
            setup.OnGuided = () => guided.BackToChatCommand.Execute(null);
            // The library's setup and the laptop's have their own names: the window's follows the flow.
            setup.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SetupModel.HeaderTitle) && ConfirmLayer.ViewOf(w) == manualView) w.Title = model.HeaderTitle;
            };
            // The AI and Canvas steps are the design's bigger window, and so is the chat (each view sizes itself): the
            // window follows whichever is showing (the one it opens on, from the start).
            var other = byHand ? guidedView : manualView;
            AppWindows.Follow(w, other, () => ConfirmLayer.ViewOf(w) == other, open: false);
            guided.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(GuidedSetupModel.Screen)) return;
                var want = guided.Screen == GuidedScreen.Manual ? manualView : guidedView;
                model.GuidedLabel = guided.AiReady ? $"Set up with {guided.Brand} instead" : "Set up with an AI instead";
                if (ConfirmLayer.ViewOf(w) == want) return;
                ConfirmLayer.SetView(w, want);
                w.Title = want == manualView ? model.HeaderTitle : "Set up Syft Notes";
                AppWindows.FitTo(w, want);
            };
            // The AI engines step saves its choice before moving on; if it can't, it says why and stays.
            var leave = setup.LeaveAsync;
            setup.LeaveAsync = async step =>
            {
                if (step != SetupStep.Ai) return leave is null || await leave(step);
                if (model.Ai is not { } ai) return true;
                if (!await ai.SaveAsync()) return false;
                model.NotesSummary = ai.ChoiceWords;
                return true;
            };
            w.Closed += (_, _) =>
            {
                closed = true;
                setupWindow = null;
                if (setup == model) setup = null;
                if (guidedSetup == guided) guidedSetup = null;
                guided.Dispose();
                if (door is { } doorOpen) Run(() => doorOpen.DisposeAsync().AsTask(), "close the tools door");
                mic.Close();
                if (micCheck == mic) micCheck = null;
                model.Canvas?.Dispose();
            };
            setupWindow = w;
        });
        Run(() => OpenGuidedAsync(), "OpenGuided");

        async Task OpenGuidedAsync()
        {
            try
            {
                var tools = new SetupTools(new GuidedSetup(guided, host) { MakeCanvas = () => SetupCanvasAsync(model) });
                door = await SetupMcpHost.StartAsync(tools);
                if (closed)
                {
                    await door.DisposeAsync();
                    return;
                }
                guided.Door = new SetupDoor(door.Url, door.Token, tools.NewTurn);
                if (!byHand) await guided.OpenAsync();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
            {
                // No door, no chat: guided setup can't run here, and setup by hand always can.
                host.Log($"[setup] guided setup couldn't start: {e.Message}");
                guided.Screen = GuidedScreen.Manual;
            }
        }
    }

    /// <summary>
    /// A first run (<see cref="FunnelModel"/>): the welcome's Get started makes the library here, asks for the
    /// microphone, starts the model's download and picks an AI already signed in here for the notes (FirstRun); then
    /// "Are you a student?", connect your classes (Syft Notes added to the browser, Canvas found by itself), the first
    /// sync, and connect your AI, each in this one window; then it closes on the library's Home. No guided setup chat and
    /// no setup tools' door: there's nothing left to guide.
    /// </summary>
    static void ShowWelcome()
    {
        library.Support = null; // the ask for a tip never shows during setup
        var model = setup = Setup.Make(host, AppRole.Both);
        model.OneButton = true;
        // The self-test finds no AI's CLI at all, so it never reaches an account.
        Func<Core.Ai.AgentCliInfo, AgentFound> find = SelfTest.Dir is not null ? _ => AgentFound.None : cli => AgentInstall.Find(cli);
        model.OnGetStarted = () => FirstRun.AfterLibraryAsync(model, host, Ai(), () => FirstRun.Detect(find, FirstRun.Status), WriteNotesAsync);
        var funnelModel = funnel = new FunnelModel(model, FunnelServices());
        var view = Skin.Current == SkinKind.Mac ? (Control)new MacFunnel { DataContext = funnelModel, DrawChrome = false } : new WinFunnel { DataContext = funnelModel, DrawChrome = false };
        AppWindows.Open(new WindowSpec("setup", "Syft Notes", view), w =>
        {
            funnelModel.OnFinish = end =>
            {
                Setup.Finish(model, host);
                // Home says what's still to do: an AI to connect (Later), classes to add by hand (no Canvas).
                host.Save(s =>
                {
                    s.SetupAi = end.Ai.Length > 0 ? end.Ai : "later";
                    s.AddClassesOnHome = !end.Canvas;
                });
                host.Log($"[setup] done: {(end.Student ? "a student" : "not a student")}, {(end.Canvas ? "classes from Canvas" : "no Canvas")}, "
                    + (end.Ai.Length > 0 ? $"{Core.Ai.Engines.Name(end.Ai)} writes the notes" : "no AI yet (Later)"));
                w.Close();
                ShowLibrary();
                AskWhichNotesFolderSoon();
                // Home's "Ready when class starts", and the classes Canvas brought in, show at once.
                RequestRefresh();
            };
            w.Closed += (_, _) =>
            {
                // Only this window's own: setup by hand may have opened in its place already.
                if (setupWindow == w) setupWindow = null;
                if (setup == model) setup = null;
                if (funnel == funnelModel) funnel = null;
                funnelModel.Dispose();
            };
            setupWindow = w;
        });
    }

    static Core.Canvas.StoreVersions? storeVersions;

    /// <summary>What the browsers' stores serve of the add-on, kept under the app's home for a few hours.</summary>
    static Core.Canvas.StoreVersions StoreVersionsOfApp() =>
        storeVersions ??= new Core.Canvas.StoreVersions(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }, Path.Combine(Program.Home, "store-versions.json"));

    /// <summary>The first run's funnel, while its window is open.</summary>
    static FunnelModel? funnel;

    /// <summary>What the first run reaches: Canvas through the app's one context and watch, guided setup's own screens
    /// for getting an AI ready, and the library's AI choice. Nothing here is real in a self-test (no CLI is found).</summary>
    static FunnelServices FunnelServices() => new()
    {
        // The add-on from the stores finds the library and Canvas by itself (1.8 on): nothing to type. While the student's
        // store (asked when the step opens) serves an older one, or can't be asked, or no browser here gets it from a
        // store, the step asks for the school's address and gives a code.
        AddOnFindsCanvas = () => AddOnModel.FindsCanvasAsync(Canvas(), StoreVersionsOfApp()),
        MakeAddOn = () => host.Remote() is not null && AddOnModel.AnyFromStore(Canvas()) ? canvasModels.AddOn() : null,
        MakeCanvas = () =>
        {
            if (host.Remote() is null) return Task.FromResult<CanvasConnectModel?>(null);
            var watch = CanvasPoll();
            // The first run's own Next and Skip move on.
            var connect = canvasModels.ForSetup(CanvasConnectExits.InFlow);
            // Started, not waited for: finding the courses can take a while, and the sync screen shows it as it goes.
            Run(() => StartConnectAsync(connect, watch), "StartConnect");
            return Task.FromResult<CanvasConnectModel?>(connect);
        },
        MakeSync = canvasModels.Sync,
        MakeReady = () => MakeGuided(SetupModel.For(Skin.Current, AppRole.Both)),
        UseAi = UseAiAsync,
        SetUses = async uses =>
        {
            if (host.Remote() is not { } lib) return;
            try
            {
                await lib.SetUsesAsync(uses);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or LibraryRefusedException)
            {
                host.Log($"[setup] what it's for: {e.Message}");
            }
        },
        AlreadyHere = () => host.Settings.SetupAi is "claude" or "codex" or "gemini" ? host.Settings.SetupAi : "",
        Connect = ConnectSignedInAsync,
        AppToClose = AppToClose,
    };

    /// <summary>An AI the student signed in to here outside the library (setup's own sign-in, or one Get started found):
    /// Settings' own Connect for it, through the one AI store, so Settings → Your AI and every other screen say it's
    /// connected with no second Connect.</summary>
    static Task ConnectSignedInAsync(string id) => ConnectHereAsync(id);

    /// <summary>That Connect; with <paramref name="close"/>, the AI's desktop app closed first and opened again after
    /// (the student pressed Close Claude), saying each step.</summary>
    static async Task<ConnectOutcome> ConnectHereAsync(string id, bool close = false, Action<string>? say = null)
    {
        var connect = new AiConnect(host.AiStatus.Library) { Apps = ClaudeSetup.ThisComputer(host.Home), WaitForSignIn = false, SignedInHere = true };
        var done = await host.AiStatus.ConnectAsync(connect, id, say is null ? null : step => say(step.Words), close: close);
        host.Log($"[setup] {AiConnect.Brand(id)}: " + (!done.Ok ? done.Words : done.SignIn == Core.Ai.SignInPhase.Waiting ? "a sign-in is waiting" : "connected"));
        return done;
    }

    /// <summary>Home's "Close Claude first": an older copy's connection in an AI app that was open at start, put right
    /// once the student presses Close Claude (the app closed, written, opened again).</summary>
    static void AskToCloseForRepair(string appId)
    {
        if (ClaudeSetup.DesktopApp(appId) is not { } app) return;
        var apps = ClaudeSetup.ThisComputer(host.Home);
        library.CloseAsk = new CloseAppAsk(app.Name, say => apps.RepairAsync(appId, say), () =>
        {
            library.CloseAsk = null;
            Program.Log($"[moved] {app.Name}'s connection now starts {Desktop.Program}");
        });
    }

    /// <summary>The AI's desktop app that is open and whose settings Connect has to change ("Claude"), so setup closes
    /// it first; "" for none.</summary>
    static string AppToClose(string id) =>
        ClaudeSetup.ThisComputer(host.Home).OpenToChange(id) is { } app ? ClaudeSetup.DesktopApp(app.Id)!.Value.Name : "";

    /// <summary>Guided setup's model for this window, reaching the app's own installer, hidden sign-in and pages.
    /// The self-test finds no AI's CLI at all, so it never installs one or reaches an account.</summary>
    static GuidedSetupModel MakeGuided(SetupModel model)
    {
        // The ChatGPT and Claude apps on this computer, for the card that lets one read the library (in a self-test this
        // reads and writes nothing real: ClaudeSetup.ThisComputer sees to that).
        var aiApps = ClaudeSetup.ThisComputer(host.Home);
        var services = new GuidedServices
        {
            Home = host.Home,
            Find = SelfTest.Dir is not null ? _ => AgentFound.None : cli => AgentInstall.Find(cli),
            AiApps = aiApps.DesktopStates,
            ConnectAiApp = aiApps.Connect,
            // An AI signed in here (setup's AI step, a lecture's Get study notes): Settings' own Connect for it, with
            // its desktop app closed first when it's open.
            Connect = ConnectSignedInAsync,
            AppToClose = AppToClose,
            CloseAndConnect = (id, say) => ConnectHereAsync(id, close: true, say),
            Downloading = () => host.Downloading?.Fraction,
            Log = host.Log,
        };
        return new GuidedSetupModel(model, services, () => host.Settings, host.Save);
    }

    /// <summary>The browser helper card's Canvas connection, as the Canvas step makes it, started before the card shows.</summary>
    static async Task<CanvasConnectModel?> SetupCanvasAsync(SetupModel model)
    {
        if (host.Remote() is null) return null;
        var watch = CanvasPoll();
        var connect = canvasModels.ForSetup(SetupExits(model), model.ContinueLabel);
        await StartConnectAsync(connect, watch);
        return connect;
    }

    /// <summary>Connect Canvas inside setup: Skip for now and Finish are setup's Skip and Next (Back stays on the step).</summary>
    static CanvasConnectExits SetupExits(SetupModel model) =>
        new(Skip: () => model.SkipCommand.Execute(null), Back: static () => { }, Finish: () => model.NextCommand.Execute(null));

    /// <summary>Guided setup's model, while its window is open.</summary>
    static GuidedSetupModel? guidedSetup;

    /// <summary>The AI and Canvas steps need the library (connected two steps before): their models are made as each
    /// opens, reading the library then.</summary>
    static void EnterSetupStep(SetupModel model, SetupStep step)
    {
        switch (step)
        {
            case SetupStep.Ai:
                // Made afresh when setup changed its mind about which computer this is (the library may have been
                // made again, with another password), so the step reads the library as it is now.
                var aiNow = (model.Role, host.Client().PoolKey);
                if (model.Ai is null || aiMadeFor != aiNow)
                {
                    aiMadeFor = aiNow;
                    model.Ai = new AiSetupModel(Ai())
                    {
                        Lede = model.IsOneComputer
                            ? $"They run on this {model.DeviceWord}, as part of your library. You can change this later in Settings → Your AI."
                            : "This computer is your library, so the AI runs here. You can change this later from any of your computers, in Settings → Your AI.",
                        Windows = Skin.Current == SkinKind.Win,
                        OpenUrl = url => Dialogs.OpenUrl(url),
                        WriteNotes = WriteNotesAsync,
                        NotesOn = NotesOnAsync,
                        ChosenBefore = model.Again,
                        // The answer on guided setup's first screen: "I don't have a paid plan" comes here with the
                        // free AI on this computer picked for the notes when it's here already, Gemini with Gemini
                        // (or its key showing), and Claude or ChatGPT, once guided setup got it ready, with that.
                        Prefer = guidedSetup?.NotesPick ?? (host.Settings.SetupAi is "ollama" or "gemini" ? host.Settings.SetupAi : ""),
                        // Claude, ChatGPT and Gemini can each run on an API key the student pastes on the step; carried
                        // on from a plan other apps can't use, that AI's key box is open.
                        TakesKeys = true,
                        OpenKeyFor = guidedSetup?.NotesKeyFor ?? "",
                        // Claude, ChatGPT and Gemini are got ready by guided setup's own two screens, with buttons
                        // (installed and signed in, hidden), where setup's window has them.
                        SetUpPaid = guidedSetup is { } withButtons ? withButtons.GetReadyForNotesAsync : null,
                    };
                    if (guidedSetup is { } guided)
                        guided.ReadyForNotes = id =>
                        {
                            // Back on this step: the library looks at it afresh, and it's the pick when it works.
                            if (model.Ai?.Engines.FirstOrDefault(r => r.Id == id) is { } row) Run(() => row.CheckAgainCommand.ExecuteAsync(null), "row.CheckAgainCommand.Execute");
                        };
                }
                Run(() => model.Ai.Load(), "model.Ai.Load");
                break;
            case SetupStep.Canvas when model.Canvas is null:
                var watch = CanvasPoll();
                var connect = canvasModels.ForSetup(SetupExits(model), model.ContinueLabel);
                model.Canvas = connect;
                Run(() => StartConnectAsync(connect, watch), "StartConnect");
                break;
        }
    }

    /// <summary>Whether the library writes notes now (setup's "No AI for now" turned that off); null when it can't be
    /// asked, or didn't say.</summary>
    static async Task<bool?> NotesOnAsync()
    {
        if (host.Remote() is not { } lib) return null;
        try
        {
            return (await lib.SettingsAsync(HttpMethod.Get))?["notes"]?["write"] is JsonValue v && v.TryGetValue(out bool on) ? on : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or LibraryRefusedException)
        {
            host.Log($"[setup] couldn't ask whether notes are on: {e.Message}");
            return null;
        }
    }

    /// <summary>Which flow, and which library password, setup's AI step was made for.</summary>
    static (AppRole Role, string Key)? aiMadeFor;

    /// <summary>Setup's "No AI for now" (and picking an engine after it): the library writes notes, and sorts with AI,
    /// or doesn't. True when the library took it.</summary>
    static async Task<bool> WriteNotesAsync(bool on)
    {
        if (host.Remote() is not { } lib) return false;
        try
        {
            return await lib.SettingsAsync(HttpMethod.Post, "", new JsonObject
            {
                ["notes"] = new JsonObject { ["write"] = on, ["sort"] = on },
            }) is not null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or LibraryRefusedException)
        {
            host.Log($"[setup] notes {(on ? "on" : "off")}: {e.Message}");
            return false;
        }
    }

    public static void ShowSettings() => ShowSettings(null);

    /// <summary>The app menu's Settings… (⌘,): see <see cref="SettingsFromAnywhere"/>.</summary>
    public static void SettingsFromMenu()
    {
        if (host is not null) SettingsFromAnywhere();
    }

    /// <summary>Settings from the dropdown's gear, the app menu or ⌘, (Ctrl+,) anywhere: the dropdown and the quick
    /// panel make way for it; before setup's done, setup comes forward instead.</summary>
    /// <summary>An install on a model heavier than this computer keeps up with (large-v3 on a PC with no graphics card
    /// Whisper can use) hears once, a little after starting, that a lighter one would. Nothing switches by itself.</summary>
    static async Task SuggestLighterModelAsync()
    {
        try
        {
            await Poll.AfterAsync(TimeSpan.FromSeconds(5), stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (await host.ModelSuggestionAsync().ConfigureAwait(false) is not { } advice) return;
        Dispatcher.UIThread.Post(() =>
        {
            host.ModelSuggestionMade(advice.Model);
            Program.Log($"[model] suggested {advice.Model.Name} in place of {host.Model.Name}");
            var (title, text) = NoticeWords.LighterModel(advice);
            Toast(title, text, "Settings", () => ShowSettings("Recording"), NoticeTimes.Advice);
        });
    }

    static void SettingsFromAnywhere()
    {
        panelWindow?.Hide();
        quickWindow?.Hide();
        if (!host.Settings.SetupDone) ShowSetup();
        else ShowSettings();
    }

    /// <summary>Settings, open at <paramref name="section"/> when one's given ("AI", "Access", "Canvas"…).</summary>
    public static void ShowSettings(string? section)
    {
        if (settingsWindow is { IsVisible: true })
        {
            if (section is not null && ConfirmLayer.ViewOf(settingsWindow) is { DataContext: SettingsModel open }) open.Section = section;
            AppWindows.Raise(settingsWindow);
            return;
        }
        var model = SettingsModel.Make(host, canvas: Canvas(), watch: CanvasPoll());
        model.Keys.Listening = PauseShortcuts;
        model.Canvas.Status.OnConnect = ShowCanvasConnect;
        model.Canvas.Status.OnShowMeHow = ShowCanvasConnect;
        if (section is not null) model.Section = section;
        SetupMcpHost? door = null;
        bool closed = false;
        // The view's own size (900 × 860 on Windows), smaller on a small screen: its pages scroll inside.
        AppWindows.Open(new WindowSpec("settings", "Syft Notes settings", new SettingsView { DataContext = model, DrawChrome = false }), w =>
        {
            model.Lib.Copy = text => Run(() => w.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask, "Copy");
            // AI tool access's Copy buttons (the web address, a fix link, the setup for another app).
            model.Access.Copy = text => w.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
            model.Lib.ClassesChanged = LibraryClassesChanged;
            model.Canvas.OnClassesChanged = LibraryClassesChanged;
            // Ask your AI's door to the settings tools: opened when it's first asked something, closed with the window.
            model.Assistant.Services.OpenDoor = async () =>
            {
                try
                {
                    var tools = new SettingsTools(model.Driver());
                    var opened = await SetupMcpHost.StartAsync(tools);
                    if (closed)
                    {
                        await opened.DisposeAsync();
                        return null;
                    }
                    door = opened;
                    return new SetupDoor(opened.Url, opened.Token, tools.NewTurn);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or System.Net.Sockets.SocketException)
                {
                    host.Log($"[settings] the helper's tools couldn't start: {e.Message}");
                    return null;
                }
            };
            w.Closed += (_, _) =>
            {
                closed = true;
                if (door is { } doorOpen) Run(() => doorOpen.DisposeAsync().AsTask(), "close the tools door");
                settingsWindow = null;
                model.Dispose();
            };
            settingsWindow = w;
        });
    }

    /// <summary>A Mac shows the app in the Dock (and ⌘Tab) while one of its own windows is open (the library, setup,
    /// Settings, Connect Canvas, Get ready, the browser question: <see cref="AppWindows"/>), and keeps it to the menu bar
    /// otherwise. (Never to the menu bar while one of them is open: macOS hides an app's windows as
    /// it goes, the library's with them, which 0.16.7 did while the pill floated over another app.)</summary>
    static void UpdateDock() => Desktop.ShowInDock(!quitting && AppWindows.AnyInDock);

    // --- keeping it all up to date ------------------------------------------------------------------------------------

    static void Tick()
    {
        SaySettledProblems();
        StartPlansOnTime();
        if (setup is not null && micCheck is not null) Setup.TickMic(setup, host, micCheck);
        var live = host.Recorder.Current;
        if (live is null) return;
        // Said once a lecture, when Whisper clearly can't keep up with it.
        if (behindToldFor != live.Id && host.FallingBehind() is { } behind)
        {
            behindToldFor = live.Id;
            Program.Log($"[whisper] {live.Id}: the transcript is {TimedText.Clock(host.Recorder.Elapsed - live.TranscribedSeconds)} behind with {host.Model.Name}");
            Toast(behind.Title, behind.Text, "Settings", () => ShowSettings("Recording"), NoticeTimes.Advice);
        }
        host.WatchLiveWords(WatchingWords());
        string elapsed = TimedText.Clock(host.Recorder.Elapsed);
        var levels = host.Recorder.Levels();
        panel.Elapsed = recorder.Elapsed = elapsed;
        panel.Levels = recorder.Levels = levels;
        // The menu bar shows the time beside the icon (the tray, on hover); a menu bar that turned dark or light since
        // gets the recording icon in its new ink.
        if (OperatingSystem.IsMacOS())
        {
            MacStatusItem.ShowElapsed(elapsed);
            if (trayRecording && MacStatusItem.DarkMenuBar() != trayDark) MacStatusItem.SetIcon(TrayImageBytes(true), template: false);
            if (trayRecording && !trayLogged)
            {
                trayLogged = true;
                Program.Log($"[tray] recording: the s with its red cell, {(trayDark ? "white on a dark" : "black on a light")} menu bar, \"{MacStatusItem.Title()}\" beside it");
            }
        }
        else if (tray is not null)
        {
            tray.ToolTipText = $"Syft Notes · recording {elapsed}";
        }
    }

    static DateTime lastRefreshAt = DateTime.MinValue;
    static bool refreshDue, refreshRetryQueued;

    /// <summary>The host changed (called from any thread, often several times a second): at most one <see cref="Refresh"/>
    /// runs every 100 ms, on the UI thread, however many times this fires in between.</summary>
    static void RequestRefresh()
    {
        refreshDue = true;
        Dispatcher.UIThread.Post(TryRefresh);
    }

    static void TryRefresh()
    {
        if (quitting || !refreshDue) return;
        var now = DateTime.UtcNow;
        var since = now - lastRefreshAt;
        if (since < TimeSpan.FromMilliseconds(100))
        {
            if (!refreshRetryQueued)
            {
                refreshRetryQueued = true;
                DispatcherTimer.RunOnce(() =>
                {
                    refreshRetryQueued = false;
                    TryRefresh();
                }, TimeSpan.FromMilliseconds(100) - since);
            }
            return;
        }
        refreshDue = false;
        lastRefreshAt = now;
        Refresh();
    }

    static void Refresh()
    {
        if (quitting) return;
        ApplyShortcutsSetting();
        var live = host.Recorder.Current;
        liveId = live?.Id;
        bool recording = live is not null;
        if (recording) library.Support = null; // the ask for a tip never shows while recording
        panel.IsRecording = recording;
        panel.IsPaused = recorder.IsPaused = live?.State == LectureState.Paused;
        if (library.Overview is { CanRecord: true } page) ShowRecording(page);
        // A recording started, stopped, moved on or was filed: Home's or a folder's list shows it where it is now.
        if (LocalNotesStamp() is var drawn && drawn != localNotesDrawn)
        {
            localNotesDrawn = drawn;
            if (library.Overview is { IsDuePage: false } && !library.ShowNotePage) RequestLibraryReload();
        }
        library.Recording = recording ? recorder : null;
        // A recording this computer is still writing down or sending: its page follows where it is on its way (looked
        // at again when something about it changed, and not more than every few seconds).
        if (library.Note is { Local: true } waiting && library.ShowNotePage && DateTime.UtcNow - lastLocalLook > TimeSpan.FromSeconds(3)
            && (host.Lectures.Get(waiting.Id) is not { } mine
                // A planned one changes as it's typed in: it's drawn again only once it starts recording (or goes).
                || (waiting.Planned ? mine.State != LectureState.Planned : LocalStamp(mine) != waiting.Stamp)))
        {
            lastLocalLook = DateTime.UtcNow;
            RequestLibraryReload();
        }
        string cls = recording ? live!.ClassName : RecordClass() is { Length: > 0 } picked ? picked : CalendarClass();
        panel.ClassName = recorder.ClassName = cls;
        int color = host.ColorOf(cls);
        panel.ClassDot = recorder.ClassDot = color >= 0 ? Skin.ClassDot(color) : Brushes.Gray;
        var problems = Problems.All(host).ToList();
        var problem = problems.FirstOrDefault();
        currentProblem = problem;
        SayNewProblems(problems);
        panel.ProblemTitle = problem?.Title;
        panel.ProblemDetail = problem?.Detail;
        panel.ProblemAction = problem is { HasAction: true } p ? p.ActionLabel : null;
        // Record works before the model has arrived (the lecture waits for it), so only a refused microphone stops it.
        panel.CanRecord = recording || host.MicAccess() is not (MicAccess.Denied or MicAccess.Restricted);
        panel.Hint = recording ? null
            : !panel.CanRecord && problem is not null ? problem.Title
            : RecordClass().Length > 0 ? "Picked by you"
            : CalendarHint();
        var (status, good) = host.Status();
        panel.Status = status;
        panel.StatusGood = good;
        // A library-only computer doesn't record: its dropdown says what the library is doing instead.
        panel.LibraryOnly = host.Settings.Role == AppRole.Library;
        if (tray is not null && trayRole != host.Settings.Role)
        {
            trayRole = host.Settings.Role;
            tray.Menu = TrayMenu(host.Settings.Role);
        }
        panel.Library = panel.LibraryOnly
            ? LibraryPanelWords.From(host.Library == LibraryState.Connected || host.LocalLibrary?.State is LibraryServiceState.Running or LibraryServiceState.Elsewhere,
                host.Library == LibraryState.Starting || host.LocalLibrary?.State == LibraryServiceState.Starting,
                Machine.Device, host.Overview, canvasWatch?.State, DateTimeOffset.Now, TimeZoneInfo.Local)
            : null;
        KeepCanvasWatched();
        UpdateComingUp();
        library.Status = LibraryStatus();
        library.StatusGood = host.Library == LibraryState.Connected;
        // The library just came back: the window, if it's open, is loaded again (its classes, and the class showing) so
        // a note written while it was gone shows up without reopening the window.
        if (lastLibraryState != LibraryState.Connected && host.Library == LibraryState.Connected) RequestLibraryReload(whole: true);
        lastLibraryState = host.Library;
        RefreshRecent();
        if (trayRecording != recording)
        {
            trayRecording = recording;
            if (OperatingSystem.IsMacOS())
            {
                MacStatusItem.SetIcon(TrayImageBytes(recording), template: !recording);
                if (!recording)
                {
                    MacStatusItem.ShowElapsed("");
                    trayLogged = false;
                    Program.Log($"[tray] idle: the s mark as a template image, \"{MacStatusItem.Title()}\" beside it");
                }
            }
            else if (tray is not null)
            {
                tray.Icon = TrayImage(recording);
                if (!recording) tray.ToolTipText = "Syft Notes";
            }
        }
        if (OperatingSystem.IsWindows()) UpdateTaskbar(problem);
        if (setup is not null) Setup.Refresh(setup, host);
        ShowWelcomeCard();
    }

    /// <summary>Home's "Ready when class starts" after a first run, kept up to date: the Record keys, where the S. is,
    /// the model's download, the microphone. Gone once put away (Got it, or the first recording), and never for an
    /// update or a library.</summary>
    static void ShowWelcomeCard()
    {
        // A first run that ended with "Later" leaves "Notes need an AI" on Home until an AI writes the notes.
        bool needsAi = host.Settings.SetupAi == "later" && (host.Overview is null || NotesOff);
        // The tour of Home comes first; the card shows once it's finished or skipped.
        if (!(host.Settings.WelcomeCard || needsAi) || !host.Settings.SetupDone || host.Settings.Role == AppRole.Library || !host.Settings.TourSeen || library.Tour is not null)
        {
            if (library.Welcome is not null) library.Welcome = null;
            return;
        }
        bool mac = OperatingSystem.IsMacOS();
        var card = library.Welcome;
        if (card is null)
        {
            card = new WelcomeCardModel(mac)
            {
                OnShowIt = MoveIconIntoView,
                OnRetry = () => Run(() => host.DownloadModelAsync(), "host.DownloadModel"),
                OnMic = () => Dialogs.OpenUrl(host.MicSettingsUrl),
                OnGotIt = PutWelcomeCardAway,
                OnGoogle = () => GetNotesWith("gemini", null),
                OnOtherAi = () => ShowSettings("AI"),
                OnAddClass = () => library.OnAddClass?.Invoke(),
            };
            library.Welcome = card;
        }
        card.Intro = host.Settings.WelcomeCard;
        card.NeedsAi = needsAi;
        card.AddClasses = host.Settings.AddClassesOnHome;
        card.RecordKeys = Keybindings.Show(KeyAction.Record, mac);
        card.IconHidden = mac && MacStatusItem.Check() is { Seen: false };
        card.ShowModel(host.ModelReady, host.Downloading?.Fraction, host.DownloadProblem, Machine.DeviceForLook(mac));
        bool micRefused = host.MicAccess() is MicAccess.Denied or MicAccess.Restricted;
        card.MicLine = !micRefused ? ""
            : mac ? "Syft Notes can't use the microphone yet. Turn it on in System Settings → Privacy & Security → Microphone."
            : "Windows is keeping the microphone from desktop apps. Turn on Settings → Privacy & security → Microphone → Let desktop apps access your microphone.";
        card.MicButton = mac ? "Open System Settings" : "Open microphone settings";
    }

    /// <summary>"Ready when class starts" goes for good (Got it, or the first recording started).</summary>
    static void PutWelcomeCardAway()
    {
        if (host.Settings.WelcomeCard || host.Settings.AddClassesOnHome) host.Save(s => (s.WelcomeCard, s.AddClassesOnHome) = (false, false));
        // "Notes need an AI" stays until an AI writes the notes.
        if (library.Welcome is { NeedsAi: true } card) card.Intro = card.AddClasses = false;
        else library.Welcome = null;
    }

    static int lastTaskbarPercent = -1;

    /// <summary>Windows: every visible regular window's taskbar button shows the model's download, or a lecture
    /// transcribing, or turns red while <paramref name="problem"/> is stopping a lecture being recorded.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void UpdateTaskbar(AppProblem? problem)
    {
        double? fraction = !host.ModelReady && host.Downloading is { } d ? d.Fraction
            : host.Lectures.All().FirstOrDefault(l => l.State == LectureState.Transcribing)?.Progress;
        bool blocked = !panel.CanRecord && problem is not null;
        foreach (var w in new[] { mainWindow, setupWindow, settingsWindow })
            if (w?.IsVisible == true && w.TryGetPlatformHandle()?.Handle is IntPtr hwnd)
                Desktop.TaskbarProgress(hwnd, fraction, blocked);
        int percent = fraction is double f ? (int)(Math.Round(f * 10) * 10) : -1;
        if (percent != lastTaskbarPercent && percent >= 0) Program.Log($"[taskbar] {percent}%");
        lastTaskbarPercent = percent;
    }

    /// <summary>The dropdown's recent lectures: this laptop's (where each is on its way), newest first.</summary>
    static void RefreshRecent()
    {
        // A lecture written down after class is recording: one still waiting for Whisper waits until it stops too.
        bool inClass = host.Recorder.Current is { AfterClass: true };
        var items = host.Lectures.All().Where(l => l.Id != liveId && l.State != LectureState.Planned).Take(4).Select(l =>
        {
            int color = host.ColorOf(l.FiledClass.Length > 0 ? l.FiledClass : l.ClassName);
            return new LectureItem
            {
                Id = l.Id,
                State = l.State,
                Title = l.FiledTitle.Length > 0 ? l.FiledTitle : l.ClassName.Length > 0 ? $"{l.ClassName} lecture" : "Lecture",
                Detail = l.State switch
                {
                    LectureState.Transcribing when inClass => $"Transcribing after this class ({Math.Round(l.Progress * 100)}%)",
                    LectureState.Transcribing => $"Transcribing {Math.Round(l.Progress * 100)}%",
                    LectureState.Sending => host.Library == LibraryState.Connected ? "Sending…" : "Waiting for your library",
                    LectureState.Writing => NotesOff || WillHaveNotes(l) == false ? "Being filed" : "Writing notes…",
                    LectureState.Filed => $"Filed in {(l.FiledClass.Length > 0 ? l.FiledClass : "your library")}",
                    LectureState.Failed => l.Error.Length > 0 ? l.Error : "Something went wrong",
                    _ => "Recording…",
                },
                Progress = l.State == LectureState.Transcribing ? l.Progress : null,
                Busy = l.State == LectureState.Writing,
                Problem = l.State == LectureState.Failed,
                Time = When(l.StartedAt.LocalDateTime),
                Dot = color >= 0 ? Skin.ClassDot(color) : Brushes.Gray,
            };
        }).ToList();
        bool same = items.Count == panel.Recent.Count && items.Zip(panel.Recent).All(p => p.First.Id == p.Second.Id && p.First.Detail == p.Second.Detail
            && p.First.Title == p.Second.Title && p.First.Progress == p.Second.Progress);
        if (same) return;
        panel.Recent.Clear();
        foreach (var i in items) panel.Recent.Add(i);
    }

    /// <summary>"11:40" today, "Mon" this week, "23 Sep" before.</summary>
    public static string When(DateTime t)
    {
        var today = DateTime.Today;
        if (t.Date == today) return t.ToString("H:mm", CultureInfo.InvariantCulture);
        if (t.Date > today.AddDays(-6)) return t.ToString("ddd", CultureInfo.InvariantCulture);
        return t.ToString("d MMM", CultureInfo.InvariantCulture);
    }

    // --- audio ---------------------------------------------------------------------------------------------------------

    /// <summary>Play the recording from a moment, when this laptop still has it; otherwise open the lecture's
    /// transcript there.</summary>
    static void Play(string? lectureId, double at)
    {
        // A note picked up again after its first sound was cleared has sound only from where that left off.
        double from = lectureId is not null && host.Lectures.Get(lectureId) is { } l ? at - l.AudioStart : at;
        if (lectureId is not null && from >= 0 && File.Exists(host.Lectures.AudioPath(lectureId)))
        {
            Player.Play(host.Lectures.AudioPath(lectureId), Math.Max(0, from - 2));
            return;
        }
        if (lectureId is not null) OpenLecture(lectureId, transcript: true);
    }
}
