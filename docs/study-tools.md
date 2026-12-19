# The study tools

Recipes, the exam flags, Review, exam prep and Listen. Everything they keep is on the library, so the
laptop, the phone and Claude see the same cards, prep and listens. The app reaches them through the
library's API with the laptop's key, like everything else.

## Recipes

`engine/src/StudyStash.Core/Ai/Recipes.cs`. A recipe is a question kept to ask again: `/study-guide`
is asked as the recipe's whole prompt. The library expands it in `AiJobs.AskAsync`, before the AI sees
it, so the phone, the web app and the quick panel get recipes without knowing about them, and the chat
keeps what was typed. Anything typed after the slash word goes with it as the student's own words.

The app calls them **Prompts**. One asked about a single recording is given all of it, not the passages that
match best as a question is (`LibraryReader.WholeReading`); one longer than the AI reads at once is read in parts first.

Syft Notes has fourteen of its own (`Recipes.BuiltIns`): seven for lectures, five for meetings (`For`) and two for either. A student's own are kept in `recipes.json` in the
library's home, and one with the same name as a built-in is used in its place.

| | |
|---|---|
| `GET /api/v2/ai/recipes` | every recipe, the student's own first |
| `POST /api/v2/ai/recipes` `{name, prompt, was}` | keeps one (its id is its name, lower case, with dashes); `was` is the id of the one it changes |
| `DELETE /api/v2/ai/recipes/{id}` | deletes one of the student's own; a built-in can't be |

## The exam flags

`engine/src/StudyStash.Core/ExamHints.cs`. The sentences in a transcript where the lecturer says
what's on the exam, found by what was said, with no AI: "on the midterm", "make sure you know", "write
this down", "I'll ask you this", "fair game", and "will be on it" just after an exam was named. The
same said the other way ("won't be on the exam", "you don't need to memorise") is marked `not`. A
lecture's page lists them over its notes; Review's cards, exam prep and Listen are all told them. Only a lecture in
one of the student's classes has them (`Config.IsClass`): a meeting in a folder of their own (Clubs, Work) or an
unsorted recording has none.

`GET /api/v2/lectures/{id}/exam-flags` gives them as `[{at, said, not, moment}]`.

## Review

`engine/src/StudyStash.Core/Study/Review.cs`. Flashcards in `review.json`, each with its lecture,
the moment it was taught, and its place in its schedule. `Review.Next` is SM-2 as Anki uses it:

- A card not learned yet (new, or forgotten): Again comes back in ten minutes (and round again before
  the session ends), Hard or Good tomorrow, Easy in four days.
- A learned card: Again forgets it (back to learning, ease down 0.2); Hard is the gap times 1.2 (ease
  down 0.15); Good is the gap times its ease; Easy is that times 1.3 (ease up 0.15).
- Gaps are whole days, at most a year, and ease never drops under 1.3. Twenty new cards a day at most.

Cards come from a lecture's notes (`StudyMaterial.MakeCardsAsync`, the library's Ask AI, twelve at a
time, one for everything flagged for the exam and none for what won't be), from a practice test's
missed questions, or typed in. A lecture's questions are never added twice. A lecture deleted for good
takes its cards with it.

| | |
|---|---|
| `GET /api/v2/review?class=&limit=` | `{counts: {due, new, total, today}, due: [cards]}` |
| `GET /api/v2/review/lectures/{id}` | a lecture's cards |
| `POST /api/v2/review/lectures/{id}` `{more}` | the AI writes its cards (more only if asked, once it has some) |
| `POST /api/v2/review/cards` `{lecture, front, back, at, from}` | adds one |
| `POST /api/v2/review/cards/{id}/grade` `{grade}` | `again`, `hard`, `good` or `easy` |
| `POST /api/v2/review/cards/{id}` `{front, back}` | changes its words |
| `DELETE /api/v2/review/cards/{id}` | deletes it |

## Exam prep

`engine/src/StudyStash.Core/Study/ExamPrep.cs`. The exams coming up are Canvas's assignments and the
calendar's events in the next 60 days whose names say exam, midterm, final, test, quiz or prelim (not a
final project, quiz solutions or an exam review session). A prep covers the class's lectures since the
exam before it (by date, from the same two sources), up to the exam, at most sixteen. The AI writes a
study guide in Markdown (what the lecturer said to know first, then a section a topic, then "Check
yourself") and a practice test of twelve questions, multiple choice and short answer, each with why and
the lecture and moment it comes from. Questions that don't make sense (a right answer that isn't one of
the choices) are left out. Kept in `exam-prep/<id>.json`, with each go at the test.

| | |
|---|---|
| `GET /api/v2/exam-prep` | `{upcoming: [exams], preps: [summaries]}` |
| `POST /api/v2/exam-prep` `{class, title, when}` | writes a prep |
| `GET /api/v2/exam-prep/{id}` | one, whole |
| `POST /api/v2/exam-prep/{id}/attempt` `{marks, review_missed}` | keeps a go; the missed questions go into Review |
| `DELETE /api/v2/exam-prep/{id}` | deletes it |

## Listen

`engine/src/StudyStash.Core/Study/Listen.cs`. The AI writes a script for two voices from the lecture's
notes and exam flags, about five minutes read aloud: a tutor (A) who explains and a classmate (B) who
asks. The library's computer reads it, so only the script's request leaves it: with Kokoro once its
voices are downloaded, with its own voices until then.

### Kokoro

`engine/src/StudyStash.Audio/Kokoro.cs`. [Kokoro-82M](https://huggingface.co/hexgrad/Kokoro-82M) v1.0
(Apache-2.0) through sherpa-onnx (Apache-2.0), the same package Parakeet already runs on, so it works on
the Mac, Windows and Linux builds. A is `af_heart` (speaker 3), B is `am_michael` (16). The download is
sherpa-onnx's 8-bit conversion at a pinned Hugging Face revision, only what English needs: the model
(114 MB), the voices (28 MB), the US lexicon (6 MB), `tokens.txt`, its `LICENSE` and seven of
espeak-ng's files for words the lexicon hasn't got: 149 MB, each file checked against its SHA-256 by
`ModelDownload` (which picks up a stopped download), into `models/kokoro-82m-v1.0-int8`. On an M3 Max
it reads a line in about half the line's length; the full-precision model is twice as quick but 325
MB. It's loaded on the first line of a listen and let go two minutes after the last. Kokoro gives 24 kHz,
resampled to Listen's 22 kHz.

Why not Piper: its voices sound flatter than Kokoro's; the maintained code moved to a GPL-3.0 repo
(`OHF-Voice/piper1-gpl`; the MIT `rhasspy/piper` is archived), and each voice has its own licence,
some only for research. Kokoro is one Apache-2.0 model with both voices in it.

The app hands the library its voices (`Cli.VoicePack`, `KokoroVoices`); a library run by the
`studystash` engine on its own has none to offer and says so. `ListenVoices` (Core) picks the voices a
listen is read with: Kokoro once every file is here, else the computer's; a listen keeps the voices it
started with. The app's `ListenVoicesModel` shows them in Settings → Notes → Listen (title, size,
licence, Download, how far it's got, Remove) and as one line under Listen until they're here.

| | |
|---|---|
| `GET /api/v2/listen/voices` | `{name, state: none, downloading, ready, failed or unavailable, license, about, bytes, done, error, in_use}` |
| `POST /api/v2/listen/voices` | starts the download in the background (409 when the library has none) |
| `DELETE /api/v2/listen/voices` | removes them (409 while they download) |

### The computer's own voices

- **Mac**: `say`, Samantha (or another US or British woman's voice) for A and Daniel (or another man's)
  for B, else its own voice at two speeds.
- **Windows**: System.Speech through Windows PowerShell, its first two English voices.
- **Linux**: `espeak-ng` (or `espeak`), at two pitches. Without it, Listen says to install it.

Each turn is spoken to a WAV, and `Wav.Join` mixes them to one 22 kHz mono WAV with 0.35 s between
turns (any rate or channels in, resampled in straight lines). It's made in the background; the app
looks again every few seconds, then fetches the WAV once and plays it with the same player as a
transcript's moments. Kept in `listen/<lecture>.wav` and `.json` (the script and its length).

| | |
|---|---|
| `GET /api/v2/listen/{id}` | `{state: none, making, ready or failed, script, seconds, error, can_speak}` |
| `POST /api/v2/listen/{id}` | starts making it |
| `GET /api/v2/listen/{id}/audio` | the WAV, once it's ready |
| `DELETE /api/v2/listen/{id}` | deletes it |

## Tests

`RecipesTests`, `ExamHintsTests`, `ReviewTests`, `ExamPrepTests` and `ListenTests` in the Core tests
run the library for real with a scripted AI (`StudyLibrary`); `ListenTests` also has this computer's
own voices speak a line. `ListenVoicesTests` downloads stand-in voices (`FakeVoicePack`) through the
library and checks which voices read each listen, fetches a small stand-in Kokoro from a pretend Hugging
Face, and has Kokoro itself speak when its files are on this computer (in `STUDYSTASH_KOKORO`, or the
default home's models folder). The app's are `AskRecipesTests`, `ExamFlagsTests`, `ReviewPageTests`,
`ExamPrepPageTests` and `ListenPageTests`. (`StudyShots`, which drew each of them in both looks, was removed with
the other picture-only tests.)
