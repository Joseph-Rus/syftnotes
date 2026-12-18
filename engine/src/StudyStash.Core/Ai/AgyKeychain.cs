using System.Security.Cryptography;

namespace StudyStash.Core.Ai;

/// <summary>
/// A keychain of its own for the home Syft Notes runs agy in (<see cref="Antigravity.Home"/>), on a Mac. agy saves its
/// sign-in with macOS's <c>security</c>, which looks for the keychain under HOME; that home had none, so macOS put up
/// "A keychain cannot be found to store "antigravity-unified"" each time Gemini's sign-in was renewed (about hourly, while
/// it wrote notes), and agy fell back to a file after five seconds. Its own, rather than a link to the student's: theirs
/// may hold the sign-in of an agy they use themselves, and Syft Notes keeps to its own home.
/// <para>
/// Tried with the real agy 1.6.1 and a made-up sign-in: one saved in agy's file before is still found once the keychain
/// is there, and one saved in the keychain is used over it. It can't be called <c>login</c>: macOS doesn't take that
/// one's own password. macOS locks it when the student logs out, so it's unlocked before each run, with a password kept
/// beside it that only they can read, as the file agy kept the sign-in in was.
/// </para>
/// </summary>
public static class AgyKeychain
{
    public const string Security = "/usr/bin/security";
    const int WrongPassword = 51;
    static readonly object Gate = new();
    static readonly HashSet<string> chosen = [];

    public static string PathIn(string agyHome) => Path.Combine(agyHome, "Library", "Keychains", "syft-gemini.keychain-db");
    public static string PasswordPath(string agyHome) => Path.Combine(agyHome, "keychain-password");

    /// <summary>The keychain is there, unlocked, and the one <c>security</c> uses in that home. Never throws: without it
    /// agy works as it did, and macOS asks. <paramref name="run"/> runs <c>security</c> with the home as its HOME.</summary>
    public static void Ready(string agyHome, Func<string, IReadOnlyList<string>, ProcResult?>? run = null)
    {
        run ??= (home, args) => Machine.Run(Security, args, TimeSpan.FromSeconds(10), new Dictionary<string, string> { ["HOME"] = home });
        lock (Gate)
        {
            try
            {
                string path = PathIn(agyHome);
                OwnerOnly(Path.GetDirectoryName(path)!);
                Directory.CreateDirectory(Path.Combine(agyHome, "Library", "Preferences")); // where security keeps which one is the default
                string password = Password(agyHome);
                if (!File.Exists(path)) Make();
                // Its password isn't the one kept (the file was lost, say): it can't be opened again, so a new one.
                else if (run(agyHome, ["unlock-keychain", "-p", password, path]) is { ExitCode: WrongPassword })
                {
                    File.Delete(path);
                    Make();
                }
                if (!chosen.Contains(agyHome) && run(agyHome, ["default-keychain", "-s", path]) is { ExitCode: 0 }) chosen.Add(agyHome);

                void Make()
                {
                    // Made unlocked. The app and its library may both get here: the second finds it made.
                    run(agyHome, ["create-keychain", "-p", password, path]);
                    run(agyHome, ["set-keychain-settings", path]); // never locks by itself (it would after five minutes)
                    chosen.Remove(agyHome);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The folder can't be written: nothing to do about it here.
            }
        }
    }

    static void OwnerOnly(string dir)
    {
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The password kept for it, made the first time. Moved into place whole, and never over one already there, so
    /// the app and the library starting together keep to one.</summary>
    static string Password(string agyHome)
    {
        string path = PasswordPath(agyHome);
        if (!File.Exists(path))
        {
            string fresh = $"{path}.{Guid.NewGuid():N}";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(fresh, options)) writer.Write(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            try
            {
                File.Move(fresh, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                File.Delete(fresh);
            }
        }
        return File.ReadAllText(path).Trim();
    }
}
