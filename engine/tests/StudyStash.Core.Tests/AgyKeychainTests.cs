using StudyStash.Core.Ai;

namespace StudyStash.Core.Tests;

/// <summary>Gemini's own keychain (<see cref="AgyKeychain"/>): macOS said "A keychain cannot be found" each time its sign-in was
/// renewed, since the home agy runs in had none.</summary>
public class AgyKeychainTests
{
    sealed class FakeSecurity(string home)
    {
        public List<string> Said { get; } = [];
        public string? Password { get; set; }

        public ProcResult? Run(string at, IReadOnlyList<string> args)
        {
            Assert.Equal(home, at);
            Said.Add(args[0]);
            string path = AgyKeychain.PathIn(home);
            switch (args[0])
            {
                case "create-keychain":
                    Assert.Equal(path, args[^1]);
                    File.WriteAllText(path, "keychain");
                    Password = args[2];
                    break;
                case "unlock-keychain":
                    return new ProcResult(args[2] == Password ? 0 : 51, "");
            }
            return new ProcResult(0, "");
        }
    }

    [Fact]
    public void It_is_made_once_then_only_unlocked_and_made_again_when_its_password_is_lost()
    {
        using var dir = new TempDir();
        string home = dir["gemini"];
        var security = new FakeSecurity(home);
        AgyKeychain.Ready(home, security.Run);
        Assert.Equal(["create-keychain", "set-keychain-settings", "default-keychain"], security.Said);
        Assert.Equal(64, security.Password!.Length);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(AgyKeychain.PasswordPath(home)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(AgyKeychain.PathIn(home))!));
        }

        security.Said.Clear();
        AgyKeychain.Ready(home, security.Run);
        Assert.Equal(["unlock-keychain"], security.Said);

        File.Delete(AgyKeychain.PasswordPath(home));
        security.Said.Clear();
        AgyKeychain.Ready(home, security.Run);
        Assert.Equal(["unlock-keychain", "create-keychain", "set-keychain-settings", "default-keychain"], security.Said);
    }

    /// <summary>A <c>security</c> that doesn't answer loses nothing: the keychain there stays.</summary>
    [Fact]
    public void One_that_cant_be_asked_about_is_left_alone()
    {
        using var dir = new TempDir();
        string home = dir["gemini"];
        AgyKeychain.Ready(home, new FakeSecurity(home).Run);
        AgyKeychain.Ready(home, (_, _) => null);
        Assert.True(File.Exists(AgyKeychain.PathIn(home)));
    }

    /// <summary>The real thing on a Mac, in a folder of the test's own: what agy saves there goes in it, locked and unlocked
    /// between, and the student's own keychains aren't touched.</summary>
    [Fact]
    public void On_a_mac_a_sign_in_is_saved_in_it_and_never_in_the_students()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "a Mac's keychains");
        using var dir = new TempDir();
        string home = dir["gemini"], path = AgyKeychain.PathIn(home);
        ProcResult? Security(string? at, params string[] args) =>
            Machine.Run(AgyKeychain.Security, args, TimeSpan.FromSeconds(20), at is null ? null : new Dictionary<string, string> { ["HOME"] = at });
        string mine = Security(null, "list-keychains")!.Stdout + Security(null, "default-keychain")!.Stdout;
        string account = $"syft-test-{Guid.NewGuid():N}";

        AgyKeychain.Ready(home);
        Assert.Contains("syft-gemini.keychain-db", Security(home, "default-keychain")!.Stdout);
        Assert.Equal(0, Security(home, "lock-keychain", path)!.ExitCode);
        AgyKeychain.Ready(home);
        // As agy saves it: no keychain named, so it goes to the home's default.
        Assert.Equal(0, Security(home, "add-generic-password", "-U", "-s", "gemini", "-a", account, "-w", "made-up")!.ExitCode);
        Assert.Equal("made-up", Security(home, "find-generic-password", "-s", "gemini", "-a", account, "-w")!.Stdout.Trim());

        Assert.NotEqual(0, Security(null, "find-generic-password", "-s", "gemini", "-a", account)!.ExitCode);
        Assert.Equal(mine, Security(null, "list-keychains")!.Stdout + Security(null, "default-keychain")!.Stdout);
    }
}
