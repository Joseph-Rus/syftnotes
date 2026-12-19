using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace StudyStash.Core;

/// <summary>Which class a note belongs in, and who decided: folder | rules | an AI's id (ollama, claude, codex, gemini) | none | human.</summary>
public sealed class Classification(string className, double confidence, string by, string lectureTitle = "",
    List<string>? topics = null)
{
    public string ClassName { get; set; } = className;
    public double Confidence { get; set; } = confidence;
    public string By { get; set; } = by;
    public string LectureTitle { get; set; } = lectureTitle;
    public List<string>? Topics { get; set; } = topics;
}

/// <summary>A row of the notes table. Every column can be empty: databases from 0.1 lack the newer ones' values.</summary>
public sealed record NoteRow
{
    public required string Id { get; init; }
    public string? Title { get; init; }
    public string? Date { get; init; }
    public string? Owner { get; init; }
    public string? Attendees { get; init; }
    public string? Folder { get; init; }
    public string? ClassName { get; init; }
    public double? Confidence { get; init; }
    public string? ClassifiedBy { get; init; }
    public string? LectureTitle { get; init; }
    public string? Topics { get; init; }
    public string? MdPath { get; init; }
    public long? HasTranscript { get; init; }
    public string? RawJson { get; init; }
    public string? FirstSeen { get; init; }
    public string? UpdatedAt { get; init; }
    public string? PayloadJson { get; init; }
    public string? SummaryMd { get; init; }
    public string? SummaryModel { get; init; }
    public string? Status { get; init; }
    public string? Error { get; init; }
}

/// <summary>How a note file looks: the Markdown the library writes for each lecture.</summary>
public static partial class Notes
{
    [GeneratedRegex("[\\\\/:*?\"<>|\\x00-\\x1f]")]
    private static partial Regex BadFileChars();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|\z)", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceName();

    [GeneratedRegex(@"\A([0-9]{4}-[0-9]{2}-[0-9]{2})")]
    private static partial Regex IsoDay();

    [GeneratedRegex(@"\A#{1,5}\s")]
    private static partial Regex Heading();

    public static string Slugify(string? text, int maxLen = 80)
    {
        string t = Py.Strip(BadFileChars().Replace(text ?? "", " "));
        t = Spaces().Replace(t, " ");
        // Windows can't make a folder or file ending in a dot or space, nor one named like a device (CON, NUL, COM1).
        t = Py.Strip(Py.Head(t.Length > 0 ? t : "untitled", maxLen)).TrimEnd('.', ' ');
        return t.Length > 0 ? t : "untitled";
    }

    /// <summary>The folder a class keeps its lectures in, named after it: a name Windows can make (a class called
    /// "Con" or "NUL" gets an underscore, as no folder can be named after a device there).</summary>
    public static string FolderName(string? className)
    {
        string t = Slugify(className, 60);
        return DeviceName().IsMatch(t) ? t + "_" : t;
    }

    /// <summary>The note's day for its file name, or today's (UTC) when its date has none.</summary>
    public static string DatePrefix(string? date)
    {
        var m = IsoDay().Match(date ?? "");
        return m.Success ? m.Groups[1].Value : DateTime.UtcNow.ToString("yyyy-MM-dd");
    }

    /// <summary>Push every Markdown heading down one level, so a summary nests under "## Summary".</summary>
    public static string DemoteHeadings(string text)
    {
        var output = new List<string>();
        bool fenced = false;
        foreach (string raw in Py.SplitLines(text))
        {
            string line = raw;
            if (Py.LStrip(line).StartsWith("```", StringComparison.Ordinal)) fenced = !fenced;
            if (!fenced && Heading().IsMatch(line)) line = "#" + line;
            output.Add(line);
        }
        return string.Join("\n", output);
    }

    /// <summary>Where a note file's notes would be, when none were written because the recording was too short for them
    /// (<see cref="Summarize.TooShort"/>). Notes that were asked for and never came back leave no section at all (files
    /// from before said <see cref="NoNotesReturned"/> there).</summary>
    public static readonly string TooShortForNotes = $"_({Summarize.TooShortWords()})_";
    public const string NoNotesReturned = "_(no AI notes returned)_";

    public static string Render(Meeting m, Classification c, string summaryMd = "", string summaryModel = "")
    {
        var topicList = c.Topics ?? [];
        string topics = string.Join(", ", topicList);
        string lectureTitle = c.LectureTitle.Length > 0 ? c.LectureTitle : m.Title;
        bool summarized = Py.Strip(summaryMd).Length > 0;
        var lines = new List<string>
        {
            "---",
            $"title: {PyJson.Dumps(m.Title)}",
            $"lecture_title: {PyJson.Dumps(lectureTitle)}",
            $"class: {PyJson.Dumps(c.ClassName)}",
            $"date: {PyJson.Dumps(m.Date)}",
            $"source: {PyJson.Dumps(m.Owner)}",
            $"id: {PyJson.Dumps(m.Id)}",
            $"folder: {PyJson.Dumps(m.Folder)}",
            $"attendees: {PyJson.Dumps(m.Attendees)}",
            $"topics: {PyJson.Dumps(topicList)}",
            $"classified_by: {c.By} ({Py.FormatFixed(c.Confidence, 2)})",
            $"summary_by: {PyJson.Dumps(summarized ? summaryModel : "")}",
            "---",
            "",
            $"# {lectureTitle}",
            "",
            $"*{m.Date}*  \u00b7  class: **{c.ClassName}**" + (topics.Length > 0 ? $"  \u00b7  topics: {topics}" : ""),
            "",
        };
        // Written from the notes it came with (a lecture brought over with no transcript): the file says so, and
        // keeps those notes under their own heading, since ours are only a rewriting of them.
        bool fromNotes = summarized && Summarize.FromNotes(m);
        if (summarized)
        {
            lines.AddRange(["## Summary", "", DemoteHeadings(Py.Strip(summaryMd)), ""]);
            // Notes no model wrote are the student's own (what they typed, saved as the notes of a recording too
            // short to have any written): no line says who wrote them from what.
            if (summaryModel.Length > 0)
                lines.AddRange([$"_Written by {summaryModel} from {(fromNotes ? "the notes it came with" : "the transcript")}._", ""]);
        }
        if (!summarized || (fromNotes && Py.Strip(m.NotesMarkdown).Length > 0))
        {
            string notes = Py.Strip(m.NotesMarkdown);
            if (notes.Length > 0 || Summarize.TooShort(m))
                lines.AddRange(["## Notes", "", notes.Length > 0 ? notes : TooShortForNotes, ""]);
        }
        if (Py.Strip(m.PrivateNotes).Length > 0) lines.AddRange(["## Private notes", "", Py.Strip(m.PrivateNotes), ""]);
        if (Py.Strip(m.Transcript).Length > 0) lines.AddRange(["## Transcript", "", Py.Strip(m.Transcript), ""]);
        return string.Join("\n", lines);
    }

    /// <summary>The body of "## heading" in a note file Render wrote (how 0.1 rows are read back).</summary>
    public static string Section(string text, string heading)
    {
        var m = Regex.Match(text, "^## " + Regex.Escape(heading) + @"\n\n(.*?)(?=^## |\z)",
            RegexOptions.Singleline | RegexOptions.Multiline);
        return m.Success ? Py.Strip(m.Groups[1].Value) : "";
    }
}

/// <summary>
/// The SQLite index (state.db) and the Markdown folder tree. A lecture arrives from the laptop with its transcript
/// and is queued; the pipeline writes notes from the transcript, sorts it into a class, and saves it here.
/// </summary>
public sealed partial class Store : IDisposable
{
    public const string Queued = "queued", Working = "working", Done = "done", Failed = "failed";

    // A note is in the library once it has a file, even while it is being written again.
    const string Filed = "md_path IS NOT NULL AND class_name IS NOT NULL";
    const string HasSummary = Filed + " AND COALESCE(summary_md, '') <> ''";

    const string Schema = """

        CREATE TABLE IF NOT EXISTS notes (
            id TEXT PRIMARY KEY,
            title TEXT,
            date TEXT,
            owner TEXT,
            attendees TEXT,
            folder TEXT,
            class_name TEXT,
            confidence REAL,
            classified_by TEXT,
            lecture_title TEXT,
            topics TEXT,
            md_path TEXT,
            has_transcript INTEGER DEFAULT 0,
            raw_json TEXT,
            first_seen TEXT,
            updated_at TEXT
        );
        CREATE TABLE IF NOT EXISTS sync_state (key TEXT PRIMARY KEY, value TEXT);
        CREATE TABLE IF NOT EXISTS trash (id TEXT PRIMARY KEY, row_json TEXT, md_text TEXT, deleted_at TEXT);
        CREATE TABLE IF NOT EXISTS gone (id TEXT PRIMARY KEY, gone_at TEXT);
        CREATE TABLE IF NOT EXISTS deleted (id TEXT PRIMARY KEY, deleted_at TEXT);
        INSERT OR IGNORE INTO deleted(id, deleted_at) SELECT id, gone_at FROM gone;

        """;

    // Columns added after 0.1.0. Databases from older versions get them when opened.
    static readonly (string Name, string Decl)[] Migrations =
    [
        ("payload_json", "TEXT"), // the whole lecture as the laptop sent it, so it can be processed again
        ("summary_md", "TEXT"), // our notes, written from the transcript
        ("summary_model", "TEXT"),
        ("status", "TEXT DEFAULT 'done'"), // queued | working | done | failed
        ("error", "TEXT"),
    ];

    public string DbPath { get; }
    public string PoolDir { get; }

    // The web server and the pipeline share one connection: one caller at a time. (C#'s lock is re-entrant.)
    readonly Lock gate = new();
    readonly SqliteConnection conn;

    public Store(string dbPath, string poolDir)
    {
        DbPath = Py.NormPath(dbPath);
        PoolDir = Py.NormPath(poolDir);
        Directory.CreateDirectory(Py.Parent(DbPath));
        Directory.CreateDirectory(PoolDir);
        conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        conn.Open();
        Exec(Schema);
        Migrate();
        HasPassages = CreatePassages();
        CreateAttachments();
        MigrateAttachments();
        CreateNotesVersions();
        MigrateNotesVersions();
    }

    /// <summary>Closes the database once whatever is using it now is done: a background job (an attachment being read)
    /// may still be mid-query when the library stops. Anything after that finds it closed.</summary>
    public void Dispose()
    {
        lock (gate) conn.Dispose();
    }

    void Migrate()
    {
        var cols = new HashSet<string>();
        using (var cmd = Command("PRAGMA table_info(notes)"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) cols.Add(r.GetString(r.GetOrdinal("name")));
        foreach (var (name, decl) in Migrations)
            if (!cols.Contains(name)) Exec($"ALTER TABLE notes ADD COLUMN {name} {decl}");
        Exec("CREATE INDEX IF NOT EXISTS notes_status ON notes(status)");
    }

    // --- SQL helpers: "?" placeholders, as in the Python engine ------------------------------------------------

    SqliteCommand Command(string sql, params object?[] args)
    {
        var cmd = conn.CreateCommand();
        var text = new System.Text.StringBuilder();
        int n = 0;
        foreach (char ch in sql)
        {
            if (ch != '?')
            {
                text.Append(ch);
                continue;
            }
            text.Append("$p").Append(n);
            cmd.Parameters.AddWithValue("$p" + n, args[n] ?? DBNull.Value);
            n++;
        }
        cmd.CommandText = text.ToString();
        return cmd;
    }

    int Exec(string sql, params object?[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteNonQuery();
    }

    List<NoteRow> Rows(string sql, params object?[] args)
    {
        using var cmd = Command(sql, args);
        using var r = cmd.ExecuteReader();
        var ordinals = Enumerable.Range(0, r.FieldCount).ToDictionary(r.GetName, i => i);
        string? S(string col) => ordinals.TryGetValue(col, out int i) && !r.IsDBNull(i) ? Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) : null;
        double? F(string col) => ordinals.TryGetValue(col, out int i) && !r.IsDBNull(i) ? Convert.ToDouble(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) : null;
        long? L(string col) => ordinals.TryGetValue(col, out int i) && !r.IsDBNull(i) ? Convert.ToInt64(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) : null;
        var rows = new List<NoteRow>();
        while (r.Read())
        {
            rows.Add(new NoteRow
            {
                Id = S("id") ?? "",
                Title = S("title"), Date = S("date"), Owner = S("owner"), Attendees = S("attendees"), Folder = S("folder"),
                ClassName = S("class_name"), Confidence = F("confidence"), ClassifiedBy = S("classified_by"),
                LectureTitle = S("lecture_title"), Topics = S("topics"), MdPath = S("md_path"),
                HasTranscript = L("has_transcript"), RawJson = S("raw_json"), FirstSeen = S("first_seen"),
                UpdatedAt = S("updated_at"), PayloadJson = S("payload_json"), SummaryMd = S("summary_md"),
                SummaryModel = S("summary_model"), Status = S("status"), Error = S("error"),
            });
        }
        return rows;
    }

    /// <summary>datetime.now(timezone.utc).isoformat(timespec="seconds").</summary>
    static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", System.Globalization.CultureInfo.InvariantCulture);

    static string Like(string q) => "%" + q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    static List<string> JsonList(string? json) =>
        (JsonNode.Parse(json is null or "" ? "[]" : json) as JsonArray ?? new JsonArray()).Select(Py.Str).ToList();

    // --- sync state ----------------------------------------------------------------------------------------------

    public string? GetState(string key)
    {
        lock (gate)
        {
            using var cmd = Command("SELECT value FROM sync_state WHERE key=?", key);
            return cmd.ExecuteScalar() is object v and not DBNull ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;
        }
    }

    public void SetState(string key, string value)
    {
        lock (gate)
            Exec("INSERT INTO sync_state(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);
    }

    // --- the processing queue ------------------------------------------------------------------------------------

    /// <summary>Accept a lecture the laptop sent. The pipeline picks it up and files it. One that's here already was
    /// kept recording (minutes or days later) and comes in again, longer: it keeps the name it has.</summary>
    public void Enqueue(Meeting m)
    {
        lock (gate)
        {
            var before = Get(m.Id);
            if (before is { LectureTitle: { Length: > 0 } name } && !m.TitledByHand)
            {
                // The laptop sends it under the title it knows it by, which isn't one typed here since (that stays the
                // student's), nor the one its notes were filed under (that isn't made up a second time). One still
                // under the title it first came with was never named, and is named now as a new lecture is.
                var was = Meeting(before);
                if (was.TitledByHand)
                {
                    m.Title = name;
                    m.Raw[Core.Meeting.TitleBy] = Core.Meeting.ByHand;
                }
                else if (was.TitleStays || name != before.Title) m.Raw[Core.Meeting.TitleBy] = Core.Meeting.Kept;
            }
            string now = Now();
            Exec("""
                INSERT INTO notes(id,title,date,owner,attendees,folder,has_transcript,raw_json,payload_json,
                    status,error,first_seen,updated_at)
                   VALUES(?,?,?,?,?,?,?,?,?,?,NULL,?,?)
                   ON CONFLICT(id) DO UPDATE SET title=excluded.title, date=excluded.date, owner=excluded.owner,
                    attendees=excluded.attendees, folder=excluded.folder, has_transcript=excluded.has_transcript,
                    raw_json=excluded.raw_json, payload_json=excluded.payload_json, status=excluded.status,
                    error=NULL, updated_at=excluded.updated_at
                """,
                m.Id, m.Title, m.Date, m.Owner, PyJson.Dumps(m.Attendees), m.Folder,
                Py.Strip(m.Transcript).Length > 0 ? 1L : 0L, Py.Head(PyJson.Dumps(m.Raw), 200_000),
                Wire.MeetingJson(m), Queued, now, now);
            // A title typed on the recording's page while it was kept recording is the newest there is: it's the
            // lecture's from now on (the pipeline keeps the name the row has).
            if (before is not null && m.TitledByHand) Exec("UPDATE notes SET lecture_title=? WHERE id=?", m.Title, m.Id);
        }
    }

    public NoteRow? ClaimNext()
    {
        lock (gate)
        {
            string? id;
            using (var cmd = Command("SELECT id FROM notes WHERE status=? ORDER BY updated_at, first_seen LIMIT 1", Queued))
                id = cmd.ExecuteScalar() as string;
            if (id is null) return null;
            Exec("UPDATE notes SET status=? WHERE id=?", Working, id);
            return Get(id);
        }
    }

    /// <summary>After a restart, anything that was mid-processing goes back in the queue.</summary>
    public int ResetWorking()
    {
        lock (gate) return Exec("UPDATE notes SET status=? WHERE status=?", Queued, Working);
    }

    public bool Requeue(string noteId)
    {
        lock (gate) return Exec("UPDATE notes SET status=?, updated_at=? WHERE id=?", Queued, Now(), noteId) > 0;
    }

    /// <summary>Lectures filed with no notes because <paramref name="engineName"/> needed signing in again
    /// (<see cref="Ai.Engines.NotesNeedSignIn"/>), queued to be written now it answers again: how many.</summary>
    public int RequeueSignedIn(string engineName)
    {
        lock (gate)
            return Exec("UPDATE notes SET status=?, updated_at=? WHERE status=? AND COALESCE(summary_md, '')='' AND error=?",
                Queued, Now(), Done, Ai.Engines.NotesNeedSignIn(engineName));
    }

    /// <summary>Lectures filed with no notes because <paramref name="engineName"/> hit its usage limit
    /// (<see cref="Ai.Engines.NotesWaitForLimit"/>), queued to be written now the limit's over: how many.</summary>
    public int RequeueLimited(string engineName)
    {
        lock (gate)
            return Exec("UPDATE notes SET status=?, updated_at=? WHERE status=? AND COALESCE(summary_md, '')='' AND error LIKE ?",
                Queued, Now(), Done, Ai.Engines.WaitPrefix(engineName).Replace("%", "").Replace("_", "") + "%");
    }

    /// <summary>Lectures filed with no notes because no AI was chosen to write them yet
    /// (<see cref="Ai.Engines.NotesNeedAnAi"/>), queued to be written now one is: how many.</summary>
    public int RequeueNoAi()
    {
        lock (gate)
            return Exec("UPDATE notes SET status=?, updated_at=? WHERE status=? AND COALESCE(summary_md, '')='' AND error=?",
                Queued, Now(), Done, Ai.Engines.NotesNeedAnAi);
    }

    /// <summary>Whether any lecture has notes that Ollama wrote, or that nobody can say who wrote (no writer recorded):
    /// what keeps an old library's Ollama pick when it is migrated (<see cref="Ai.AiSettings.Migrated"/>).</summary>
    public bool HasNotesFromOllamaOrUnknown()
    {
        lock (gate)
        {
            using var cmd = Command("SELECT 1 FROM notes WHERE COALESCE(summary_md, '')<>'' AND COALESCE(summary_model, '') NOT LIKE 'Claude%' "
                + "AND COALESCE(summary_model, '') NOT LIKE 'ChatGPT%' AND COALESCE(summary_model, '') NOT LIKE 'Codex%' "
                + "AND COALESCE(summary_model, '') NOT LIKE 'Gemini%' AND COALESCE(summary_model, '') NOT LIKE 'your AI%' LIMIT 1");
            return cmd.ExecuteScalar() is not null;
        }
    }

    /// <summary>Every lecture with no notes (filed without them because notes were off or nothing wrote them, or one that
    /// failed), queued to have them written: an AI was just chosen on a lecture's or Home's "get notes" card. How many.</summary>
    public int RequeueMissing()
    {
        lock (gate)
            return Exec("UPDATE notes SET status=?, updated_at=? WHERE status IN (?, ?) AND COALESCE(summary_md, '')=''", Queued, Now(), Done, Failed);
    }

    /// <summary>"Rewrite every summary": the lectures that have one (<see cref="SummaryCount"/> counts the same), queued to
    /// be written again; one that failed to rewrite is tried again. A lecture with no summary is not: it is written by
    /// <see cref="RequeueMissing"/> (choosing an AI on a "get notes" card), or tried again from the library web page's
    /// "Try again" on a failed one. How many.</summary>
    public int RequeueAll()
    {
        lock (gate) return Exec($"UPDATE notes SET status=?, updated_at=? WHERE status IN (?, ?) AND {HasSummary}", Queued, Now(), Done, Failed);
    }

    public void MarkFailed(string noteId, string error)
    {
        // Only if still ours: a resend or re-queue meanwhile means it runs again instead.
        lock (gate)
            Exec("UPDATE notes SET status=?, error=?, updated_at=? WHERE id=? AND status=?",
                Failed, Py.Head(error, 2000), Now(), noteId, Working);
    }

    /// <summary>
    /// Save the pipeline's result for a row it claimed, unless the note changed meanwhile. The pipeline works for
    /// minutes on a snapshot: if the note was deleted, sent again, or re-queued since, the result is stale and is
    /// dropped (a re-queued note simply runs again). If a person moved the note meanwhile, their class wins.
    /// </summary>
    public string? Finish(NoteRow claimed, Meeting m, Classification c, string summaryMd = "", string summaryModel = "",
        string error = "")
    {
        lock (gate)
        {
            var row = Get(claimed.Id);
            if (row is null || row.Status != Working || row.UpdatedAt != claimed.UpdatedAt) return null;
            if (row.ClassifiedBy == "human" && !string.IsNullOrEmpty(row.ClassName))
                c = new Classification(row.ClassName, 1.0, "human", c.LectureTitle, c.Topics);
            return Save(m, c, summaryMd, summaryModel, error);
        }
    }

    /// <summary>
    /// The pipeline went through a lecture that has notes and wrote no new ones (its engine failed or wrote nothing,
    /// notes are switched off, the transcript is too short): the lecture keeps everything it had (its notes and what
    /// wrote them, its title, topics and class), and <paramref name="why"/> is kept with it for its page to say.
    /// Dropped like <see cref="Finish"/>'s result when the note changed meanwhile. The note file is left exactly as it
    /// is, so edits made in it stay too; only when the lecture itself is no longer the one the file was written from
    /// (it was sent again with more recorded or typed) is the file written again, round the notes that were kept. A
    /// lecture moved to another class while it waited has its file moved then (<see cref="SetClass"/>), so it's already
    /// in its place here.
    /// </summary>
    public string? KeepNotes(NoteRow claimed, Meeting m, string why)
    {
        lock (gate)
        {
            var row = Get(claimed.Id);
            if (row is null || row.Status != Working || row.UpdatedAt != claimed.UpdatedAt || string.IsNullOrEmpty(row.SummaryMd)) return null;
            why = Py.Head(why, 2000);
            var c = new Classification(string.IsNullOrEmpty(row.ClassName) ? Configs.Unsorted : row.ClassName, row.Confidence ?? 0,
                row.ClassifiedBy ?? "", row.LectureTitle ?? "", JsonList(row.Topics));
            if (!FileIsOf(row.MdPath, m, c.ClassName)) return Save(m, c, row.SummaryMd, row.SummaryModel ?? "", why);
            Exec("UPDATE notes SET status=?, error=? WHERE id=?", Done, why, row.Id);
            // Asking for the rewrite moved the lecture's date of change on: search's copy says the same again.
            Index(row.Id, row.SummaryMd, m.Transcript, row.UpdatedAt ?? "");
            return row.MdPath;
        }
    }

    /// <summary>Whether a lecture's note file is where this lecture belongs and holds its transcript and typed notes
    /// as they are now (as <see cref="Notes.Render"/> writes them). False too for a file that isn't there, or can't
    /// be read.</summary>
    bool FileIsOf(string? path, Meeting m, string className)
    {
        if (string.IsNullOrEmpty(path) || !Py.SamePath(path, TargetPath(m, className))) return false;
        try
        {
            if (!File.Exists(path)) return false;
            string text = Py.ReadText(path) + "\n"; // an editor may have taken the last line's end off
            bool Holds(string heading, string body) =>
                body.Length == 0 ? !text.Contains($"\n## {heading}\n", StringComparison.Ordinal) : text.Contains($"\n## {heading}\n\n{body}\n", StringComparison.Ordinal);
            return Holds("Transcript", Py.Strip(m.Transcript)) && Holds("Private notes", Py.Strip(m.PrivateNotes));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public Dictionary<string, int> StatusCounts()
    {
        lock (gate)
        {
            var counts = new Dictionary<string, int>();
            using var cmd = Command("SELECT status, COUNT(*) AS n FROM notes GROUP BY status");
            using var r = cmd.ExecuteReader();
            while (r.Read()) counts[r.IsDBNull(0) || r.GetString(0) == "" ? Done : r.GetString(0)] = r.GetInt32(1);
            return counts;
        }
    }

    /// <summary>Notes not filed yet: waiting, being written right now, or stuck with an error.</summary>
    public List<NoteRow> Processing()
    {
        lock (gate) return Rows("SELECT * FROM notes WHERE status IN (?, ?, ?) ORDER BY updated_at", Working, Queued, Failed);
    }

    // --- notes -----------------------------------------------------------------------------------------------------

    public HashSet<string> KnownIds()
    {
        lock (gate)
        {
            var ids = new HashSet<string>();
            using var cmd = Command("SELECT id FROM notes");
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }
    }

    /// <summary>Up to <paramref name="limit"/> lecture ids after <paramref name="after"/> (from the first when null), in
    /// id order: every lecture, filed or still being written. Only the ids, so a page of a big library is cheap.</summary>
    public List<string> NoteIds(string? after, int limit)
    {
        lock (gate)
        {
            var ids = new List<string>();
            using var cmd = after is null
                ? Command("SELECT id FROM notes ORDER BY id LIMIT ?", (long)limit)
                : Command("SELECT id FROM notes WHERE id > ? ORDER BY id LIMIT ?", after, (long)limit);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }
    }

    /// <summary>How many lectures there are, filed or still being written.</summary>
    public int NoteCount()
    {
        lock (gate)
        {
            using var cmd = Command("SELECT COUNT(*) FROM notes");
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>How many filed lectures have a summary written for them (what "Rewrite all" would rewrite).</summary>
    public int SummaryCount()
    {
        lock (gate)
        {
            using var cmd = Command($"SELECT COUNT(*) FROM notes WHERE {HasSummary}");
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Every lecture's note file, as the index has it.</summary>
    public List<string> NoteFiles()
    {
        lock (gate)
        {
            var paths = new List<string>();
            using var cmd = Command("SELECT md_path FROM notes WHERE md_path IS NOT NULL AND md_path != ''");
            using var r = cmd.ExecuteReader();
            while (r.Read()) paths.Add(r.GetString(0));
            return paths;
        }
    }

    /// <summary>
    /// A lecture brought over from another library (<see cref="LibraryMove"/>), filed as it was there: its row and
    /// passages the way <see cref="Save"/> makes them, and its note file exactly as that library had it (a note edited
    /// by hand or by the AI keeps its edits) rather than written afresh. False, with nothing touched, when a lecture
    /// with its id is here already.
    /// </summary>
    public bool Import(Meeting m, Classification c, string summaryMd, string summaryModel, string error, string? noteText)
    {
        lock (gate)
        {
            if (Get(m.Id) is not null) return false;
            string path = Save(m, c, summaryMd, summaryModel, error);
            if (!string.IsNullOrEmpty(noteText)) File.WriteAllText(path, noteText, new System.Text.UTF8Encoding(false));
            return true;
        }
    }

    /// <summary>Writes lecture <paramref name="id"/>'s note file afresh from its row (its notes, title and class; its
    /// transcript too when the row has the lecture whole) at <paramref name="want"/>, or "name (2).md" beside a file that's
    /// there, and points the row at it: for a lecture whose file is gone. Where it went.</summary>
    public string WriteFromRow(string id, string want)
    {
        lock (gate)
        {
            var row = Get(id) ?? throw new InvalidOperationException("no such lecture");
            var m = Meeting(row with { MdPath = null });
            var c = new Classification(string.IsNullOrEmpty(row.ClassName) ? Configs.Unsorted : row.ClassName, row.Confidence ?? 0,
                row.ClassifiedBy ?? "", row.LectureTitle ?? "", JsonList(row.Topics));
            string text = Notes.Render(m, c, row.SummaryMd ?? "", row.SummaryModel ?? "");
            string path = FreeBeside(Py.NormPath(want));
            Directory.CreateDirectory(Py.Parent(path));
            ReplaceFile(path, OperatingSystem.IsWindows() ? text.Replace("\n", "\r\n") : text);
            Exec("UPDATE notes SET md_path=? WHERE id=?", path, id);
            return path;
        }
    }

    /// <summary>A lecture's note file is now <paramref name="path"/> (a copy of it, brought into this library's folder
    /// from another, <see cref="LibraryBringIn"/>): only where the row looks for it changes. False for no such lecture.</summary>
    public bool PointAt(string noteId, string path)
    {
        lock (gate) return Exec("UPDATE notes SET md_path=? WHERE id=?", Py.NormPath(path), noteId) > 0;
    }

    public string ClassDir(string? className)
    {
        lock (gate)
        {
            string d = Path.Combine(PoolDir, Notes.FolderName(string.IsNullOrEmpty(className) ? Configs.Unsorted : className));
            Directory.CreateDirectory(d);
            return d;
        }
    }

    string TargetPath(Meeting m, string className)
    {
        string name = $"{Notes.DatePrefix(m.Date)} {Notes.Slugify(m.Title)}";
        string path = Path.Combine(ClassDir(className), name + ".md");
        // A file already there that isn't this lecture's own (another lecture's, or one the student keeps in the folder)
        // is never written over: this one takes a name of its own.
        if (File.Exists(path) && !OwnFile(path, m.Id))
            path = Path.Combine(ClassDir(className), $"{name} [{Py.Tail(m.Id, 6)}].md");
        return path;
    }

    /// <summary>Whether the note file at <paramref name="path"/> is this lecture's own: the one it's filed at, or one the
    /// library wrote for it (its front matter names it) that wasn't recorded yet. A file that can't be read isn't.</summary>
    bool OwnFile(string path, string id)
    {
        using (var cmd = Command("SELECT md_path FROM notes WHERE id=?", id))
            if (cmd.ExecuteScalar() is string filed && Py.SamePath(filed, path)) return true;
        try
        {
            string want = $"id: {PyJson.Dumps(id)}";
            foreach (string line in File.ReadLines(path).Take(16))
                if (line == want) return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return false;
    }

    /// <summary>Write the Markdown file and mark the note done. New notes are a version (<see cref="NotesVersions"/>)
    /// made by <paramref name="versionKind"/>: the library writing them, unless said otherwise. <paramref name="at"/>
    /// files it at that path instead of the one its class, day and title give (another library folder's lecture
    /// brought in).</summary>
    public string Save(Meeting m, Classification c, string summaryMd = "", string summaryModel = "", string error = "",
        string versionKind = NotesChangeKind.Written, string? fileText = null, string? at = null)
    {
        lock (gate)
        {
            string path = at is null ? TargetPath(m, c.ClassName) : Py.NormPath(at);
            // The file's own text (one moved with edits of its own) is written as it is; otherwise the library's. Either way
            // before the old file goes, so a write that fails leaves that one where it was.
            if (fileText is null) Py.WriteText(path, Notes.Render(m, c, summaryMd, summaryModel));
            else if (!File.Exists(path) || File.ReadAllText(path, new System.Text.UTF8Encoding(false)) != fileText) ReplaceFile(path, fileText);
            string now = Now();
            string? oldPath = null, firstSeen = null;
            (string Markdown, string Model, string At) before = ("", "", "");
            bool known = false;
            using (var cmd = Command("SELECT md_path, first_seen, summary_md, summary_model, updated_at FROM notes WHERE id=?", m.Id))
            using (var r = cmd.ExecuteReader())
            {
                if (r.Read())
                {
                    known = true;
                    oldPath = r.IsDBNull(0) ? null : r.GetString(0);
                    firstSeen = r.IsDBNull(1) ? null : r.GetString(1);
                    before = (r.IsDBNull(2) ? "" : r.GetString(2), r.IsDBNull(3) ? "" : r.GetString(3), r.IsDBNull(4) ? "" : r.GetString(4));
                }
            }
            // The Python engine compared spellings only; a class renamed "bio 110" → "Bio 110" on a Mac is the
            // same file, which that comparison would delete right after writing it.
            if (!string.IsNullOrEmpty(oldPath) && oldPath != path && File.Exists(oldPath) && !Py.SamePath(oldPath, path))
                File.Delete(oldPath);
            Exec("""
                INSERT INTO notes(id,title,date,owner,attendees,folder,class_name,confidence,classified_by,
                    lecture_title,topics,md_path,has_transcript,raw_json,payload_json,summary_md,summary_model,
                    status,error,first_seen,updated_at)
                   VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
                   ON CONFLICT(id) DO UPDATE SET title=excluded.title, date=excluded.date, owner=excluded.owner,
                    attendees=excluded.attendees, folder=excluded.folder, class_name=excluded.class_name,
                    confidence=excluded.confidence, classified_by=excluded.classified_by,
                    lecture_title=excluded.lecture_title, topics=excluded.topics, md_path=excluded.md_path,
                    has_transcript=excluded.has_transcript, raw_json=excluded.raw_json,
                    payload_json=excluded.payload_json, summary_md=excluded.summary_md,
                    summary_model=excluded.summary_model, status=excluded.status, error=excluded.error,
                    updated_at=excluded.updated_at
                """,
                m.Id, m.Title, m.Date, m.Owner, PyJson.Dumps(m.Attendees), m.Folder, c.ClassName, c.Confidence,
                c.By, c.LectureTitle.Length > 0 ? c.LectureTitle : m.Title, PyJson.Dumps(c.Topics ?? []), path,
                Py.Strip(m.Transcript).Length > 0 ? 1L : 0L, Py.Head(PyJson.Dumps(m.Raw), 200_000), Wire.MeetingJson(m),
                summaryMd.Length > 0 ? summaryMd : null, summaryModel.Length > 0 ? summaryModel : null, Done,
                error.Length > 0 ? error : null, known ? firstSeen : now, now);
            Index(m.Id, summaryMd.Length > 0 ? summaryMd : m.NotesMarkdown, m.Transcript, now);
            AttachmentsFollow(m.Id, c.ClassName);
            RecordVersion(m.Id, before, summaryMd, summaryModel, versionKind);
            return path;
        }
    }

    /// <summary>The whole lecture behind a row (rebuilt from its columns and Markdown file for rows from 0.1).</summary>
    public Meeting Meeting(NoteRow row)
    {
        lock (gate)
        {
            if (!string.IsNullOrEmpty(row.PayloadJson))
            {
                var sent = Wire.MeetingFromJson(JsonNode.Parse(row.PayloadJson));
                sent.FiledIn = row.ClassName ?? "";
                return sent;
            }
            var raw = JsonNode.Parse(string.IsNullOrEmpty(row.RawJson) ? "{}" : row.RawJson) as JsonObject ?? new JsonObject();
            var m = new Meeting(row.Id) { Raw = raw, FiledIn = row.ClassName ?? "" };
            if (!string.IsNullOrEmpty(row.Title)) m.Title = row.Title;
            if (!string.IsNullOrEmpty(row.Date)) m.Date = row.Date;
            if (!string.IsNullOrEmpty(row.Owner)) m.Owner = row.Owner;
            var attendees = JsonList(row.Attendees);
            if (attendees.Count > 0) m.Attendees = attendees;
            if (!string.IsNullOrEmpty(row.Folder)) m.Folder = row.Folder;
            if (!string.IsNullOrEmpty(row.MdPath) && File.Exists(row.MdPath))
            {
                string text = Py.ReadText(row.MdPath);
                m.NotesMarkdown = Notes.Section(text, "Notes");
                m.PrivateNotes = Notes.Section(text, "Private notes");
                m.Transcript = Notes.Section(text, "Transcript");
            }
            return m;
        }
    }

    // --- passages: search and Ask ---------------------------------------------------------------------------------

    /// <summary>False when this SQLite has no full-text search (FTS5): search then goes by title and notes only.</summary>
    public bool HasPassages { get; }

    bool CreatePassages()
    {
        try
        {
            Exec("CREATE VIRTUAL TABLE IF NOT EXISTS passages USING fts5(note_id UNINDEXED, kind UNINDEXED, section UNINDEXED, "
                + "start UNINDEXED, text, tokenize='porter unicode61')");
            Exec("CREATE TABLE IF NOT EXISTS passage_notes (note_id TEXT PRIMARY KEY, updated_at TEXT)");
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    void Index(string noteId, string notes, string transcript, string updatedAt)
    {
        if (!HasPassages) return;
        // One write to the disk for all of it, not one a passage (a lecture has a hundred or so), and all of it or none.
        Exec("SAVEPOINT passages_of");
        try
        {
            Unindex(noteId);
            foreach (var p in Passages.FromNotes(noteId, notes).Concat(Passages.FromTranscript(noteId, transcript)))
                Exec("INSERT INTO passages(note_id, kind, section, start, text) VALUES(?,?,?,?,?)", p.NoteId, p.Kind, p.Section, p.Start, p.Text);
            Exec("INSERT INTO passage_notes(note_id, updated_at) VALUES(?,?) ON CONFLICT(note_id) DO UPDATE SET updated_at=excluded.updated_at", noteId, updatedAt);
        }
        catch
        {
            Exec("ROLLBACK TO passages_of");
            Exec("RELEASE passages_of");
            throw;
        }
        Exec("RELEASE passages_of");
    }

    void Unindex(string noteId)
    {
        if (!HasPassages) return;
        Exec("DELETE FROM passages WHERE note_id=?", noteId);
        Exec("DELETE FROM passage_notes WHERE note_id=?", noteId);
    }

    /// <summary>Index the filed lectures the index hasn't seen, or has seen an older version of (lectures filed by the
    /// Python engine, or before this version). Returns how many.</summary>
    public int IndexMissing()
    {
        if (!HasPassages) return 0;
        lock (gate)
        {
            var stale = Rows($"SELECT n.* FROM notes n LEFT JOIN passage_notes p ON p.note_id = n.id WHERE {Filed} "
                + "AND (p.updated_at IS NULL OR p.updated_at != n.updated_at)");
            foreach (var row in stale)
            {
                var m = Meeting(row);
                Index(row.Id, string.IsNullOrEmpty(row.SummaryMd) ? m.NotesMarkdown : row.SummaryMd, m.Transcript, row.UpdatedAt ?? "");
            }
            return stale.Count;
        }
    }

    /// <summary>The best passages for an FTS5 query (see <see cref="Passages"/>), filed lectures only.</summary>
    public List<PassageHit> SearchPassages(string match, string? className = null, string? noteId = null, int limit = 20)
    {
        if (!HasPassages) return [];
        lock (gate)
        {
            string sql = "SELECT passages.note_id, passages.kind, passages.section, passages.start, passages.text, bm25(passages) AS rank "
                + $"FROM passages JOIN notes ON notes.id = passages.note_id WHERE passages MATCH ? AND {Filed}";
            var args = new List<object?> { match };
            if (className is not null)
            {
                sql += " AND notes.class_name=? COLLATE NOCASE";
                args.Add(className);
            }
            if (noteId is not null)
            {
                sql += " AND passages.note_id=?";
                args.Add(noteId);
            }
            sql += $" ORDER BY rank LIMIT {Math.Clamp(limit, 1, 200)}";
            var found = new List<(Passage, double)>();
            try
            {
                using var cmd = Command(sql, [.. args]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    found.Add((new Passage(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2),
                        r.IsDBNull(3) ? null : r.GetDouble(3), r.GetString(4)), r.GetDouble(5)));
            }
            catch (SqliteException)
            {
                return []; // a query FTS5 can't read
            }
            var notes = new Dictionary<string, NoteRow?>();
            var hits = new List<PassageHit>();
            foreach (var (p, rank) in found)
            {
                if (!notes.TryGetValue(p.NoteId, out var n)) notes[p.NoteId] = n = Get(p.NoteId);
                if (n is not null) hits.Add(new PassageHit(n, p, rank));
            }
            return hits;
        }
    }

    /// <summary>A lecture's own passages, in order: what Ask reads for a question about one lecture.</summary>
    public List<Passage> PassagesOf(string noteId)
    {
        if (!HasPassages) return [];
        lock (gate)
        {
            var result = new List<Passage>();
            using var cmd = Command("SELECT note_id, kind, section, start, text FROM passages WHERE note_id=? ORDER BY rowid", noteId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                result.Add(new Passage(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2), r.IsDBNull(3) ? null : r.GetDouble(3), r.GetString(4)));
            return result;
        }
    }

    public NoteRow? Get(string noteId)
    {
        lock (gate) return Rows("SELECT * FROM notes WHERE id=?", noteId).FirstOrDefault();
    }

    /// <summary>Filed lectures, newest first: in one class, the first so many, from before a date.</summary>
    public List<NoteRow> ListNotes(string? className = null, int? limit = null, string? before = null)
    {
        lock (gate)
        {
            string sql = $"SELECT id FROM notes WHERE {Filed}";
            var args = new List<object?>();
            if (className is not null)
            {
                // A class is the same class in other letters: a lecture filed as "cs 101" before Canvas named the class
                // "CS 101" is in it (Windows and macOS folders already treat the two as one folder).
                sql += " AND class_name=? COLLATE NOCASE";
                args.Add(className);
            }
            if (!string.IsNullOrEmpty(before))
            {
                sql += " AND COALESCE(date, '') < ?";
                args.Add(before);
            }
            // Picked by id first: only the ones asked for are read whole, transcripts and all.
            if (limit is > 0) sql += $" ORDER BY date DESC, title LIMIT {limit.Value}";
            return Rows($"SELECT * FROM notes WHERE id IN ({sql}) ORDER BY date DESC, title", [.. args]);
        }
    }

    /// <summary>Every filed lecture's name, class, date and file, without its notes or transcript: for a look at them all.</summary>
    public List<NoteRow> ListNames()
    {
        lock (gate) return Rows($"SELECT id, title, date, class_name, lecture_title, md_path FROM notes WHERE {Filed}");
    }

    public List<NoteRow> Search(string q, int limit = 200)
    {
        lock (gate)
        {
            string like = Like(Py.Strip(q));
            string[] fields = ["title", "lecture_title", "topics", "summary_md", "owner", "class_name", "payload_json"];
            string where = string.Join(" OR ", fields.Select(f => $"{f} LIKE ? ESCAPE '\\'"));
            return Rows($"SELECT * FROM notes WHERE {Filed} AND ({where}) ORDER BY date DESC LIMIT {limit}",
                [.. fields.Select(_ => (object?)like)]);
        }
    }

    public List<(string ClassName, int Count)> ClassesSummary()
    {
        lock (gate)
        {
            var result = new List<(string, int)>();
            using var cmd = Command($"SELECT class_name, COUNT(*) AS n FROM notes WHERE {Filed} GROUP BY class_name ORDER BY class_name");
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add((r.GetString(0), r.GetInt32(1)));
            return result;
        }
    }

    public string? SetClass(string noteId, string className, string by = "human")
    {
        lock (gate)
        {
            var row = Get(noteId);
            if (row is null) return null;
            // One with no file yet (waiting, being written, or one that couldn't be written): only its class changes. The
            // pipeline writes the file when it's done (or tried again) and keeps this choice (see Finish).
            if (row.Status is Queued or Working or Failed && string.IsNullOrEmpty(row.MdPath))
            {
                Exec("UPDATE notes SET class_name=?, classified_by=?, confidence=1.0 WHERE id=?", className, by, noteId);
                return null;
            }
            // One with a file moves now, edits in it and all: left behind, a rewrite that then failed or wrote nothing would
            // write the library's copy in the new place and drop the old file, edits with it.
            string path = Refile(row, new Classification(className, 1.0, by, row.LectureTitle ?? "", JsonList(row.Topics)), null,
                text => Notes.WithClass(text, row.ClassName ?? "", className));
            // Refile files it as done. One that failed still says so; one waiting for its rewrite, or in the middle of it,
            // goes back in the queue and is rewritten from where it is now (a rewrite in progress is dropped as changed:
            // see Finish).
            if (row.Status is Failed or Queued or Working)
                Exec("UPDATE notes SET status=?, error=? WHERE id=?", row.Status == Failed ? Failed : Queued, row.Error ?? "", noteId);
            return path;
        }
    }

    /// <summary>A filed lecture's note file written again where it belongs now that its class or title changed
    /// (<paramref name="c"/>; <paramref name="change"/> changes the lecture itself). What was written in the file itself
    /// (in another app, or by an AI working in the folder) and not taken in yet goes with it: its summary taken in first
    /// (the older one kept as a version), and the file's own text moved, changed by <paramref name="sameInFile"/> to say
    /// the same. A file that can't be read throws, and nothing moves. Where the file is now.</summary>
    string Refile(NoteRow row, Classification c, Action<Meeting>? change, Func<string, string> sameInFile)
    {
        string? old = string.IsNullOrEmpty(row.MdPath) ? null : row.MdPath;
        var m = Meeting(row);
        string summary = row.SummaryMd ?? "", model = row.SummaryModel ?? "";
        string? edited = null;
        bool crlf = false;
        if (old is not null)
        {
            var was = new Classification(row.ClassName ?? "", row.Confidence ?? 1, row.ClassifiedBy ?? "", row.LectureTitle ?? "", JsonList(row.Topics));
            edited = EditedFile(old, m, was, summary, model, out crlf);
            if (edited is not null && TakeInSummary(row, m, summary, model, edited) is { } theirs) summary = theirs;
        }
        change?.Invoke(m);
        // The file's own text is written in the library's place before the old file goes, so a write that fails loses nothing.
        string? moved = edited is null ? null : sameInFile(edited);
        string path = Save(m, c, summary, model, row.Error ?? "", fileText: moved is not null && crlf ? moved.Replace("\n", "\r\n") : moved);
        DropEmptyDir(old, path);
        return path;
    }

    /// <summary>What became of renaming a lecture.</summary>
    public enum Renamed { Done, Gone, Busy }

    /// <summary>
    /// The student gives a lecture a title of their own: it's the lecture's from now on (its note file is written
    /// again under the new name), and writing the notes again never changes it back. Not while the library is still
    /// writing that lecture's notes: it would write its own title over this one as it finished.
    /// </summary>
    public Renamed SetTitle(string noteId, string title)
    {
        lock (gate)
        {
            var row = Get(noteId);
            if (row is null) return Renamed.Gone;
            if (row.Status is Queued or Working) return Renamed.Busy;
            var c = new Classification(string.IsNullOrEmpty(row.ClassName) ? Configs.Unsorted : row.ClassName, row.Confidence ?? 0,
                row.ClassifiedBy ?? "", title, JsonList(row.Topics));
            Refile(row, c, m =>
            {
                m.Title = title;
                m.Raw[Core.Meeting.TitleBy] = Core.Meeting.ByHand;
            }, text => Notes.WithTitle(text, row.LectureTitle is { Length: > 0 } was ? was : row.Title ?? "", title));
            return Renamed.Done;
        }
    }

    /// <summary>Deletes a class's folder when no file is left in it, however deep (an empty Attachments or Canvas
    /// folder doesn't keep it); a folder with any file in it stays, and so does the file.</summary>
    public void DropEmptyClassFolder(string className)
    {
        static void Drop(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (string sub in Directory.EnumerateDirectories(dir)) Drop(sub);
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Something else has it open: it stays, empty.
            }
        }
        string folder = ClassFolder(className);
        if (!Py.SamePath(folder, PoolDir)) Drop(folder);
    }

    /// <summary>The folder a class's lectures (and its Canvas files) live in, without making it.</summary>
    public string ClassFolder(string className) => Path.Combine(PoolDir, Notes.FolderName(className));

    /// <summary>
    /// Rename a class's lectures: its folder moves whole (its notes and its Canvas files with it), and each lecture's
    /// row and note file say the new class. Nothing is deleted or rewritten beyond the class lines. A lecture being
    /// written right now goes back in the queue (the pipeline's result, made under the old name, is dropped) and is
    /// written again. Throws <see cref="IOException"/> before changing anything when the new folder is already taken.
    /// Returns how many lectures moved.
    /// </summary>
    public int RenameClass(string from, string to)
    {
        lock (gate)
        {
            string oldDir = ClassFolder(from), newDir = ClassFolder(to);
            MoveFolder(oldDir, newDir);
            RenameAttachments(from, to);
            var rows = Rows("SELECT * FROM notes WHERE class_name=?", from);
            string now = Now();
            foreach (var row in rows)
            {
                string? path = string.IsNullOrEmpty(row.MdPath) ? null : row.MdPath;
                if (path is not null && Inside(path, oldDir)) path = Path.Combine(newDir, Path.GetRelativePath(oldDir, path));
                if (path is not null && File.Exists(path)) RelabelNote(path, from, to);
                bool working = row.Status == Working;
                Exec("UPDATE notes SET class_name=?, md_path=?, status=?, updated_at=? WHERE id=?",
                    to, path, working ? Queued : row.Status, working ? now : row.UpdatedAt, row.Id);
            }
            return rows.Count;
        }
    }

    static bool Inside(string path, string dir)
    {
        string full = Path.GetFullPath(path), root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Move a class folder to its new name. A case-only rename on a disk that ignores case goes through a
    /// temporary name; an empty folder already at the new name is replaced; a full one stops the rename.</summary>
    static void MoveFolder(string oldDir, string newDir)
    {
        if (!Directory.Exists(oldDir) || oldDir == newDir) return;
        if (Py.SamePath(oldDir, newDir))
        {
            string temp = newDir + ".renaming-" + Guid.NewGuid().ToString("N")[..8];
            Directory.Move(oldDir, temp);
            Directory.Move(temp, newDir);
            return;
        }
        if (Directory.Exists(newDir))
        {
            if (Directory.EnumerateFileSystemEntries(newDir).Any()) throw new IOException($"There's already a folder called {Path.GetFileName(newDir)} in the library.");
            Directory.Delete(newDir);
        }
        Directory.Move(oldDir, newDir);
    }

    /// <summary>A note file's class lines (the front matter's <c>class:</c> and the line under the title) say the new class.</summary>
    static void RelabelNote(string path, string from, string to)
    {
        string text = File.ReadAllText(path);
        string eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string updated = ReplaceFirst(text, $"{eol}class: {PyJson.Dumps(from)}{eol}", $"{eol}class: {PyJson.Dumps(to)}{eol}");
        updated = ReplaceFirst(updated, $"class: **{from}**", $"class: **{to}**");
        if (updated != text) File.WriteAllText(path, updated, new System.Text.UTF8Encoding(false));
    }

    static string ReplaceFirst(string text, string find, string with)
    {
        int at = text.IndexOf(find, StringComparison.Ordinal);
        return at < 0 ? text : string.Concat(text.AsSpan(0, at), with, text.AsSpan(at + find.Length));
    }

    /// <summary>A lecture gone for good: its row, its file, its passages and the earlier versions of its notes.</summary>
    public bool Delete(string noteId) => Remove(noteId, forGood: true);

    /// <summary>A lecture's row, file and passages gone; for good, the earlier versions of its notes too (into the
    /// trash, they wait with it).</summary>
    bool Remove(string noteId, bool forGood)
    {
        lock (gate)
        {
            var row = Get(noteId);
            if (row is null) return false;
            string? path = string.IsNullOrEmpty(row.MdPath) ? null : row.MdPath;
            if (path is not null && File.Exists(path)) File.Delete(path);
            Exec("DELETE FROM notes WHERE id=?", noteId);
            Unindex(noteId);
            if (forGood)
            {
                ForgetNotesVersions(noteId);
                Exec("INSERT OR IGNORE INTO deleted(id, deleted_at) VALUES(?,?)", noteId, Now());
            }
            DropEmptyDir(path, null);
            return true;
        }
    }

    // --- the trash: a deleted lecture can come back for a few minutes -------------------------------------------------

    /// <summary>
    /// Delete a lecture so it can still be undone: its row and its Markdown file (notes and transcript) go into the
    /// trash, and it leaves every list, search and answer at once. <see cref="Restore"/> puts it back exactly;
    /// <see cref="EmptyTrash"/> makes it final. False when there's no such lecture.
    /// </summary>
    public bool Trash(string noteId, DateTimeOffset? now = null)
    {
        lock (gate)
        {
            var row = RawRow(noteId);
            if (row is null) return false;
            string? path = row["md_path"] is JsonValue v && v.TryGetValue(out string? p) && p.Length > 0 ? p : null;
            string? text = path is not null && File.Exists(path) ? Py.ReadText(path) : null;
            Exec("INSERT INTO trash(id, row_json, md_text, deleted_at) VALUES(?,?,?,?) ON CONFLICT(id) DO UPDATE SET "
                + "row_json=excluded.row_json, md_text=excluded.md_text, deleted_at=excluded.deleted_at",
                noteId, row.ToJsonString(), text, Stamp(now ?? DateTimeOffset.UtcNow));
            return Remove(noteId, forGood: false);
        }
    }

    /// <summary>A lecture back from the trash, as it was: its row, its file where it was, and its passages for search.
    /// False when it isn't in the trash (never deleted, or the trash was emptied).</summary>
    public bool Restore(string noteId)
    {
        lock (gate)
        {
            string? rowJson, text;
            using (var cmd = Command("SELECT row_json, md_text FROM trash WHERE id=?", noteId))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) return false;
                rowJson = r.IsDBNull(0) ? null : r.GetString(0);
                text = r.IsDBNull(1) ? null : r.GetString(1);
            }
            if (JsonNode.Parse(rowJson ?? "null") is not JsonObject row) return false;
            var columns = Columns();
            var cells = row.Where(kv => columns.Contains(kv.Key)).ToList();
            Exec($"INSERT OR REPLACE INTO notes({string.Join(",", cells.Select(c => c.Key))}) VALUES({string.Join(",", cells.Select(_ => "?"))})",
                [.. cells.Select(c => Cell(c.Value))]);
            Exec("DELETE FROM trash WHERE id=?", noteId);
            // Deleted while its notes were being written: that work was dropped, so it's written again.
            Exec("UPDATE notes SET status=?, updated_at=? WHERE id=? AND status=?", Queued, Now(), noteId, Working);
            var back = Get(noteId);
            if (back is not null && !string.IsNullOrEmpty(back.MdPath) && text is not null)
            {
                // Another lecture's file there since (one of the same class, day and title, or the folder in use's own
                // after a switch of folders): this one comes back beside it, "name (2).md", never over it.
                string path = FreeBeside(back.MdPath, p => Py.ReadText(p) == text.Replace("\r\n", "\n"));
                if (path != back.MdPath)
                {
                    Exec("UPDATE notes SET md_path=? WHERE id=?", path, noteId);
                    back = Get(noteId)!;
                }
                Directory.CreateDirectory(Py.Parent(back.MdPath!));
                Py.WriteText(back.MdPath!, text);
                var m = Meeting(back);
                Index(noteId, string.IsNullOrEmpty(back.SummaryMd) ? m.NotesMarkdown : back.SummaryMd, m.Transcript, back.UpdatedAt ?? "");
            }
            return back is not null;
        }
    }

    /// <summary>Lectures deleted before <paramref name="before"/> are gone for good (everything in the trash, with
    /// no date): their ids are kept a while in <see cref="Gone"/>, so a laptop can drop its own recording of them.
    /// Returns how many.</summary>
    public int EmptyTrash(DateTimeOffset? before = null)
    {
        lock (gate)
        {
            var ids = new List<string>();
            using (var cmd = before is { } b ? Command("SELECT id FROM trash WHERE deleted_at < ?", Stamp(b)) : Command("SELECT id FROM trash"))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) ids.Add(r.GetString(0));
            string now = Now();
            foreach (string id in ids)
            {
                Exec("INSERT INTO gone(id, gone_at) VALUES(?,?) ON CONFLICT(id) DO UPDATE SET gone_at=excluded.gone_at", id, now);
                Exec("INSERT OR IGNORE INTO deleted(id, deleted_at) VALUES(?,?)", id, now);
                Exec("DELETE FROM trash WHERE id=?", id);
                DetachAttachments(id);
                ForgetNotesVersions(id);
            }
            // A laptop that hasn't reached the library in a month has long since dropped old audio anyway.
            Exec("DELETE FROM gone WHERE gone_at < ?", Stamp(DateTimeOffset.UtcNow.AddDays(-30)));
            return ids.Count;
        }
    }

    /// <summary>The lectures in the trash now, oldest first.</summary>
    public List<string> Trashed()
    {
        lock (gate)
        {
            var ids = new List<string>();
            using var cmd = Command("SELECT id FROM trash ORDER BY deleted_at");
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }
    }

    /// <summary>Lectures deleted for good in the last month.</summary>
    public List<string> Gone()
    {
        lock (gate)
        {
            var ids = new List<string>();
            using var cmd = Command("SELECT id FROM gone ORDER BY gone_at");
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }
    }

    /// <summary>Every lecture the student deleted: in the trash now, or deleted for good at any time since this was kept
    /// (unlike <see cref="Gone"/>, which forgets after a month). Bringing in another folder's notes never brings one back.</summary>
    public HashSet<string> DeletedIds()
    {
        lock (gate)
        {
            var ids = new HashSet<string>();
            using var cmd = Command("SELECT id FROM trash UNION SELECT id FROM gone UNION SELECT id FROM deleted");
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }
    }

    /// <summary>Each lecture in the trash whose file was at a path <paramref name="map"/> knows (one in a library folder
    /// no longer in use) will be restored to where <paramref name="map"/> says instead. How many. (A map that only looks
    /// sees every trashed lecture's path, and changes nothing.)</summary>
    public int RepointTrash(Func<string, string?> map)
    {
        lock (gate)
        {
            var moved = new List<(string Id, string Row)>();
            using (var cmd = Command("SELECT id, row_json FROM trash"))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    if (r.IsDBNull(1) || JsonNode.Parse(r.GetString(1)) is not JsonObject row) continue;
                    if (Py.AsString(row["md_path"]) is not { Length: > 0 } path || map(path) is not { } to) continue;
                    row["md_path"] = Py.NormPath(to);
                    moved.Add((r.GetString(0), row.ToJsonString()));
                }
            foreach (var (id, row) in moved) Exec("UPDATE trash SET row_json=? WHERE id=?", row, id);
            return moved.Count;
        }
    }

    /// <summary><paramref name="want"/>, or the first of "name (2).ext", "name (3).ext"… beside it, that has no file
    /// (nor is in <paramref name="reserved"/>, which it joins), or whose file <paramref name="reuse"/> accepts.</summary>
    public static string FreeBeside(string want, Func<string, bool>? reuse = null, ISet<string>? reserved = null)
    {
        string path = want;
        for (int i = 2; File.Exists(path) && reuse?.Invoke(path) != true || reserved?.Contains(path) == true; i++)
            path = Path.Combine(Py.Parent(want), $"{Path.GetFileNameWithoutExtension(want)} ({i}){Path.GetExtension(want)}");
        reserved?.Add(path);
        return path;
    }

    /// <summary>Makes <paramref name="path"/> whole or not at all: <paramref name="write"/> fills a hidden file beside
    /// it, which is then renamed into place (over what's there only with <paramref name="overwrite"/>).</summary>
    public static void PutWhole(string path, Action<string> write, bool overwrite)
    {
        string dir = Py.Parent(path);
        Directory.CreateDirectory(dir);
        string temp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.part");
        try
        {
            write(temp);
            File.Move(temp, path, overwrite);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", System.Globalization.CultureInfo.InvariantCulture);

    HashSet<string> Columns()
    {
        var cols = new HashSet<string>();
        using var cmd = Command("PRAGMA table_info(notes)");
        using var r = cmd.ExecuteReader();
        while (r.Read()) cols.Add(r.GetString(r.GetOrdinal("name")));
        return cols;
    }

    /// <summary>A lecture's whole row, every column as it's stored, so the trash can put it back exactly.</summary>
    JsonObject? RawRow(string noteId)
    {
        using var cmd = Command("SELECT * FROM notes WHERE id=?", noteId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var row = new JsonObject();
        for (int i = 0; i < r.FieldCount; i++)
            row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i) switch
            {
                long l => JsonValue.Create(l),
                double d => JsonValue.Create(d),
                string str => JsonValue.Create(str),
                var other => JsonValue.Create(Convert.ToString(other, System.Globalization.CultureInfo.InvariantCulture)),
            };
        return row;
    }

    static object? Cell(JsonNode? n) => n switch
    {
        null => null,
        JsonValue v when v.TryGetValue(out string? str) => str,
        JsonValue v when v.TryGetValue(out long l) => l,
        JsonValue v when v.TryGetValue(out double d) => d,
        _ => n.ToJsonString(),
    };

    void DropEmptyDir(string? old, string? @new)
    {
        if (old is null) return;
        string dir = Py.Parent(old);
        if (@new is not null && Py.SamePath(dir, Py.Parent(@new))) return;
        if (!Directory.Exists(dir) || Py.SamePath(dir, PoolDir) || Directory.EnumerateFileSystemEntries(dir).Any()) return;
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
