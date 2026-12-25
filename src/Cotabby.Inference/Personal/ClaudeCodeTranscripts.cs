using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Cotabby.Inference.Personal.PersonalContextBuilder;

namespace Cotabby.Inference.Personal;

/// <summary>
/// Claude Code keeps one JSONL transcript per session under <c>~/.claude/projects/&lt;folder&gt;</c>.
/// Only what the person typed in the Claude app or the CLI counts as theirs; sessions started by a
/// script or the SDK are left out.
/// </summary>
internal static partial class ClaudeCodeTranscripts
{
    private static readonly string[] OwnerEntrypoints = ["claude-desktop", "cli"];

    public static IEnumerable<Transcript> Recent(string root, DateTime since, IReadOnlyList<string> work, int limit)
    {
        int taken = 0;
        foreach (var file in Files(root, since))
        {
            if (taken >= limit) yield break;
            Transcript? t;
            try
            {
                t = Read(file, work);
            }
            catch (IOException)
            {
                continue;
            }
            // Work sessions never reach the voice samples, which go to every request.
            if (t is null || t.Work || !HasWriter(t)) continue;
            taken++;
            yield return t;
        }
    }

    /// <summary>The conversation in the Claude app window: its title matches, or else the newest one.</summary>
    public static Transcript? Open(string root, string windowTitle, IReadOnlyList<string> work)
    {
        Transcript? newest = null;
        // Scheduled runs write hundreds of transcripts a day, so the one on screen can be far down
        // the list. With a title to look for, the others are told apart by theirs alone.
        bool titled = windowTitle.Length > 0;
        foreach (var file in Files(root, DateTime.UtcNow - TimeSpan.FromDays(2)).Take(titled ? 2000 : 40))
        {
            Transcript? t;
            try
            {
                if (titled && !TitlesMatch(TitleOf(file), windowTitle)) continue;
                t = Read(file, work);
            }
            catch (IOException)
            {
                continue;
            }
            if (t is null) continue;
            if (windowTitle.Length > 0 && TitlesMatch(t.Title, windowTitle)) return t;
            if (HasWriter(t)) newest ??= t;
        }
        // A window that names its conversation gets that one or none: the newest file is then
        // another session, often one running in the background, and mixing it in misleads.
        return windowTitle.Length > 0 ? null : newest;
    }

    private static readonly ConcurrentDictionary<string, (DateTime At, string Title)> Titles = new();

    /// <summary>The transcript's current title, read from its end and kept until the file changes.</summary>
    internal static string TitleOf(string file)
    {
        var at = WriteTime(file);
        if (Titles.TryGetValue(file, out var known) && known.At == at) return known.Title;
        string title = LastTitle(file);
        Titles[file] = (at, title);
        return title;
    }

    private static string LastTitle(string file)
    {
        const int chunk = 256 * 1024;
        // Longest title line expected; chunks overlap by it so none is split between two.
        const int overlap = 4096;
        var marker = "{\"type\":\"custom-title\""u8;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[(int)Math.Min(stream.Length, chunk + overlap)];
        for (long end = stream.Length; end > 0; end -= chunk)
        {
            long start = Math.Max(0, end - chunk);
            stream.Position = start;
            int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var text = buffer.AsSpan(0, read);
            while (text.LastIndexOf(marker) is var i and >= 0)
            {
                var line = text[i..];
                int stop = line.IndexOf((byte)'\n');
                try
                {
                    using var doc = JsonDocument.Parse((stop < 0 ? line : line[..stop]).ToArray());
                    return Str(doc.RootElement, "customTitle");
                }
                catch (JsonException)
                {
                    // Still being written: the one before it holds.
                    text = text[..i];
                }
            }
        }
        return "";
    }

    // A scheduled session has none until the person answers it.
    private static bool HasWriter(Transcript t) => t.Turns.Any(turn => !turn.FromAssistant);

    private static IEnumerable<string> Files(string root, DateTime since)
    {
        if (!Directory.Exists(root)) return [];
        var found = new List<(string Path, DateTime At)>();
        foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
        {
            // The folder's own time says nothing: writing to a file in it leaves that time as it was.
            // The listing carries each file's time, so thousands of folders need no call per file.
            foreach (var file in dir.EnumerateFiles("*.jsonl"))
            {
                if (file.LastWriteTimeUtc >= since) found.Add((file.FullName, file.LastWriteTimeUtc));
            }
        }
        return found.OrderByDescending(f => f.At).Select(f => f.Path);
    }

    /// <summary>
    /// What the person typed, and the text of each assistant reply. Null for a session run by a
    /// script or the SDK. One whose folder is work is marked so.
    /// </summary>
    public static Transcript? Read(string file, IReadOnlyList<string> workNames)
    {
        var turns = new List<Turn>();
        string title = "";
        bool owner = false;
        bool work = false;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] != '{') continue;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }
            using (doc)
            {
                var root = doc.RootElement;
                string type = Str(root, "type");
                if (type == "custom-title")
                {
                    title = Str(root, "customTitle");
                    continue;
                }
                if (type is not ("user" or "assistant")) continue;
                if (Bool(root, "isSidechain") || Bool(root, "isMeta")) continue;
                if (!work && Str(root, "cwd") is { Length: > 0 } cwd && IsWork(cwd, workNames)) work = true;

                if (type == "user")
                {
                    if (Str(root, "userType") != "external" || !OwnerEntrypoints.Contains(Str(root, "entrypoint"))) continue;
                    // A session the app started on a schedule is the person's too: they may be typing
                    // their first message in it.
                    owner = true;
                    string text = UserText(root);
                    if (text.Length == 0) continue;
                    turns.Add(new Turn(false, text));
                }
                else
                {
                    string text = AssistantText(root);
                    if (text.Length == 0) continue;
                    // One reply is written as several entries; they read as one turn.
                    if (turns.Count > 0 && turns[^1].FromAssistant)
                    {
                        turns[^1] = new Turn(true, turns[^1].Text + "\n" + text);
                    }
                    else
                    {
                        turns.Add(new Turn(true, text));
                    }
                }
            }
        }
        return owner && turns.Count > 0 ? new Transcript(turns, title, WriteTime(file), work) : null;
    }

    private static string UserText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content)) return "";
        string text = content.ValueKind switch
        {
            JsonValueKind.String => content.GetString() ?? "",
            JsonValueKind.Array => string.Join("\n", content.EnumerateArray()
                .Where(b => b.ValueKind == JsonValueKind.Object && Str(b, "type") == "text")
                .Select(b => Str(b, "text"))),
            _ => "",
        };
        // Tags the app or a hook adds, and interruptions, are not the person's words. A reminder can
        // stand before what they typed, as in a session's first message, so it goes first.
        text = SystemTag().Replace(text, "").Trim();
        if (text.Length == 0 || text[0] == '<' || text.StartsWith("[Request interrupted", StringComparison.Ordinal)) return "";
        return text;
    }

    private static string AssistantText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message)
            || !message.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array)
        {
            return "";
        }
        return string.Join("\n", content.EnumerateArray()
            .Where(b => b.ValueKind == JsonValueKind.Object && Str(b, "type") == "text")
            .Select(b => Str(b, "text"))).Trim();
    }

    [GeneratedRegex(@"<system-reminder>[\s\S]*?</system-reminder>")]
    private static partial Regex SystemTag();
}
