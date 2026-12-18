using System.Net.Http.Json;
using System.Text.Json.Nodes;
using StudyStash.Core.Calendar;
using StudyStash.Core.Study;

namespace StudyStash.Core.Tests;

/// <summary>A class that's over is put away in the archive, in a folder of it ("Fall 2026"): nothing new lands in it and
/// nothing is due, but its lectures stay where they were, and Search and Ask still find them.</summary>
public class ArchiveTests
{
    [Fact]
    public async Task An_archived_class_keeps_its_lectures_and_gets_nothing_new()
    {
        using var dir = new TempDir();
        var (cfg, store) = PhoneApiTests.Library(dir);
        using var _s = store;
        cfg.Classes = [new ClassDef("CS 101", ["Intro to Computing"], "Recursion", color: 3), new ClassDef("Acme", group: "Work")];
        Configs.Save(cfg);
        store.Save(new Meeting("l1") { Title = "Recursion", Date = "2026-10-20" }, new Classification("CS 101", 1, "ollama"), "## Summary\nA base case stops recursion.", "Claude");
        string file = store.Get("l1")!.MdPath!;
        await using var site = await PhoneApiTests.Site(cfg, store);
        async Task<JsonObject> Archive(string cls, string? folder)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/api/v2/classes/archive") { Content = JsonContent.Create(new { @class = cls, folder }) };
            r.Headers.Authorization = new("Bearer", "pw");
            var reply = await site.Client.SendAsync(r);
            reply.EnsureSuccessStatusCode();
            return (JsonObject)JsonNode.Parse(await reply.Content.ReadAsStringAsync())!;
        }

        var overview = await Archive("CS 101", "Fall 2026");
        Assert.Equal("Fall 2026", overview["classes"]![0]!["archived"]!.GetValue<string>());
        Assert.Null(overview["classes"]![1]!["archived"]);

        // Kept in config.toml with everything else about it.
        var kept = Configs.Load(cfg.Home).Classes;
        Assert.Equal(("Fall 2026", 3, "Recursion"), (kept[0].Archived, kept[0].Color, kept[0].Description));
        Assert.Null(kept[1].Archived);

        // Nothing new is sorted into it, by its title or the calendar; one recorded for it before it was put away is.
        cfg.OllamaEnabled = false;
        Assert.Equal(Configs.Unsorted, (await Classify.ClassifyAsync(new Meeting("n") { Title = "CS 101 lecture" }, cfg)).ClassName);
        Assert.Equal("CS 101", Classify.ByRules(new Meeting("o") { Folder = "CS 101" }, Classify.Into(new Meeting("o") { Folder = "CS 101" }, cfg))?.ClassName);
        Assert.DoesNotContain(EventClass.Of(cfg), h => h.Name == "CS 101");
        Assert.DoesNotContain(EventClass.From(overview), h => h.Name == "CS 101");

        // Its lecture is where it was, and still found.
        Assert.True(File.Exists(file));
        Assert.Equal("CS 101", store.Get("l1")!.ClassName);
        Assert.Contains("l1", new LibraryReader(cfg, store).Search("recursion").ToJsonString());

        // Its cards rest, and come up when that class is asked for.
        var review = new Review(cfg.Home) { Resting = cfg.IsArchived };
        review.Add([Review.New("l1", "CS 101", "Recursion", "What stops it?", "A base case", null, "", DateTimeOffset.Now.AddDays(-1))]);
        Assert.Empty(review.Due(DateTimeOffset.Now));
        Assert.Single(review.Due(DateTimeOffset.Now, "CS 101"));

        // Archived in no folder is still archived; null brings it back.
        Assert.Equal("", (await Archive("CS 101", ""))["classes"]![0]!["archived"]!.GetValue<string>());
        Assert.Equal("", Configs.Load(cfg.Home).Classes[0].Archived);
        Assert.Null((await Archive("CS 101", null))["classes"]![0]!["archived"]);
        Assert.Contains(EventClass.Of(cfg), h => h.Name == "CS 101");
    }

    /// <summary>Notes written again are sorted again, unless a person filed them: an archived class isn't offered, so its
    /// lecture would have left it.</summary>
    [Fact]
    public async Task Rewriting_an_archived_lectures_notes_leaves_it_in_its_class()
    {
        using var dir = new TempDir();
        var cfg = new Config(dir["home"], dir["pool"]) { OllamaEnabled = true, Classes = [new ClassDef("CS 101", archived: "Fall 2026"), new ClassDef("CS 102")] };
        Directory.CreateDirectory(cfg.Home);
        using var store = new Store(cfg.DbPath, cfg.PoolDir);
        string said = string.Concat(Enumerable.Repeat("A function that calls itself needs a base case. ", 60));
        store.Save(new Meeting("l1") { Title = "Recursion", Date = "2026-10-20", Transcript = said }, new Classification("CS 101", 1, "ollama"), "## Summary\nOld.", "Claude");
        var pipeline = new Pipeline(cfg, store, summarize: (_, _) => Task.FromResult("## Summary\nNew."), log: _ => { });
        await pipeline.ProcessAsync(store.Get("l1")!);
        Assert.Equal("CS 101", store.Get("l1")!.ClassName);
    }
}
