namespace StudyStash.Core.Tests;

/// <summary>A library not for school writes notes for meetings and talks: decisions and action items, not study notes.</summary>
public class MeetingNotesTests
{
    static async Task<string> PromptFor(params string[] uses)
    {
        using var dir = new TempDir();
        var cfg = new Config(dir["home"], dir["pool"]) { Uses = [.. uses] };
        var m = new Meeting("m1") { Title = "Weekly sync", Transcript = string.Concat(Enumerable.Repeat("We agreed to ship on Friday. Sam will write the release notes. ", 40)) };
        string asked = "";
        await Summarize.SummarizeTranscriptAsync(m, cfg, chat: (_, _, prompt, _) => { asked = prompt; return Task.FromResult("## Summary\nok"); },
            show: (_, _) => Task.FromResult<int?>(32768));
        return asked;
    }

    [Fact]
    public async Task Work_gets_decisions_and_action_items()
    {
        string p = await PromptFor("work");
        Assert.Contains("## Action items", p);
        Assert.Contains("## Decisions", p);
        Assert.DoesNotContain("## Questions to review", p);
        Assert.Contains("meetings, talks and conversations", p);
    }

    /// <summary>A student's recording in no folder yet may be a lecture or a meeting (its notes are written before it's
    /// sorted): the AI is given both shapes, and told to use the one that fits what was said.</summary>
    [Fact]
    public async Task School_and_not_asked_get_the_notes_that_fit_what_was_said()
    {
        foreach (var p in new[] { await PromptFor(), await PromptFor("student", "work") }) AssertEither(p);
    }

    static void AssertEither(string p)
    {
        Assert.Contains(Summarize.Structure, p);
        Assert.Contains(Summarize.MeetingStructure, p);
        Assert.Contains("First decide, from what is said, which of the two this is.", p);
    }

    static Config School(TempDir dir) => new(dir["home"], dir["pool"])
    {
        PoolPassword = "pw", OllamaEnabled = true, Classes = [new ClassDef("BIO 110"), new ClassDef("Acme", group: "Work")],
    };

    /// <summary>A student's own work folder: its meetings are written up as meetings, though the library is for school.</summary>
    [Fact]
    public async Task A_students_work_folder_gets_meeting_notes_and_their_classes_study_notes()
    {
        using var dir = new TempDir();
        var cfg = School(dir);
        async Task<string> Asked(Meeting m)
        {
            string asked = "";
            m.Transcript = string.Concat(Enumerable.Repeat("We agreed to ship on Friday. Sam will write the release notes. ", 40));
            await Summarize.SummarizeTranscriptAsync(m, cfg, chat: (_, _, prompt, _) => { asked = prompt; return Task.FromResult("## Summary\nok"); },
                show: (_, _) => Task.FromResult<int?>(32768));
            return asked;
        }
        foreach (var m in new[] { new Meeting("a") { Title = "Sync", Folder = "Acme" }, new Meeting("b") { Title = "Sync", FiledIn = "Acme" } })
        {
            string p = await Asked(m);
            Assert.Contains("## Action items", p);
            Assert.DoesNotContain("Lecture: Sync", p);
            Assert.DoesNotContain("## Questions to review", p);
        }
        string typed = await Asked(new Meeting("c") { Title = "Sync", Folder = "Acme", PrivateNotes = "ship friday" });
        Assert.Contains("## Action items", typed);
        Assert.DoesNotContain("## Questions to review", typed);
        Assert.Contains("==exactly as they typed it==", typed);
        // Filed in a class since: where it is now counts, not what it was recorded for.
        foreach (var m in new[] { new Meeting("d") { Folder = "BIO 110" }, new Meeting("e") { Folder = "Acme", FiledIn = "BIO 110" }, new Meeting("f") })
            AssertEither(await Asked(m));
        // Typed notes in a class keep their shape, and end as a meeting's do when it was one.
        string inClass = await Asked(new Meeting("g") { Folder = "BIO 110", PrivateNotes = "ship friday" });
        Assert.Contains(Summarize.AroundTyped, inClass);
        Assert.Contains("## Open questions", inClass);
        Assert.Contains("## Open questions", typed);
    }

    /// <summary>Copied for a free chat, a recording that may be either asks for the notes that fit too, in parts or whole.</summary>
    [Fact]
    public void Copied_for_a_chat_it_asks_for_the_notes_that_fit()
    {
        string brief = Summarize.Brief(new Meeting("m") { Title = "Sync" });
        AssertEither(ChatNotes.Request(brief, "We agreed to ship on Friday.")[0]);
        Assert.DoesNotContain("## Questions to review", ChatNotes.Request(brief, "We agreed to ship on Friday.", forSchool: false)[0]);
    }

    /// <summary>Ask in a work meeting answered about "this lecture": the AI was told every question was about one.</summary>
    [Fact]
    public async Task Ask_calls_a_meeting_a_meeting()
    {
        using var dir = new TempDir();
        var cfg = School(dir);
        using var store = new Store(cfg.DbPath, cfg.PoolDir);
        store.Save(new Meeting("w1") { Title = "Release sync", Date = "2026-12-01" }, new Classification("Acme", 1, "folder"), "## Summary\nThe release ships Friday.", "Claude");
        store.Save(new Meeting("b1") { Title = "Release of hormones", Date = "2026-12-01" }, new Classification("BIO 110", 1, "folder"), "## Summary\nGlands release hormones.", "Claude");
        var reader = new LibraryReader(cfg, store);
        async Task<string> Prompt(string? lecture = null, string? live = null, string? liveClass = null)
        {
            string asked = "";
            await reader.AskAsync("What about the release?", lecture, liveTranscript: live, liveTitle: "This lecture, now", liveClass: liveClass,
                chat: (p, _) => { asked = p; return Task.FromResult("{\"answer\": \"Friday.\", \"sources\": [1]}"); });
            return asked;
        }
        const string said = "[00:01] The release ships on Friday.";
        Assert.Contains("This is a meeting, not a lecture", await Prompt("w1"));
        string now = await Prompt(live: said, liveClass: "Acme");
        Assert.Contains("This is a meeting, not a lecture", now);
        Assert.Contains("This meeting, now", now);
        Assert.DoesNotContain("This lecture", now);
        Assert.DoesNotContain("student's question", now);
        Assert.Contains("This recording, now", await Prompt(live: said));
        string all = await Prompt();
        Assert.Contains("Release sync (meeting, Acme, 2026-12-01)", all);
        Assert.Contains("Release of hormones (lecture, BIO 110, 2026-12-01)", all);
        string lecture = await Prompt("b1");
        Assert.StartsWith("You answer a student's question from their own lecture notes and transcripts", lecture);
        Assert.Contains("This lecture, now", await Prompt(live: said, liveClass: "BIO 110"));
    }
}
