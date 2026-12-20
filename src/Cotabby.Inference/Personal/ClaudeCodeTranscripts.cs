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
            if (t is null || t.Work) continue;
            taken++;
            yield return t;
        }
    }

    /// <summary>The conversation in the Claude app window: its title matches, or else the newest one.</summary>
    public static Transcript? Open(string root, string windowTitle, IReadOnlyList<string> work)
    {
        Transcript? newest = null;
        foreach (var file in Files(root, DateTime.UtcNow - TimeSpan.FromDays(2)).Take(40))
        {
            Transcript? t;
            try
            {
                t = Read(file, work);
            }
            catch (IOException)
            {
                continue;
            }
            if (t is null) continue;
            if (windowTitle.Length > 0 && TitlesMatch(t.Title, windowTitle)) return t;
            newest ??= t;
        }
        // A window that names its conversation gets that one or none: the newest file is then
        // another session, often one running in the background, and mixing it in misleads.
        return windowTitle.Length > 0 ? null : newest;
    }

    private static IEnumerable<string> Files(string root, DateTime since)
    {
        if (!Directory.Exists(root)) return [];
        var found = new List<(string Path, DateTime At)>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            // A folder untouched since then holds nothing newer.
            if (Directory.GetLastWriteTimeUtc(dir) < since) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
            {
                var at = WriteTime(file);
                if (at >= since) found.Add((file, at));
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
                    string text = UserText(root);
                    if (text.Length == 0) continue;
                    owner = true;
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
        text = text.Trim();
        // Tags the app or a hook adds, and interruptions, are not the person's words.
        if (text.Length == 0 || text[0] == '<' || text.StartsWith("[Request interrupted", StringComparison.Ordinal)) return "";
        return SystemTag().Replace(text, "").Trim();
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
