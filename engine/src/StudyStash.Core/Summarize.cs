using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using StudyStash.Core.Rich;

namespace StudyStash.Core;

/// <summary>(cfg, model, prompt, num_ctx) → the model's answer.</summary>
public delegate Task<string> ChatFn(Config cfg, string model, string prompt, int numCtx);

/// <summary>(cfg, model) → the model's own context length, or null when Ollama doesn't say.</summary>
public delegate Task<int?> ShowFn(Config cfg, string model);

/// <summary>The model didn't finish properly: it ran to the length cap, or repeated itself.</summary>
public sealed class RunawayOutputException(string message) : Exception(message);

/// <summary>What the notes may draw: Mermaid flowcharts only (every engine, and all a small local model does
/// well), or SVG drawings too, for what's spatial (the CLI engines, which write SVG that holds together), or
/// nothing at all: <see cref="None"/> is for notes whose diagrams a separate pass designs (<see cref="DiagramDesign"/>),
/// or whose student turned diagrams off.</summary>
public enum Drawings { Flowcharts, FlowchartsAndSvg, None }

/// <summary>
/// Write study notes from a lecture's transcript with the model you pick (a local Ollama model here). Transcripts
/// longer than the model's context are summarized in parts, then merged.
/// </summary>
public static partial class Summarize
{
    public const double CharsPerToken = 3.5; // rough, for English speech
    // Below this (a couple of minutes of speech) there's too little to fill the notes: small models then pad and
    // loop. Such lectures keep their transcript without study notes.
    public const int MinTranscriptChars = 1500;
    // About what a second of a lecture makes of transcript (its words, and each line's time): what turns the fewest
    // characters into a length of speech a student can be told.
    public const double TranscriptCharsPerSecond = 16;
    // Good notes are well under 2,000 tokens. Without a cap, a small model that starts repeating itself never
    // stops: Ollama keeps shifting its context and generating (39,000 tokens seen, from llama3.2:3b).
    public const int MaxNotesTokens = 4096;

    // .ReplaceLineEndings: on Windows, git checks this file out with "\r\n", which would change the prompts.
    public static readonly string Structure = """
        Use exactly this structure, and skip any section the lecture has nothing for:

        ## Summary
        Two to four sentences: what the lecture covered and how it fits the course.

        ## Key points
        Bullets: the ideas to remember, each in one or two sentences, the way the lecturer explained them.

        ## Definitions
        Bullets: the bold term, a colon, then what it means in one sentence.

        ## Details and examples
        Worked examples, derivations, formulas and calculations, code, and demonstrations, in the order they were taught.

        ## Announcements
        Deadlines, exams, assignments, and readings, with dates exactly as said.

        ## Questions to review
        Three to five numbered questions a student should be able to answer after this lecture.
        """.ReplaceLineEndings("\n");

    /// <summary>The notes' shape for a library that isn't for school (work, research, creative, personal): what was
    /// decided and who does what come first, instead of study material.</summary>
    public static readonly string MeetingStructure = """
        Use exactly this structure, and skip any section the recording has nothing for:

        ## Summary
        Two to four sentences: what this was, who was in it when that's clear, and what came of it.

        ## Decisions
        Bullets: each thing decided or agreed, in one sentence, with the reason when one was given. Not what was only suggested.

        ## Action items
        A checklist: "- [ ] who: what, by when", exactly as said; "someone" when no one was named. Everything anyone said they would do or was asked to do, however briefly.

        ## Discussion
        The main points and ideas, grouped under short bold labels, with the reasons and numbers given.

        ## Open questions
        Bullets: what was left unanswered, put off, or suggested and not agreed.
        """.ReplaceLineEndings("\n");

    /// <summary>A notes prompt made for meetings and talks rather than lectures (<see cref="Config.IsMeeting"/>).</summary>
    public static string ForMeetings(string prompt) => prompt
        .Replace(Structure, MeetingStructure)
        .Replace(AroundTyped, MeetingAroundTyped)
        .Replace("with no preamble.\n\nLecture: ", "with no preamble.\n\nRecording: ")
        .Replace("- Write in the language of the lecture.", "- Write in the language it was spoken in. It isn't a lecture: never call it one, or the people in it students.")
        .Replace("every concept, definition, example, formula, and announcement, in order", "every decision, action item, reason, number, name and open question, in order")
        .Replace("Merge them into one set of study notes", "Merge them into one set of notes")
        .Replace("The student's own notes, typed during the lecture (", "Their own notes, typed while it was recorded (")
        .Replace("You are an expert note-taker for university lectures. Write study notes for this lecture", "You are an expert note-taker for meetings, talks and conversations. Write clear, useful notes for this recording")
        .Replace("You are an expert note-taker for university lectures.", "You are an expert note-taker for meetings, talks and conversations.")
        .Replace("Rewrite them as study notes.", "Rewrite them as clear, useful notes.")
        .Replace("of a lecture transcript", "of a recording's transcript")
        .Replace("one lecture", "one recording");

    /// <summary>The notes' shape for a recording that may be either: one in no folder yet (notes are written before it's
    /// sorted), or in a class, where a group project's or a club's meetings land too. What was said decides.</summary>
    public static readonly string EitherStructure =
        "First decide, from what is said, which of the two this is. A lecture, class or talk, where someone teaches or presents a subject: use the first structure. "
        + "A meeting, call, interview or work session, where people plan, report or agree on things to do: use the second, and never call it a lecture or the people in it students. "
        + "Use one structure only, never a mix, and don't say which you picked.\n\n"
        + "THE FIRST, FOR A LECTURE. " + Structure + "\n\nTHE SECOND, FOR A MEETING. " + MeetingStructure;

    /// <summary>A notes prompt for a recording nobody has said is a lecture or a meeting (<see cref="EitherStructure"/>).</summary>
    public static string ForEither(string prompt) => prompt
        .Replace(Structure, EitherStructure)
        .Replace(AroundTyped, AroundTyped + "\n- If it was a meeting, call or work session rather than a lecture, never call it a lecture, and in place of the questions to review end with "
            + MeetingEnding)
        .Replace("every concept, definition, example, formula, and announcement, in order",
            "every concept, definition, example, formula, and announcement (in a meeting: every decision, action item, reason, name and open question), in order");

    /// <summary>The sections a meeting's notes end with when they're written round what was typed.</summary>
    const string MeetingEnding = "\"## Decisions\" (bullets: each thing agreed), \"## Action items\" (a checklist: \"- [ ] who: what, by when\", exactly as said; \"someone\" when no one was named) "
        + "and \"## Open questions\" (bullets: what was left unanswered, put off, or suggested and not agreed). Leave out any with nothing for it.";

    /// <summary>The notes' shape when the student typed notes of their own while the lecture recorded: their lines
    /// are the outline, kept word for word, in the Markdown they typed them in (bold, checkboxes, numbered lines, how
    /// their bullets nest) and marked as theirs (==like this==, which reads as a highlighter's mark in any Markdown
    /// app), with what the lecture said added round them.</summary>
    public static readonly string AroundTyped = """
        The student typed their own notes during the lecture, in Markdown. Write the study notes around them, in this shape:

        ## Summary
        Two to four sentences: what the lecture covered and how it fits the course.

        Then the student's notes, as the outline of everything after the summary:
        - Keep every line the student typed, word for word and in the order they typed it, with their formatting exactly as they typed it: their **bold**, *italics*, `code`, ~~strikethrough~~, [links](address) and $maths$ stay just as they are.
        - A line they typed as a heading stays a heading, one level down (# as ##, ## as ###, ### as ####). A numbered line of theirs stays numbered, a checkbox stays a checkbox (- [ ] or - [x], ticked as they left it), a quote stays a quote, and their bullets keep their nesting. Every other line of theirs starts a bullet of its own.
        - Wrap each thing the student typed in double equals signs, ==exactly as they typed it==, and wrap nothing else in them: those marks are how the student's words are told from yours. Their formatting goes inside the marks (==**Mitosis**: cell division==); a heading's #s, a bullet's -, a number and a checkbox stay outside them (## ==Cell division==, - [ ] ==Read chapter 3==).
        - A block of code the student typed (from a ``` line to the next) and a --- rule of theirs stay exactly as they typed them, with no marks.
        - After a line of the student's, on the same bullet, add what the lecture said about it, in a sentence or two.
        - Where the lecture covered something that matters and the student wrote nothing, add bullets of your own, and sections under headings of your own, in the order it was taught.
        - If the lecture has enough for them, end with "## Questions to review": three to five numbered questions.
        """.ReplaceLineEndings("\n");

    /// <summary><see cref="AroundTyped"/> for a meeting: the same lines kept, round what was said and agreed.</summary>
    public static readonly string MeetingAroundTyped = AroundTyped
        .Replace("The student typed their own notes during the lecture, in Markdown. Write the study notes around them", "The person recording typed their own notes during the meeting, in Markdown. Write the notes around them")
        .Replace("what the lecture covered and how it fits the course.", "what this was, who was in it when that's clear, and what came of it.")
        .Replace("- If the lecture has enough for them, end with \"## Questions to review\": three to five numbered questions.",
            "- End with " + MeetingEnding)
        .Replace("what the lecture said about it", "what was said about it")
        .Replace("Where the lecture covered something that matters and the student wrote nothing", "Where something that matters came up and they wrote nothing")
        .Replace("in the order it was taught", "in the order it came up")
        .Replace("the student's", "their").Replace("the student typed", "they typed");

    /// <summary>The marks round what the student typed, in the notes: Markdown's own "highlight".</summary>
    public const string Mark = "==";

    public static readonly string Rules = """
        Rules:
        - Use only what is in the transcript. Never invent facts, dates, or examples.
        - The transcript comes from speech recognition: fix obvious mis-hearings of technical terms, and skip filler, small talk, and audio problems.
        - Write every formula in LaTeX ($...$ or $$...$$).
        - Keep any formula and any ```mermaid or ```svg block you are given exactly as it is.
        - Write in the language of the lecture. Output Markdown only, with no preamble.
        """.ReplaceLineEndings("\n");

    /// <summary>The dose calculation the notes are shown, as the form a worked calculation takes.</summary>
    public const string DoseExample =
        @"$$\text{Volume} = \frac{\text{Desired}}{\text{Have}} \times \text{Quantity} = \frac{500\ \text{mg}}{250\ \text{mg}} \times 5\ \text{mL} = 10\ \text{mL}$$";

    /// <summary>The flowchart the notes are shown: blood flow through the heart, a cycle, coloured by what the colour
    /// means (oxygen-poor blue, oxygen-rich red), its valves on the arrows. It parses, and draws as a ring.</summary>
    public static readonly string MermaidExample = """
        flowchart LR
        RA["Right atrium"]:::blue -->|tricuspid valve| RV["Right ventricle"]:::blue -->|pulmonary valve| Lungs(("Lungs"))
        Lungs --> LA["Left atrium"]:::red -->|mitral valve| LV["Left ventricle"]:::red -->|aortic valve| Body(("Body"))
        Body --> RA
        """.ReplaceLineEndings("\n");

    /// <summary>The drawing the CLI engines are shown: the forces on a block on a slope, in the palette, every part
    /// labelled, its arrows ending in markers. It passes <see cref="SafeSvg"/> untouched but for its colours.</summary>
    public static readonly string SvgExample = """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 640 280" font-size="14" fill="#1D1D1F">
        <title>Forces on a block on a slope</title>
        <defs>
        <marker id="red" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="4" markerHeight="4" orient="auto"><path d="M0 0L10 5L0 10z" fill="#D93025"/></marker>
        <marker id="green" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="4" markerHeight="4" orient="auto"><path d="M0 0L10 5L0 10z" fill="#188038"/></marker>
        <marker id="amber" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="4" markerHeight="4" orient="auto"><path d="M0 0L10 5L0 10z" fill="#E37400"/></marker>
        </defs>
        <polygon points="60,260 580,260 580,40" fill="none" stroke="#1D1D1F" stroke-width="2"/>
        <path d="M124 260A64 64 0 0 0 119 235" fill="none" stroke="#6E6E73" stroke-width="1.5"/><text x="134" y="252" fill="#6E6E73">θ</text>
        <rect x="-48" y="-60" width="96" height="60" rx="4" transform="translate(294 161) rotate(-22.9)" fill="#E8F0FE" stroke="#1A73E8" stroke-width="2"/>
        <line x1="282" y1="133" x2="282" y2="233" stroke="#D93025" stroke-width="2.5" marker-end="url(#red)"/><text x="292" y="228" fill="#D93025">weight mg</text>
        <line x1="282" y1="133" x2="243" y2="41" stroke="#188038" stroke-width="2.5" marker-end="url(#green)"/><text x="234" y="32" text-anchor="end" fill="#188038">normal force N</text>
        <line x1="282" y1="133" x2="374" y2="94" stroke="#E37400" stroke-width="2.5" marker-end="url(#amber)"/><text x="384" y="92" fill="#E37400">friction f</text>
        </svg>
        """.ReplaceLineEndings("\n");

    /// <summary>How every formula is written, up to the worked dose that shows the form.</summary>
    const string FormulasBrief = @"Formulas: write every formula, equation, unit conversion and calculation in LaTeX: $...$ inside a sentence, and $$...$$ on a line of its own for one worth seeing alone. Use \frac, \times, \cdot, ^ and _, \text{...} for words and units, and \mathrm{H_2O} for chemistry. Work calculations step by step, for example a dose:";

    /// <summary>What an SVG drawing may be: its size, its words, its arrows and the palette the app recolours. The
    /// notes' own brief and the diagram designer's (<see cref="DiagramDesign"/>) both say it.</summary>
    public static readonly string SvgRules = """viewBox="0 0 640 H" with H at most 480, no width or height, text 13 to 15 units and at least 16 from the edges, every part labelled, arrows with a <marker>. Colours only from: #1D1D1F (lines and text), #6E6E73 (secondary text), #C7C7CC (light lines), #FFFFFF (paper), and the stroke/fill pairs red #D93025/#FCE8E6, blue #1A73E8/#E8F0FE, green #188038/#E6F4EA, amber #E37400/#FEF7E0, purple #8E24AA/#F3E8FD; the app recolours them for dark mode. No scripts, images, links, fonts, CSS or foreignObject.""";

    /// <summary>
    /// What the notes are told about formulas and diagrams: LaTeX for every formula, with a worked dose as the form;
    /// a diagram only where a picture makes the lecture clearer, said again in words, drawn as a Mermaid flowchart
    /// (and, for <see cref="Drawings.FlowchartsAndSvg"/>, as SVG for what's spatial), each with its example. With
    /// <see cref="Drawings.None"/>, no diagram at all: the process is told in words instead.
    /// </summary>
    public static string Drawing(Drawings drawings)
    {
        if (drawings == Drawings.None)
            return (FormulasBrief + "\n" + DoseExample + "\n\n"
                + "Diagrams: draw none: no Mermaid, no SVG and no pictures made of text. Diagrams are designed separately from the transcript and added to these notes afterwards, "
                + "so explain every process, cycle, pathway and structure in words, step by step and in the lecturer's order.\n\n"
                + "The example shows the form only: write only what this lecture teaches.").ReplaceLineEndings("\n");
        bool svg = drawings == Drawings.FlowchartsAndSvg;
        string what = svg ? "a process, cycle, pathway, decision rule, hierarchy or structure" : "a process, cycle, pathway, decision rule or hierarchy";
        string examples = "the cardiac cycle, blood flow through the heart, the nursing process, a care or assessment pathway, "
            + "how a drug moves from dose to effect, the cell cycle, " + (svg ? "a call stack, a binary tree, the forces on a block" : "a binary tree");
        string text = $$"""
            {{FormulasBrief}}
            {{DoseExample}}

            Diagrams: when the lecture explains {{what}} that a picture makes clearer ({{examples}}), draw it: at most {{(svg ? "three" : "two")}}, and none for a lecture of facts or discussion. Put each diagram on its own, right after the text it illustrates, never inside a bullet, and follow it with one sentence that says the same in words.
            Draw steps, cycles, pathways, decisions and hierarchies as a Mermaid flowchart:
            ```mermaid
            {{MermaidExample}}
            ```
            A few words per box, in quotes. LR for a sequence, TD for a hierarchy or a decision. A cycle ends with an arrow from its last step back to its first. A decision is a {"Question?"} box with |yes| and |no| on its arrows. Group boxes with subgraph "Title" ... end. Colour a box only when colour means something: :::red, :::blue, :::green, :::amber, :::purple or :::accent (above: oxygen-rich red, oxygen-poor blue). No style, classDef, click or HTML.
            """;
        if (svg)
            text += $$"""

                Other Mermaid kinds are drawn too, when they fit better: stateDiagram-v2 for states and the events between them (an automaton: [*] --> q0, q0 --> q1 : a, class q2 accept), sequenceDiagram for who sends what to whom in order (A->>B: request, B-->>A: reply), timeline for events in order (1857 : event), and mindmap for a topic's themes by indentation.

                Draw something spatial (a labelled structure, a physics setup with its forces, a circuit, the graph of a function, a data structure in memory) as SVG instead, in a ```svg block: {{SvgRules}} For example:
                ```svg
                {{SvgExample}}
                ```
                """;
        text += "\n\nThe examples show the form only: write and draw only what this lecture teaches.";
        return text.ReplaceLineEndings("\n");
    }

    /// <summary>One answer from a local model, its context sized and its output capped. <paramref name="json"/> holds
    /// it to one JSON object (the diagram designer's reply); <paramref name="timeout"/> is how long it may take.</summary>
    public static async Task<string> OllamaGenerateAsync(Config cfg, string model, string prompt, int numCtx,
        HttpClient? http = null, TimeSpan? timeout = null, bool json = false, CancellationToken ct = default)
    {
        int numPredict = Math.Min(MaxNotesTokens, numCtx / 2);
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
            ["stream"] = false,
            ["think"] = false,
            // A mild repeat penalty: stronger ones mangle Markdown, whose bullets legitimately repeat.
            ["options"] = new JsonObject
            {
                ["temperature"] = 0.2, ["num_ctx"] = numCtx, ["num_predict"] = numPredict,
                ["repeat_penalty"] = 1.1, ["repeat_last_n"] = 256,
            },
        };
        if (json) body["format"] = "json";
        // A long lecture on a big model, or a slow computer, takes minutes; fine, this runs in the background.
        // Output is capped, so this only has to cover reading the transcript plus 4,096 tokens.
        var data = await Ollama.PostAsync(cfg.OllamaHost, "/api/chat", body, timeout ?? TimeSpan.FromSeconds(900), http, ct);
        if (Py.AsString(data?["done_reason"]) == "length")
            throw new RunawayOutputException($"{model} kept writing past {numPredict} tokens without finishing "
                + "(small models sometimes loop), so no notes were written from it");
        return Py.AsString(data?["message"]?["content"]) ?? throw new InvalidDataException("Ollama sent no message");
    }

    /// <summary>The same line over and over: a model stuck in a loop, not notes. Only the prose counts: a finished
    /// code block, formula or diagram repeats its lines on purpose (a flowchart's <c>end</c>s, an SVG's shapes).</summary>
    public static bool Repetitive(string text, int times = 5)
    {
        var all = Py.SplitLines(text);
        var inBlock = new bool[all.Count];
        foreach (var b in NoteBlocks.Find(all).Where(b => b.Closed))
            for (int k = b.First; k <= b.Last; k++) inBlock[k] = true;
        var lines = all.Where((_, k) => !inBlock[k]).Select(Py.Strip).Where(l => l.Length >= 12).ToList();
        if (lines.Count == 0) return false;
        var counts = lines.GroupBy(l => l, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count());
        return counts.Values.Max() >= times || (lines.Count >= 20 && counts.Count < lines.Count / 2.0);
    }

    /// <summary>The model's own context length, from Ollama's /api/show.</summary>
    public static async Task<int?> ModelContextAsync(Config cfg, string model)
    {
        try
        {
            var data = await Ollama.PostAsync(cfg.OllamaHost, "/api/show", new JsonObject { ["model"] = model },
                TimeSpan.FromSeconds(10));
            if (data?["model_info"] is JsonObject info)
                foreach (var (key, value) in info)
                    if (key.EndsWith(".context_length", StringComparison.Ordinal) && value is JsonValue v)
                        return v.GetValueKind() == JsonValueKind.Number ? (int)v.GetValue<double>() : int.Parse(Py.Str(v));
        }
        catch (Exception)
        {
            // Ollama not running, an old version, or a model it doesn't know: use our own cap.
        }
        return null;
    }

    public static async Task<int> ContextSizeAsync(Config cfg, string model, ShowFn? show = null)
    {
        int cap = Math.Max(4096, cfg.SummaryMaxContext);
        int? native = await (show ?? ModelContextAsync)(cfg, model);
        return native is int n && n != 0 ? Math.Min(cap, n) : cap;
    }

    /// <summary>Characters of transcript that fit in one call, leaving room for instructions and the answer.</summary>
    public static int TranscriptBudget(int ctx)
    {
        int reserved = Math.Min(4096, ctx / 3);
        return (int)((ctx - reserved) * CharsPerToken);
    }

    public static bool WantsSummary(Meeting m, Config cfg) => NotesOn(cfg) && !TooShort(m);

    /// <summary>The library writes notes for what it's sent: its AI is on, and so is writing notes with it. Both are off
    /// after setup's "No AI for now", when a lecture is filed with its transcript and nothing more.</summary>
    public static bool NotesOn(Config cfg) => cfg.OllamaEnabled && cfg.SummaryEnabled;

    /// <summary>Too little was said for study notes (a transcript under <see cref="MinTranscriptChars"/>, and no notes
    /// of another app's to write them from instead): the lecture keeps its transcript without them, whatever AI the
    /// library has.</summary>
    public static bool TooShort(Meeting m) => Py.Strip(m.Transcript).Length < MinTranscriptChars && !FromNotes(m);

    /// <summary>Why a lecture has no notes written for it, as the library tells the app and the phone
    /// (<see cref="LibraryReader.Lecture"/>'s "no_notes"): it's <see cref="TooShort"/>, or the library writes none
    /// (<see cref="NotesOn"/>).</summary>
    public const string NoNotesShort = "short", NoNotesOff = "off";

    /// <summary>What a student is told of a lecture filed while the library writes no notes; <paramref name="it"/>
    /// names it ("this lecture").</summary>
    public static string NotesOffWords(string it) => $"Notes are off, so your library files {it} without any.";

    /// <summary>About how long someone speaks to fill <see cref="MinTranscriptChars"/>, as a student is told it, to the
    /// half minute: "a minute and a half".</summary>
    public static string MinSpeech
    {
        get
        {
            int halves = Math.Max(1, (int)Math.Round(MinTranscriptChars / TranscriptCharsPerSecond / 30));
            int whole = halves / 2;
            string[] said = ["", "a", "two", "three", "four", "five"];
            string n = whole < said.Length ? said[whole] : whole.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (whole == 0) return "half a minute";
            if (whole == 1) return halves % 2 == 1 ? "a minute and a half" : "a minute";
            return halves % 2 == 1 ? $"{n} and a half minutes" : $"{n} minutes";
        }
    }

    /// <summary>What a student is told of a recording that's <see cref="TooShort"/>: that it is, and how much speech
    /// notes are written from. <paramref name="it"/> names it ("This lecture"); with no name, "Too short for notes: …".</summary>
    public static string TooShortWords(string it = "") =>
        $"{(it.Length > 0 ? $"{it} is too short" : "Too short")} for notes: Syft Notes writes them from about {MinSpeech} of speech.";

    /// <summary>Recorded for at least this long and still not a word written down: the microphone heard nothing, which is
    /// not the same as a short recording.</summary>
    public const double NothingHeardAfter = 30;

    /// <summary>A recording long enough to have speech in it, with none in it (<see cref="TooShort"/> is its other
    /// reason for having no transcript to write notes from). <paramref name="writtenDown"/>: how much of it Whisper has
    /// written down so far, when that is still going on: until all of it is, nothing can be said of what was heard.</summary>
    public static bool HeardNothing(double? seconds, int transcriptChars, double? writtenDown = null) =>
        transcriptChars == 0 && seconds >= NothingHeardAfter && (writtenDown is null || writtenDown >= seconds - 0.01);

    /// <summary>What a student is told of a recording that's <see cref="HeardNothing"/>: how long it ran, and where to
    /// check the microphone. <paramref name="it"/> names it ("This lecture"); there is no microphone picker in the app,
    /// so it's the system's sound settings.</summary>
    public static string NothingHeardWords(string it, double seconds) =>
        $"Nothing was heard. {it} ran {TimedText.Length(seconds)}, but Syft Notes heard no speech. Check that the right microphone is picked in "
        + RecordingWords.SoundInput + ", and that it isn't muted.";

    /// <summary>
    /// Whether a recording that just stopped will have notes written for it, as far as its length and what's been
    /// written down of it so far can tell: false when even fast speech couldn't fill the rest of it to
    /// <see cref="MinTranscriptChars"/>, true when it's there already or slow speech would get it there, null when it
    /// could go either way (a minute or two recorded with nothing written down yet).
    /// </summary>
    public static bool? WillHaveNotes(double seconds, double transcribedSeconds, int transcriptChars)
    {
        double left = Math.Max(0, seconds - transcribedSeconds);
        if (transcriptChars + left * TranscriptCharsPerSecond * 2 < MinTranscriptChars) return false;
        if (transcriptChars + left * TranscriptCharsPerSecond / 2 >= MinTranscriptChars) return true;
        return null;
    }

    /// <summary>The fewest letters of notes a lecture can arrive with, and no transcript, for study notes to be written
    /// from them: under this there's too little to write from, and the notes it came with are its notes.</summary>
    public const int MinArrivedNotesChars = 400;

    /// <summary>A lecture that came with another app's notes and no transcript to speak of (one brought over from
    /// Granola on a plan that keeps the transcript back): its study notes are written from those notes. What the
    /// student typed doesn't count toward it: a short recording they typed notes into is still a recording.</summary>
    public static bool FromNotes(Meeting m) =>
        Py.Strip(m.Transcript).Length < MinTranscriptChars && Py.Strip(m.NotesMarkdown).Length >= MinArrivedNotesChars;

    [GeneratedRegex("<think>.*?</think>", RegexOptions.Singleline)]
    internal static partial Regex Thinking();

    [GeneratedRegex(@"\A```(markdown|md)?\s*\n(.*)\n```\z", RegexOptions.Singleline)]
    private static partial Regex Fenced();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceEnd();

    public static string CleanOutput(string? text)
    {
        string t = Py.Strip(Unwrapped(Py.Strip(Thinking().Replace(text ?? "", ""))));
        if (Repetitive(t))
            throw new RunawayOutputException("the model repeated itself instead of writing notes, so no notes were written from it");
        return t;
    }

    /// <summary>
    /// Notes the model wrapped whole in a fence: a ```markdown one always comes off. A bare one comes off only when it
    /// really wraps the whole note (counting the fences inside it, which open with a word and close bare) and what it
    /// holds isn't a diagram — so a note that merely starts with a diagram or a code block is kept as it is.
    /// </summary>
    internal static string Unwrapped(string t)
    {
        var fence = Fenced().Match(t);
        if (!fence.Success) return t;
        string inner = fence.Groups[2].Value;
        if (fence.Groups[1].Success) return inner;
        if (NoteBlocks.StartsAsDiagram(inner)) return t;
        var lines = NoteBlocks.Lines(t);
        int depth = 0;
        for (int k = 0; k < lines.Length; k++)
        {
            if (NoteBlocks.Fence(lines[k]) is not { Char: '`' } f) continue;
            depth += k == 0 || f.Info.Length > 0 ? 1 : -1;
            if (depth == 0) return k == lines.Length - 1 ? inner : t;
        }
        return t;
    }

    /// <summary>Break one over-long line at sentence ends, then at spaces, then anywhere.</summary>
    internal static List<string> Pieces(string line, int maxChars)
    {
        if (line.Length <= maxChars) return [line];
        var output = new List<string>();
        string cur = "";
        foreach (string s in SentenceEnd().Split(line))
        {
            string sentence = s;
            while (sentence.Length > maxChars)
            {
                int cut = sentence.LastIndexOf(' ', maxChars - 1);
                cut = cut > maxChars / 2 ? cut : maxChars;
                string head = sentence[..cut];
                sentence = Py.LStrip(sentence[cut..]);
                if (cur.Length > 0)
                {
                    output.Add(cur);
                    cur = "";
                }
                output.Add(head);
            }
            if (cur.Length > 0 && cur.Length + 1 + sentence.Length > maxChars)
            {
                output.Add(cur);
                cur = "";
            }
            cur = cur.Length > 0 ? $"{cur} {sentence}" : sentence;
        }
        if (cur.Length > 0) output.Add(cur);
        return output;
    }

    /// <summary>Split on line breaks into parts of at most maxChars.</summary>
    public static List<string> SplitTranscript(string text, int maxChars)
    {
        var parts = new List<string>();
        var cur = new List<string>();
        int size = 0;
        foreach (string raw in Py.SplitLines(text))
        {
            foreach (string line in Pieces(raw, maxChars))
            {
                if (cur.Count > 0 && size + line.Length + 1 > maxChars)
                {
                    parts.Add(string.Join("\n", cur));
                    cur = [];
                    size = 0;
                }
                cur.Add(line);
                size += line.Length + 1;
            }
        }
        if (cur.Count > 0) parts.Add(string.Join("\n", cur));
        return parts.Where(p => Py.Strip(p).Length > 0).ToList();
    }

    internal static string Header(Meeting m)
    {
        var lines = new List<string> { $"Lecture: {m.Title}", $"Date: {Py.Head(m.Date, 10)}" };
        if (m.Folder.Length > 0) lines.Add($"Recorded for: {m.Folder}");
        return string.Join("\n", lines);
    }

    public static string WholePrompt(Meeting m, string transcript, Drawings drawings = Drawings.Flowcharts, string attached = "") =>
        $"{Brief(m, drawings, attached)}\n\nTranscript:\n{transcript}";

    /// <summary>The notes prompt without the transcript: how Syft Notes writes a lecture's notes (its sections, its
    /// diagrams and formulas, the student's typed lines kept and marked as theirs). What an AI app is told before it
    /// writes notes for the library, and what "Copy for your AI" puts before the transcript.</summary>
    public static string Brief(Meeting m, Drawings drawings = Drawings.Flowcharts, string attached = "") =>
        "You are an expert note-taker for university lectures. Write study notes for this lecture "
        + $"from its transcript.\n\n{Shape(m)}\n\n{Drawing(drawings)}\n\n{Rules}\n\n{Header(m)}{TypedPart(m)}{AttachedPart(attached)}{PhotosPart(m)}";

    /// <summary>What the student typed during the lecture, as they typed it (never more than a few pages of it).</summary>
    public static string Typed(Meeting m) => Py.Head(Py.Strip(m.PrivateNotes), MaxTypedChars);

    /// <summary>How much of what the student typed the notes are written round: well past a lecture's worth of typing.</summary>
    public const int MaxTypedChars = 8000;

    /// <summary>The notes' sections: the usual ones, or the student's own outline when they typed one.</summary>
    static string Shape(Meeting m) => Typed(m).Length > 0 ? AroundTyped : Structure;

    /// <summary>What the student typed, under its own heading, for the notes to be written round; nothing when they typed nothing.</summary>
    static string TypedPart(Meeting m) => Typed(m).Length == 0 ? ""
        : "\n\nThe student's own notes, typed during the lecture (keep every line, marked with ==, as told above):\n\n" + Typed(m);

    /// <summary>The rules for a lecture written up from the notes it came with: there's no transcript to check them against.</summary>
    public static readonly string NotesRules = """
        Rules:
        - Use only what is in these notes. Never invent facts, dates, or examples: where the notes say little, the study notes are short, and a section with nothing for it is left out.
        - Write every formula in LaTeX ($...$ or $$...$$).
        - Write in the language of the notes. Output Markdown only, with no preamble.
        """.ReplaceLineEndings("\n");

    /// <summary>Study notes for a lecture that has no transcript, from the notes it came with (the other app's summary
    /// of it), written round what the student typed during it when they typed anything, as a recording's are.</summary>
    public static string NotesPrompt(Meeting m, string notes, string attached = "") =>
        "You are an expert note-taker for university lectures. There is no transcript of this lecture: another app took "
        + "the notes below while it was given. Rewrite them as study notes.\n\n"
        + $"{Shape(m)}\n\n{Drawing(Drawings.None)}\n\n{NotesRules}\n\n{Header(m)}{TypedPart(m)}{AttachedPart(attached)}{PhotosPart(m)}"
        + $"\n\nThe notes it came with:\n{notes}";

    /// <summary>The whiteboard photos: the AI looks at the image files when it has them, else reads the words taken from
    /// them. Each goes into the notes where it was written, as notes; a drawing that won't convert is embedded instead.</summary>
    public static string PhotosPart(Meeting m)
    {
        if (m.Photos.Count == 0) return "";
        var sb = new StringBuilder("\n\nThe student photographed the whiteboard during the lecture. ");
        sb.Append(m.PhotoFiles is null
            ? "Here are the words read from each photo, with the moment in the lecture it was taken:\n\n"
            : "Look at each image (they are attached, and the files are named here; open a file with your file-reading tool if you cannot see it). Each is listed with the moment in the lecture it was taken:\n\n");
        foreach (var p in m.Photos)
        {
            string when = p.Moment.Length > 0 ? $"at {p.Moment}" : "(moment unknown)";
            sb.Append($"- Photo {when}, id {p.Id}");
            if (m.PhotoFiles is not null && m.PhotoFiles.TryGetValue(p.Id, out var file)) sb.Append($", file {file}");
            else if (p.Text.Trim().Length > 0) sb.Append($", words: {Py.Head(Py.Strip(p.Text), 1500)}");
            sb.Append('\n');
        }
        sb.Append("\nFor each photo, put what is on the board into the notes at the point where it was written (by its moment): "
            + "equations as the notes' maths, diagrams as the Mermaid or SVG the notes already draw, lists and tables as Markdown. "
            + "When a drawing doesn't convert well, embed the photo instead with exactly `![Whiteboard at 12:34](attachment:ID)`, "
            + "using the photo's own id and moment.");
        return sb.ToString();
    }

    /// <summary>What the student attached, under its own heading, for the notes to draw on; nothing when there's none.</summary>
    static string AttachedPart(string attached) => attached.Length == 0 ? ""
        : "\n\nThe student attached these to the lecture. Use them to get names, terms, formulas and slide titles right, and to "
          + "cover what the student wrote down, but write the notes from the lecture itself:\n\n" + attached;

    /// <summary>What the student attached gets at most a third of a call's room; the transcript keeps the rest.</summary>
    const int AttachedShare = 3;

    public static string PartPrompt(Meeting m, string part, int i, int n) =>
        $"You are taking notes on part {i} of {n} of a lecture transcript. Write detailed Markdown bullet "
        + "notes for this part only: every concept, definition, example, formula, and announcement, in order. "
        + "They will be merged with the other parts later, so write no introduction or conclusion.\n\n"
        + $"{Rules}\n\n{Header(m)}\n\nTranscript part {i} of {n}:\n{part}";

    public static string CondensePrompt(Meeting m, IReadOnlyList<string> notes)
    {
        string joined = string.Join("\n\n", notes.Select((n, i) => $"### Notes {i + 1}\n{n}"));
        return "Combine these notes on consecutive parts of one lecture into one set of detailed Markdown bullet "
            + $"notes. Remove repetition but keep every distinct fact.\n\n{Rules}\n\n{Header(m)}\n\n{joined}";
    }

    public static string MergePrompt(Meeting m, IReadOnlyList<string> notes, Drawings drawings = Drawings.Flowcharts, string attached = "")
    {
        string joined = string.Join("\n\n", notes.Select((n, i) => $"### Part {i + 1}\n{n}"));
        return "You are an expert note-taker for university lectures. Below are notes on consecutive parts of one "
            + "lecture. Merge them into one set of study notes, removing repetition and keeping every distinct "
            + $"fact.\n\n{Shape(m)}\n\n{Drawing(drawings)}\n\n{Rules}\n\n{Header(m)}{TypedPart(m)}{AttachedPart(attached)}{PhotosPart(m)}\n\n{joined}";
    }

    /// <summary>What a line starts with before its words: a heading's #s, a bullet (and its checkbox), a number, a quote's &gt;.</summary>
    [GeneratedRegex(@"^\s*(?:#{1,6}\s+|[-*+]\s+(?:\[[ xX]\](?:\s+|$))?|\d+[.)]\s+|>\s+)*")]
    private static partial Regex LineLead();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blanks();

    /// <summary>A line whose bullet, checkbox or heading the model put inside the marks ("==- [ ] Read==", "##
    /// ==# Cells=="): it would read as words, not as a checkbox or a heading.</summary>
    [GeneratedRegex(@"^(\s*(?:#{1,6}\s+|[-*+]\s+(?:\[[ xX]\]\s+)?|\d+[.)]\s+|>\s+)*)==((?:#{1,6}\s+|[-*+]\s+(?:\[[ xX]\]\s+)?|\[[ xX]\]\s+|\d+[.)]\s+|>\s+)+)(?=\S)")]
    private static partial Regex LeadInsideMark();

    /// <summary>A code block's ``` line the model put inside the marks ("- ==```=="): the block would read as words.</summary>
    [GeneratedRegex(@"^(\s*(?:[-*+]\s+|\d+[.)]\s+|>\s+)*)==((?:```|~~~)[^=]*?)==\s*$")]
    private static partial Regex MarkedFence();

    [GeneratedRegex(@"^(\s*)==(.*)==\s*$")]
    private static partial Regex MarkedLine();

    /// <summary>
    /// The notes with what the model got wrong about the marks' place put right: a heading's #s, a bullet or a checkbox
    /// that went inside them comes back out in front (a second heading's #s inside a heading are dropped), and a block
    /// of the student's code it marked line by line is a block of code again, unmarked.
    /// </summary>
    static string MarksPlaced(string notes)
    {
        var lines = notes.Split('\n');
        bool fence = false, markedFence = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (MarkedFence().Match(line) is { Success: true } f)
            {
                lines[i] = f.Groups[1].Value + f.Groups[2].Value;
                fence = !fence;
                markedFence = fence;
                continue;
            }
            string t = line.TrimStart();
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = !fence;
                markedFence = false;
                continue;
            }
            if (fence)
            {
                if (markedFence && MarkedLine().Match(line) is { Success: true } code) lines[i] = code.Groups[1].Value + code.Groups[2].Value;
                continue;
            }
            lines[i] = LeadInsideMark().Replace(line, m =>
            {
                string outer = m.Groups[1].Value, inner = m.Groups[2].Value;
                if (outer.Trim().Length == 0) return outer + (inner.StartsWith('[') ? "- " : "") + inner + Mark;
                if (outer.TrimStart().StartsWith('#') && inner.StartsWith('#')) return outer + Mark;
                return outer + inner + Mark;
            });
        }
        return string.Join("\n", lines);
    }

    /// <summary>A pair of marks and what's between them.</summary>
    [GeneratedRegex(@"==(?=\S)(.+?)(?<=\S)==")]
    private static partial Regex Marked();

    [GeneratedRegex(@"\G\[([^\]\n]*)\]\(([^)\n]*)\)")]
    private static partial Regex LinkHere();

    /// <summary>A typed line down to its words: no heading, bullet, checkbox or number in front, no marks, one space
    /// between words. Its formatting is kept: that's how the student typed it.</summary>
    static string Words(string line) => Blanks().Replace(LineLead().Replace(line, "").Replace(Mark, ""), " ").Trim();

    /// <summary>
    /// What some Markdown reads as, without the marks of its formatting: no **, *, _ round words, ~~, ` or ==, a link
    /// as its words without its address; one space between words. With <paramref name="at"/>, where each character
    /// of what's returned is in the Markdown. Two lines that read the same are the same line, however each is
    /// formatted.
    /// </summary>
    public static string Bare(string markdown, List<int>? at = null)
    {
        var bare = new System.Text.StringBuilder();
        at?.Clear();
        int linkTextEnd = -1, linkEnd = -1;
        void Add(char c, int i)
        {
            bare.Append(c);
            at?.Add(i);
        }
        for (int i = 0; i < markdown.Length; i++)
        {
            char c = markdown[i];
            if (i == linkTextEnd)
            {
                // "](address)": the link's words are done.
                i = linkEnd;
                linkTextEnd = -1;
                continue;
            }
            if (c == '\\' && i + 1 < markdown.Length && (char.IsPunctuation(markdown[i + 1]) || char.IsSymbol(markdown[i + 1])))
            {
                Add(markdown[++i], i);
                continue;
            }
            if (c == '[' && linkTextEnd < 0 && LinkHere().Match(markdown, i) is { Success: true } link)
            {
                linkTextEnd = i + 1 + link.Groups[1].Length;
                linkEnd = i + link.Length - 1;
                continue;
            }
            if (c is '*' or '`') continue;
            if (c is '~' or '=' && i + 1 < markdown.Length && markdown[i + 1] == c)
            {
                while (i + 1 < markdown.Length && markdown[i + 1] == c) i++;
                continue;
            }
            // (An underscore inside a word, snake_case, is the word's own.)
            if (c == '_' && !(i > 0 && char.IsLetterOrDigit(markdown[i - 1]) && i + 1 < markdown.Length && char.IsLetterOrDigit(markdown[i + 1]))) continue;
            if (char.IsWhiteSpace(c))
            {
                if (bare.Length > 0 && bare[^1] != ' ') Add(' ', i);
                continue;
            }
            Add(c, i);
        }
        if (bare.Length > 0 && bare[^1] == ' ')
        {
            bare.Length--;
            at?.RemoveAt(at.Count - 1);
        }
        return bare.ToString();
    }

    /// <summary>
    /// What the student typed, in the pieces the notes are checked for: each line of words, with what it started with;
    /// and, kept whole, each block of code (fences and all), formula block, table, and line that's only a formula. A
    /// block is looked for as it is and never marked (marks would break it); a rule is only a rule.
    /// </summary>
    static (List<(string Lead, string Words)> Lines, List<string> Blocks) TypedPieces(string typed)
    {
        var lines = new List<(string, string)>();
        var blocks = new List<string>();
        string[] rows = [.. Py.Strip(typed).Split('\n').Select(r => r.TrimEnd('\r'))];
        static bool Fence(string t) => t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal);
        for (int i = 0; i < rows.Length; i++)
        {
            string line = rows[i], t = line.Trim();
            int end = -1;
            if (Fence(t))
            {
                // To its closing fence (or the end, when it wasn't closed).
                end = i + 1;
                while (end < rows.Length && !Fence(rows[end].Trim())) end++;
                end = Math.Min(end, rows.Length - 1);
            }
            else if (t == "$$")
            {
                end = i + 1;
                while (end < rows.Length && rows[end].Trim() != "$$") end++;
                end = Math.Min(end, rows.Length - 1);
            }
            else if (t.Contains('|') && i + 1 < rows.Length && TableRule().IsMatch(rows[i + 1].Trim()))
            {
                // A table: its header, the row under it, and every row after with a | in it.
                end = i + 1;
                while (end + 1 < rows.Length && rows[end + 1].Contains('|') && rows[end + 1].Trim().Length > 0) end++;
            }
            else if (Formula().IsMatch(t)) end = i;
            if (end >= 0)
            {
                string block = string.Join("\n", rows[i..(end + 1)]);
                if (Squeezed(block).Length > 0 && !blocks.Contains(block)) blocks.Add(block);
                i = end;
                continue;
            }
            if (Rule().IsMatch(t)) continue;
            string words = Words(line);
            if (words.Length > 0 && !lines.Any(l => l.Item2 == words)) lines.Add((LineLead().Match(line).Value.Trim(), words));
        }
        return (lines, blocks);
    }

    /// <summary>The row under a table's header: |---|:--:|.</summary>
    [GeneratedRegex(@"^\|?\s*:?-+:?\s*(?:\|\s*:?-+:?\s*)+\|?$")]
    private static partial Regex TableRule();

    /// <summary>A line that's only a formula: $$…$$ (or $…$).</summary>
    [GeneratedRegex(@"^\${1,2}[^$]+\${1,2}$")]
    private static partial Regex Formula();

    /// <summary>Some Markdown with what doesn't change what it says taken out: spaces, line breaks, a table's |s and
    /// -s, fences and $s, and the student's marks. A block of theirs is in the notes when its squeezed text is in the
    /// notes' squeezed text, however the model indented it, tagged its fence or wrote its formula's delimiters.</summary>
    static string Squeezed(string markdown)
    {
        var kept = new System.Text.StringBuilder(markdown.Length);
        foreach (string row in markdown.Split('\n'))
        {
            string t = row.Trim();
            // A fence line (and its language) and a table's rule say nothing of what's in them.
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal) || TableRule().IsMatch(t)) continue;
            foreach (char c in t.Replace(Mark, ""))
                if (!char.IsWhiteSpace(c) && c is not '|' and not '$') kept.Append(c);
        }
        return kept.ToString();
    }

    [GeneratedRegex(@"^(?:-{3,}|\*{3,}|_{3,})$")]
    private static partial Regex Rule();

    /// <summary>Where the notes' blocks of code are (each from its opening ``` to its closing one): nothing in them is
    /// marked, nor taken for a line the student typed.</summary>
    static List<(int From, int To)> Code(string notes)
    {
        var blocks = new List<(int, int)>();
        int open = -1;
        for (int start = 0; start < notes.Length;)
        {
            int end = notes.IndexOf('\n', start);
            if (end < 0) end = notes.Length;
            string t = notes[start..end].Trim();
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal))
            {
                if (open < 0) open = start;
                else
                {
                    blocks.Add((open, end));
                    open = -1;
                }
            }
            start = end + 1;
        }
        if (open >= 0) blocks.Add((open, notes.Length));
        return blocks;
    }

    static bool InCode(List<(int From, int To)> code, int at) => code.Any(b => at >= b.From && at <= b.To);

    /// <summary>
    /// The notes with every line the student typed in them, marked as theirs and formatted as they typed it, whatever
    /// the model did: a line of theirs it wrote without the marks gets them, one it marked but wrote with other
    /// formatting (or none) gets the student's back, and one it left out altogether is added at the end under "Also in
    /// your notes". Lines are matched by their words, so Markdown's marks (**, *, a link's address) can't hide a line
    /// that's there. The student's own words are never lost to a model that didn't follow its instructions.
    /// </summary>
    public static string KeepTyped(string notes, string typed)
    {
        var (lines, blocks) = TypedPieces(typed);
        if (lines.Count + blocks.Count == 0 || Py.Strip(notes).Length == 0) return notes;
        notes = MarksPlaced(notes);
        var missing = new List<(string Lead, string Words)>();
        foreach (var (lead, line) in lines)
        {
            var code = Code(notes);
            if (notes.Contains(Mark + line + Mark, StringComparison.Ordinal)) continue;
            string bare = Bare(line);
            if (bare.Length == 0) continue;
            // Marked, but formatted otherwise (or not at all): the student's formatting is put back.
            var marked = Marked().Matches(notes).FirstOrDefault(m => !InCode(code, m.Index) && Bare(m.Groups[1].Value) == bare);
            if (marked is not null)
            {
                notes = notes[..marked.Groups[1].Index] + line + notes[(marked.Groups[1].Index + marked.Groups[1].Length)..];
                continue;
            }
            // There as typed, but unmarked (and not inside a longer mark, or a code or maths span): mark its first appearance
            // as whole words ("cell" isn't the start of "cells").
            int at = Whole(notes, line);
            if (at >= 0 && !InCode(code, at))
            {
                if (!InsideMark(notes, at)) notes = notes[..at] + Mark + line + Mark + notes[(at + line.Length)..];
                continue;
            }
            // There in other formatting (or none), unmarked: marked as theirs, in their own formatting.
            if (Unmarked(notes, line, bare, code) is { } found)
            {
                notes = found;
                continue;
            }
            missing.Add((lead, line));
        }
        // A block of code, a formula or a table the model left out goes back whole, as it was typed.
        string squeezed = Squeezed(notes);
        var gone = blocks.Where(b => !squeezed.Contains(Squeezed(b), StringComparison.Ordinal)).ToList();
        if (missing.Count == 0 && gone.Count == 0) return notes;
        var also = new List<string>();
        if (missing.Count > 0) also.Add(string.Join("\n", missing.Select(l => $"{(l.Lead.Contains('[') ? l.Lead : "-")} {Mark}{l.Words}{Mark}")));
        also.AddRange(gone);
        return notes.TrimEnd() + "\n\n## Also in your notes\n" + string.Join("\n\n", also) + "\n";
    }

    /// <summary>Where <paramref name="words"/> first stand in <paramref name="text"/> as whole words (not the start or
    /// end of a longer word), or -1.</summary>
    static int Whole(string text, string words)
    {
        for (int at = text.IndexOf(words, StringComparison.Ordinal); at >= 0; at = text.IndexOf(words, at + 1, StringComparison.Ordinal))
            if (Bounded(text, at, words.Length)) return at;
        return -1;
    }

    /// <summary>[at, at + length) of the text doesn't begin or end in the middle of a word.</summary>
    static bool Bounded(string text, int at, int length) =>
        (at == 0 || !char.IsLetterOrDigit(text[at - 1]) || !char.IsLetterOrDigit(text[at]))
        && (at + length >= text.Length || !char.IsLetterOrDigit(text[at + length]) || !char.IsLetterOrDigit(text[at + length - 1]));

    /// <summary>A line of the notes whose words include <paramref name="bare"/> however they're formatted: the notes
    /// with those words put back as the student typed them (<paramref name="line"/>) and marked, when the formatting
    /// round them allows; as they were when they're inside a mark already, or when formatting runs from inside them to
    /// outside. Null when no line of the notes reads that way.</summary>
    static string? Unmarked(string notes, string line, string bare, List<(int From, int To)> code)
    {
        var at = new List<int>();
        for (int start = 0; start < notes.Length;)
        {
            int end = notes.IndexOf('\n', start);
            if (end < 0) end = notes.Length;
            string here = notes[start..end];
            int found = InCode(code, start) ? -1 : Whole(Bare(here, at), bare);
            if (found >= 0)
            {
                int from = start + at[found], to = start + at[found + bare.Length - 1] + 1;
                if (InsideMark(notes, from)) return notes;
                // The marks of formatting right round the words go inside the student's marks with them, and so do marks
                // the model put round part of them ("**Mitosis**: ==cell division==" becomes one mark round it all).
                int lineStart = start + LineLead().Match(here).Length;
                while (from > lineStart && notes[from - 1] is '*' or '_' or '~' or '`' or '[' or '=') from--;
                while (to < end && notes[to] is '*' or '_' or '~' or '`' or '=') to++;
                if (to < end && notes[to] == ']' && LinkTail(notes, to) is int tail) to = tail;
                // Formatting, or a mark, that starts inside them and ends outside (or the other way) is left alone, the
                // words as the model wrote them: the line is there, and putting marks in would leave a stray ==.
                if (!Balanced(notes[from..to])) return notes;
                return notes[..from] + Mark + line + Mark + notes[to..];
            }
            start = end + 1;
        }
        return null;
    }

    /// <summary>Whether a place in the notes is already between a pair of marks on its line.</summary>
    static bool InsideMark(string notes, int at)
    {
        int lineStart = notes.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
        int marks = 0;
        for (int i = notes.IndexOf(Mark, lineStart, StringComparison.Ordinal); i >= 0 && i < at; i = notes.IndexOf(Mark, i + Mark.Length, StringComparison.Ordinal)) marks++;
        return marks % 2 == 1;
    }

    /// <summary>Where a link's "](address)" ends, from its "]".</summary>
    static int? LinkTail(string notes, int close)
    {
        if (close + 1 >= notes.Length || notes[close + 1] != '(') return null;
        int end = notes.IndexOf(')', close + 1);
        int line = notes.IndexOf('\n', close);
        return end < 0 || (line >= 0 && line < end) ? null : end + 1;
    }

    /// <summary>Every mark in it is closed in it: as many ** as close them, ` as `, ~~ as ~~, == as ==, [ as ].</summary>
    static bool Balanced(string words) =>
        words.Count(c => c == '*') % 2 == 0 && words.Count(c => c == '`') % 2 == 0 && words.Split("~~").Length % 2 == 1
        && words.Split(Mark).Length % 2 == 1 && words.Count(c => c == '[') == words.Count(c => c == ']');

    /// <summary>Our own study notes for a lecture, written from its transcript, drawing what <paramref name="drawings"/>
    /// allows; a diagram that came out broken is sent back once to be fixed (<see cref="RepairDiagramsAsync"/>).</summary>
    public static async Task<string> SummarizeTranscriptAsync(Meeting m, Config cfg, ChatFn? chat = null, ShowFn? show = null,
        Drawings drawings = Drawings.Flowcharts, string also = "")
    {
        chat ??= (c, model, prompt, ctx) => OllamaGenerateAsync(c, model, prompt, ctx);
        // Known to be a meeting: its notes are decisions and action items. Otherwise what was said decides between those
        // and study notes: it may be in no folder yet, or a project's meeting in a class.
        Func<string, string> shaped = cfg.IsMeeting(m) ? ForMeetings : ForEither;
        var asked = chat;
        chat = (c, model, prompt, ctx) => asked(c, model, shaped(prompt), ctx);
        string model = cfg.EffectiveSummaryModel;
        int ctx = await ContextSizeAsync(cfg, model, show);
        int budget = TranscriptBudget(ctx);
        // What the student attached takes part of the room (never more than a third), and the transcript the rest.
        string attached = Attachments.Context(m.Attached, Math.Min(Attachments.MaxContextChars, budget / AttachedShare));
        budget -= attached.Length + Typed(m).Length + PhotosPart(m).Length;
        if (FromNotes(m))
        {
            // No transcript: the notes are written from the ones it came with, which fit in one call (cut to fit if
            // not), round whatever the student typed, which is kept as theirs the way a recording's is.
            string came = Py.Head(Py.Strip(m.NotesMarkdown), Math.Max(0, budget));
            return KeepTyped(CleanOutput(await chat(cfg, model, NotesPrompt(m, came, attached), ctx)), Typed(m));
        }
        string text = Py.Strip(TimedText.Plain(m.Transcript)); // a recording's times would only distract the model
        // A transcript that says who's speaking says what that means, once, before the words (and in each part of a long one).
        string hint = Speakers.HasLabels(text) ? Speakers.NotesHint + "\n\n" : "";
        text = hint + text;
        // What the student typed is in the notes that come back, marked as theirs, whatever the model made of the asking.
        string typed = Typed(m);
        async Task<string> Repaired(string notes) => KeepTyped(await RepairDiagramsAsync(notes, prompt => chat(cfg, model, prompt, ctx)), typed);
        // What else the one call is asked (what the flags were about): only a lecture that fits in one call is.
        if (text.Length <= budget) return await Repaired(CleanOutput(await chat(cfg, model, WholePrompt(m, text, drawings, attached) + also, ctx)));
        var parts = SplitTranscript(text[hint.Length..], budget).Select(part => hint + part).ToList();
        var notes = new List<string>();
        for (int i = 0; i < parts.Count; i++)
            notes.Add(CleanOutput(await chat(cfg, model, PartPrompt(m, parts[i], i + 1, parts.Count), ctx)));
        // Very long lectures: fold pairs of part-notes together until the merge fits in one call.
        while (notes.Count > 1 && notes.Sum(n => n.Length) > budget)
        {
            var folded = new List<string>();
            for (int i = 0; i < notes.Count; i += 2)
                folded.Add(i + 1 < notes.Count ? CleanOutput(await chat(cfg, model, CondensePrompt(m, notes[i..(i + 2)]), ctx)) : notes[i]);
            notes = folded;
        }
        return await Repaired(CleanOutput(await chat(cfg, model, MergePrompt(m, notes, drawings, attached), ctx)));
    }

    /// <summary>How many broken diagrams one note sends back to be fixed.</summary>
    public const int MaxDiagramRepairs = 2;

    /// <summary>
    /// One repair round for the diagrams a note drew: each ```mermaid flowchart that doesn't parse and each ```svg
    /// drawing that can't be made safe (at most <see cref="MaxDiagramRepairs"/>) goes back to the same engine once,
    /// with what's wrong, and is replaced only by a reply that parses or cleans. Never throws (but for cancelling),
    /// never fails the notes: a diagram still broken after this shows its source in the note.
    /// </summary>
    public static async Task<string> RepairDiagramsAsync(string notes, Func<string, Task<string>> ask)
    {
        var lines = NoteBlocks.Lines(notes).ToList();
        // A fence never closed may have swallowed the rest of the note: replacing it could lose that, so it stays.
        var broken = NoteBlocks.Find(lines).Where(b => b.IsDiagram && b.Closed).Select(b => (Block: b, Why: DiagramProblem(b.Kind, b.Text)))
            .Where(x => x.Why is not null).Take(MaxDiagramRepairs).ToList();
        if (broken.Count == 0) return notes;
        var fixes = new List<(NoteBlock Block, string Text)>();
        foreach (var (block, why) in broken)
        {
            bool svg = block.Kind == NoteBlockKind.Svg, plot = block.Kind == NoteBlockKind.Plot;
            string what = svg ? "SVG drawing" : plot ? "plot" : NoteBlocks.StartsAsFlowchart(block.Text) ? "Mermaid flowchart" : "Mermaid diagram";
            string prompt = $"This {what} has a problem: {why!.TrimEnd('.')}. " + (plot ? PlotDesign.Reference + "\n\n" : "")
                + $"Reply with only the corrected block.\n\n```{Fence(block.Kind)}\n{block.Text}\n```";
            try
            {
                if (Corrected(await ask(prompt), block.Kind) is { } text) fixes.Add((block, text));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The engine couldn't answer: the note keeps its diagram as written, and shows its source.
            }
        }
        foreach (var (block, text) in fixes.OrderByDescending(f => f.Block.First))
        {
            string first = lines[block.First], indent = first[..(first.Length - first.TrimStart().Length)];
            var fresh = new List<string> { indent + "```" + Fence(block.Kind) };
            fresh.AddRange(text.Split('\n').Select(l => l.Length == 0 ? l : indent + l));
            fresh.Add(indent + "```");
            lines.RemoveRange(block.First, block.Last - block.First + 1);
            lines.InsertRange(block.First, fresh);
        }
        return string.Join("\n", lines);
    }

    /// <summary>The fence a diagram of this kind is written in: ```svg, ```plot or ```mermaid.</summary>
    public static string Fence(NoteBlockKind kind) => kind switch
    {
        NoteBlockKind.Svg => "svg",
        NoteBlockKind.Plot => "plot",
        _ => "mermaid",
    };

    /// <summary>Why a diagram can't be drawn, in plain English, or null when it can.</summary>
    public static string? DiagramProblem(NoteBlockKind kind, string text)
    {
        if (kind == NoteBlockKind.Svg) return SafeSvg.Clean(text).Problem;
        if (kind == NoteBlockKind.Plot) return Plot.Problem(text);
        try
        {
            Flowchart.Parse(text);
            return null;
        }
        catch (MermaidException e)
        {
            return e.Message;
        }
    }

    /// <summary>The diagram in a repair's reply (fenced or not), when it's now one that can be drawn.</summary>
    static string? Corrected(string reply, NoteBlockKind kind)
    {
        string t = Py.Strip(Thinking().Replace(reply ?? "", ""));
        string candidate = NoteBlocks.Find(t).FirstOrDefault(b => b.Kind == kind)?.Text
            ?? (NoteBlocks.StartsAsDiagram(t) || (kind == NoteBlockKind.Plot && Plot.Problem(t) is null) ? t : "");
        candidate = candidate.Trim('\n', '\r');
        return candidate.Trim().Length > 0 && DiagramProblem(kind, candidate) is null ? candidate : null;
    }
}
