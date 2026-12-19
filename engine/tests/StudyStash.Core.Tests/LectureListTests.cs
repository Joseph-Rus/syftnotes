namespace StudyStash.Core.Tests;

public class LectureListTests
{
    /// <summary>A list of lectures reads only the ones it shows, newest first, in one class and from before a date; a
    /// lecture saved again is found once, by what it says now.</summary>
    [Fact]
    public void Lectures_are_listed_newest_first_a_page_at_a_time()
    {
        using var dir = new TempDir();
        using var store = new Store(dir["state.db"], dir["pool"]);
        void Save(int day, string cls, string said) => store.Save(new Meeting($"l{day}") { Title = $"Day {day}", Date = $"2026-10-{day:00}", Transcript = said },
            new Classification(cls, 1, "folder"), $"## Summary\nDay {day}.", "Claude");
        for (int day = 1; day <= 6; day++) Save(day, day % 2 == 0 ? "BIO 110" : "CHEM 121", "[00:00:01] photosynthesis");
        string[] Ids(List<NoteRow> rows) => [.. rows.Select(r => r.Id)];

        Assert.Equal(["l6", "l5", "l4", "l3", "l2", "l1"], Ids(store.ListNotes()));
        Assert.Equal(["l6", "l5"], Ids(store.ListNotes(limit: 2)));
        Assert.Equal(["l4", "l3"], Ids(store.ListNotes(limit: 2, before: "2026-10-05")));
        Assert.Equal(["l2"], Ids(store.ListNotes("bio 110", 5, "2026-10-04")));
        Assert.Contains("photosynthesis", store.Meeting(store.ListNotes(limit: 1)[0]).Transcript);
        Assert.Equal(6, store.ListNames().Count);
        Assert.Equal("BIO 110", store.ListNames().Single(r => r.Id == "l2").ClassName);

        Save(6, "BIO 110", "[00:00:01] mitochondria");
        Assert.Equal(5, store.SearchPassages("photosynthesis").Count);
        Assert.Equal("l6", Assert.Single(store.SearchPassages("mitochondria")).Note.Id);
    }
}
