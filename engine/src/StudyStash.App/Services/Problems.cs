using StudyStash.Audio;
using StudyStash.Core;

namespace StudyStash.App.Services;

/// <summary>Which problem the app is showing (so a button or command knows what to do about it).</summary>
public enum ProblemKind
{
    DiskFull,
    MicDenied,
    NoMic,
    WhisperFailed,
    DownloadFailed,
    NoModel,
    Downloading,
    LibraryStopped,
    WrongPassword,
    Unreachable,
    NotSetUp,
    AiSignedOut,
}

/// <summary>One thing the student might need to know or do, in plain words: a title, why, and (if there's something
/// to click) a label for it.</summary>
public sealed record AppProblem(ProblemKind Kind, string Title, string Detail, string ActionLabel)
{
    public bool HasAction => ActionLabel.Length > 0;
}

/// <summary>What <see cref="Problems"/> needs to know to decide what's wrong: <see cref="AppHost"/>'s own read-only
/// state, so a test can hand it a fake without driving the recorder, Whisper or a real library to get there.</summary>
public interface IProblemSource
{
    string? RecorderProblem { get; }
    MicAccess MicAccess();
    string? WhisperProblem { get; }
    string? DownloadProblem { get; }
    bool ModelReady { get; }
    DownloadProgress? Downloading { get; }
    AppRole Role { get; }
    LibraryServiceState? LocalLibraryState { get; }
    string? LocalLibraryFailure { get; }
    LibraryState Library { get; }
    /// <summary>The AI the library needs the student to sign in to again ("Claude"), or null.</summary>
    string? AiSignedOut { get; }
    /// <summary>The transcription model this computer uses (its size, for the download).</summary>
    WhisperModel Model { get; }
}

/// <summary>
/// The one place that decides what's wrong right now, in priority order: whichever stops a lecture from being
/// recorded or written down first, then whatever keeps the library from being reached. The dropdown, the recorder,
/// toasts, the library window and Settings all read this instead of re-deriving it themselves.
/// </summary>
public static class Problems
{
    /// <summary>Strips "Whisper couldn't start: " off <see cref="AppHost.WhisperProblem"/> so the detail doesn't repeat
    /// the title.</summary>
    static string WithoutPrefix(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..].Trim() : text;

    /// <summary>The most pressing problem right now, or null when all's well.</summary>
    public static AppProblem? For(IProblemSource host) => All(host).FirstOrDefault();

    /// <summary>Every problem there is right now, most pressing first (a notification is said for each that starts,
    /// and goes when it's over, whatever's ahead of it).</summary>
    public static IEnumerable<AppProblem> All(IProblemSource host)
    {
        string device = Machine.Device;

        if (host.RecorderProblem == RecordingWords.DiskFull)
            yield return new(ProblemKind.DiskFull, "Your disk is full", "Free some space to record.", "");

        var mic = host.MicAccess();
        if (mic is MicAccess.Denied or MicAccess.Restricted)
        {
            var denied = MicTrouble.Denied();
            yield return new(ProblemKind.MicDenied, denied.Title, denied.Detail, denied.ActionLabel);
        }

        if (host.RecorderProblem == RecordingWords.MicStopped)
            yield return new(ProblemKind.NoMic, "No microphone", "Plug one in, or check the sound settings.", "");

        if (host.WhisperProblem is { } whisper)
        {
            string engine = new[] { "Parakeet", "Cactus Whistle" }.FirstOrDefault(e => whisper.StartsWith($"{e} couldn't start: ", StringComparison.Ordinal)) ?? "Whisper";
            // Cactus Whistle comes with the app: downloading again can't help it, and its words say what can.
            yield return new(ProblemKind.WhisperFailed, $"{engine} couldn't start", WithoutPrefix(whisper, $"{engine} couldn't start: "),
                engine == "Cactus Whistle" ? "" : "Download again");
        }

        if (host.DownloadProblem is { } download)
            yield return new(ProblemKind.DownloadFailed, "The download stopped", download, "Try again");

        if (!host.ModelReady && host.Downloading is null)
            yield return new(ProblemKind.NoModel, "Download the transcription model", $"Record works now: lectures are written down once it's here, about {Setup.About(host.Model.Bytes)}.", "Download");

        if (!host.ModelReady && host.Downloading is { } d)
            yield return new(ProblemKind.Downloading, "Downloading the transcription model",
                $"{d.Amount}" + (d.Left() is { } left ? $" · {left}" : ""), "");

        // An older copy of Syft Notes still on the library's port (OlderLibrary) says why, and not "password changed".
        bool olderCopy = host.Role != AppRole.Laptop && host.LocalLibraryState == LibraryServiceState.Elsewhere && host.LocalLibraryFailure is not null;
        if (olderCopy || host.Role != AppRole.Laptop && host.LocalLibraryState is LibraryServiceState.Stopped or LibraryServiceState.Failed or LibraryServiceState.PortTaken)
            yield return new(ProblemKind.LibraryStopped, "Your library isn't running",
                host.LocalLibraryFailure ?? "Start it to keep recording lectures.", "Start it");

        if (host.Library == LibraryState.WrongPassword && !olderCopy)
            yield return new(ProblemKind.WrongPassword, "Library password changed", "Type the new one in Settings to keep sending lectures.", "Settings");

        if (host.Library == LibraryState.Unreachable)
            yield return new(ProblemKind.Unreachable, "Can't reach your library", $"Lectures you record wait on this {device} and go when it's back.", "");

        if (host.Library == LibraryState.NotSetUp)
            yield return new(ProblemKind.NotSetUp, "No library yet", "Connect to your library in Settings.", "Settings");

        if (host.Library == LibraryState.Connected && host.AiSignedOut is { } ai)
            yield return new(ProblemKind.AiSignedOut, $"{ai} is signed out", $"Sign in again so {ai} can write your notes and answer questions.", "Sign in");
    }
}
