using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudyStash.Core;

/// <summary>One lecture, as the laptop sends it and the library keeps it.</summary>
public sealed class Meeting(string id)
{
    public string Id { get; set; } = id;
    public string Title { get; set; } = "";
    public string Date { get; set; } = "";
    public string Owner { get; set; } = "";
    public List<string> Attendees { get; set; } = [];
    public string Folder { get; set; } = "";
    /// <summary>The folder the library has it in now, "" before it's filed (kept by the library, never sent over the wire).</summary>
    public string FiledIn { get; set; } = "";
    public string NotesMarkdown { get; set; } = "";
    /// <summary>What the student typed themselves during the lecture (or brought with it from another app), as they
    /// typed it. The notes are written around it, each of its lines kept and marked as theirs.</summary>
    public string PrivateNotes { get; set; } = "";
    public string Transcript { get; set; } = "";
    public JsonObject Raw { get; set; } = new();
    /// <summary>What the student attached to the lecture (their own notes, slides, handouts), with the words read from
    /// each: it helps write the notes. Kept by the library, never sent over the wire.</summary>
    public IReadOnlyList<AttachedText> Attached { get; set; } = [];

    /// <summary>The whiteboard photos taken during the lecture, in the order they were taken (kept by the library).</summary>
    public IReadOnlyList<PhotoRef> Photos { get; set; } = [];

    /// <summary>When the AI is given the photos as image files: how the prompt names each one's file (by photo id).
    /// Null when it can't take images, and the photos' words go in the prompt instead.</summary>
    public IReadOnlyDictionary<string, string>? PhotoFiles { get; set; }

    /// <summary>In <see cref="Raw"/>: who named the lecture. <see cref="ByHand"/> when the student typed its title (on
    /// the recording, or renaming it later): then no AI names it from what was said. <see cref="Kept"/> when it came in
    /// again (it was kept recording) already named by the library: it isn't named a second time.</summary>
    public const string TitleBy = "title_by", ByHand = "human", Kept = "kept";

    /// <summary>The student gave the lecture its title themselves.</summary>
    public bool TitledByHand => Raw[TitleBy] is JsonValue v && v.TryGetValue(out string? by) && by == ByHand;

    /// <summary>The lecture has its name (the student's own, or the one it had when it came in again): writing its
    /// notes doesn't change it.</summary>
    public bool TitleStays => Raw[TitleBy] is JsonValue v && v.TryGetValue(out string? by) && by is ByHand or Kept;

    /// <summary>dataclasses.replace(m, notes_markdown=...): a copy with other notes.</summary>
    public Meeting WithNotes(string notesMarkdown) => new(Id)
    {
        Title = Title, Date = Date, Owner = Owner, Attendees = Attendees, Folder = Folder, FiledIn = FiledIn,
        NotesMarkdown = notesMarkdown, PrivateNotes = PrivateNotes, Transcript = Transcript, Raw = Raw, Attached = Attached,
        Photos = Photos, PhotoFiles = PhotoFiles,
    };
}

/// <summary>A whiteboard photo of a lecture: where its file is, how far into the lecture it was taken (when known),
/// and the words read from it (the fallback for an AI that can't look at pictures).</summary>
public sealed record PhotoRef(string Id, string Path, double? At, string Text)
{
    /// <summary>"12:34", or "1:02:03" past an hour; "" when the moment isn't known.</summary>
    public string Moment => At is not { } s ? "" : TimeSpan.FromSeconds(s) is var t && t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
}

/// <summary>A lecture from ingest had no id, or was not an object. Python raised ValueError here.</summary>
public sealed class PayloadException(string message) : Exception(message);

/// <summary>The wire format between the laptop and the library: one lecture as JSON, sent to /api/ingest and kept in
/// each row's payload_json.</summary>
public static class Wire
{
    /// <summary>Attendees sent as one string, "Alex, Sam; Kim": the names between the commas, semicolons and lines.</summary>
    static List<string> AsNameList(string s) => Regex.Split(s, "[,;\n]").Select(Py.Strip).Where(x => x.Length > 0).ToList();

    /// <summary>json.dumps(meeting_to_dict(m)): what the laptop sends, and what the library keeps in payload_json.</summary>
    public static string MeetingJson(Meeting m) => PyJson.Object([
        ("id", PyJson.Dumps(m.Id)),
        ("title", PyJson.Dumps(m.Title)),
        ("date", PyJson.Dumps(m.Date)),
        ("owner", PyJson.Dumps(m.Owner)),
        ("attendees", PyJson.Dumps(m.Attendees)),
        ("folder", PyJson.Dumps(m.Folder)),
        ("notes_markdown", PyJson.Dumps(m.NotesMarkdown)),
        ("private_notes", PyJson.Dumps(m.PrivateNotes)),
        ("transcript", PyJson.Dumps(m.Transcript)),
        ("raw", PyJson.Dumps(m.Raw)),
    ]);

    /// <summary>The lecture a payload describes. Missing fields are empty (the title "Untitled"); without an id it's refused.</summary>
    public static Meeting MeetingFromJson(JsonNode? node)
    {
        if (node is not JsonObject d || !d.TryGetPropertyValue("id", out var idNode) || !Py.Truthy(idNode)
            || Py.Strip(Py.Str(idNode)).Length == 0)
            throw new PayloadException("payload needs a non-empty 'id'");
        string Field(string key, string fallback = "") =>
            d.TryGetPropertyValue(key, out var v) && Py.Truthy(v) ? Py.Str(v) : fallback;
        d.TryGetPropertyValue("attendees", out var attendees);
        List<string> names = !Py.Truthy(attendees) ? []
            : Py.AsString(attendees) is string s ? AsNameList(s)
            : attendees is JsonArray a ? a.Select(Py.Str).ToList()
            : attendees is JsonObject o ? o.Select(kv => kv.Key).ToList()
            : throw new PayloadException("attendees must be a list of names");
        var raw = d.TryGetPropertyValue("raw", out var r) && r is JsonObject ro ? (JsonObject)ro.DeepClone() : new JsonObject();
        return new Meeting(Py.Str(idNode))
        {
            Title = Field("title", "Untitled"),
            Date = Field("date"),
            Owner = Field("owner"),
            Attendees = names,
            Folder = Field("folder"),
            NotesMarkdown = Field("notes_markdown"),
            PrivateNotes = Field("private_notes"),
            Transcript = Field("transcript"),
            Raw = raw,
        };
    }
}
