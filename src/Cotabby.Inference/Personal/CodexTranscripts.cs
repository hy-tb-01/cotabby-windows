using System.Globalization;
using System.Text;
using System.Text.Json;
using static Cotabby.Inference.Personal.PersonalContextBuilder;

namespace Cotabby.Inference.Personal;

/// <summary>
/// Codex keeps one rollout per session under <c>~/.codex/sessions/yyyy/MM/dd</c>. Only sessions of
/// the Codex app count: <c>codex exec</c> runs and subagents are scripts, not the person typing.
/// Session names live in <c>session_index.jsonl</c>.
/// </summary>
internal static class CodexTranscripts
{
    private const string DesktopOriginator = "Codex Desktop";
    private static readonly string[] RequestMarkers = ["## My request for Codex:", "## My request:"];

    public static IEnumerable<Transcript> Recent(string root, string index, DateTime since, IReadOnlyList<string> work, int limit)
    {
        var titles = Titles(index);
        int taken = 0;
        foreach (var file in Files(root, since))
        {
            if (taken >= limit) yield break;
            Transcript? t;
            try
            {
                t = Read(file, titles, work);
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

    /// <summary>The conversation in the Codex window: its name matches, or else the newest one.</summary>
    public static Transcript? Open(string root, string index, string windowTitle, IReadOnlyList<string> work)
    {
        var titles = Titles(index);
        Transcript? newest = null;
        // Most rollouts are codex exec runs, which Read turns down after their first line, so the
        // count that matters is of the app's own sessions, not of files.
        int seen = 0;
        foreach (var file in Files(root, DateTime.UtcNow - TimeSpan.FromDays(14)))
        {
            if (seen >= 20) break;
            Transcript? t;
            try
            {
                t = Read(file, titles, work);
            }
            catch (IOException)
            {
                continue;
            }
            if (t is null) continue;
            seen++;
            if (windowTitle.Length > 0 && TitlesMatch(t.Title, windowTitle)) return t;
            newest ??= t;
        }
        // A window that names its conversation gets that one or none: the newest file is then
        // another session, often one running in the background, and mixing it in misleads.
        return windowTitle.Length > 0 ? null : newest;
    }

    /// <summary>Rollouts newest first, walking only the day folders since <paramref name="since"/>.</summary>
    private static IEnumerable<string> Files(string root, DateTime since)
    {
        if (!Directory.Exists(root)) return [];
        var found = new List<(string Path, DateTime At)>();
        for (var day = DateTime.Now.Date; day >= since.ToLocalTime().Date.AddDays(-1); day = day.AddDays(-1))
        {
            string dir = Path.Combine(root, day.ToString("yyyy", CultureInfo.InvariantCulture),
                day.ToString("MM", CultureInfo.InvariantCulture), day.ToString("dd", CultureInfo.InvariantCulture));
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "rollout-*.jsonl"))
            {
                var at = WriteTime(file);
                if (at >= since) found.Add((file, at));
            }
        }
        return found.OrderByDescending(f => f.At).Select(f => f.Path);
    }

    internal static Dictionary<string, string> Titles(string index)
    {
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(index)) return titles;
        try
        {
            using var stream = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    string id = Str(doc.RootElement, "id"), name = Str(doc.RootElement, "thread_name");
                    if (id.Length > 0 && name.Length > 0) titles[id] = name;
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        return titles;
    }

    /// <summary>
    /// The person's requests and the agent's messages of a Codex app session. Null for any other
    /// kind of session. One whose folder is work is marked so.
    /// </summary>
    public static Transcript? Read(string file, IReadOnlyDictionary<string, string> titles, IReadOnlyList<string> work)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (reader.ReadLine() is not { } first) return null;
        string id;
        bool isWork;
        using (var meta = JsonDocument.Parse(first))
        {
            var root = meta.RootElement;
            if (Str(root, "type") != "session_meta" || !root.TryGetProperty("payload", out var p)) return null;
            // A subagent's source is an object; the app's own sessions name their client.
            if (Str(p, "originator") != DesktopOriginator || !p.TryGetProperty("source", out var source)
                || source.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            isWork = IsWork(Str(p, "cwd"), work);
            id = Str(p, "id");
        }

        var turns = new List<Turn>();
        while (reader.ReadLine() is { } line)
        {
            // Most lines are tool traffic; only finished items carry the conversation.
            if (!line.Contains("\"item_completed\"", StringComparison.Ordinal)) continue;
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
                if (!doc.RootElement.TryGetProperty("payload", out var p) || Str(p, "type") != "item_completed"
                    || !p.TryGetProperty("item", out var item))
                {
                    continue;
                }
                string kind = Str(item, "type");
                if (kind == "UserMessage")
                {
                    string text = Request(ContentText(item));
                    if (text.Length > 0) turns.Add(new Turn(false, text));
                }
                else if (kind == "AgentMessage")
                {
                    string text = ContentText(item);
                    if (text.Length == 0) continue;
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
        if (!turns.Any(t => !t.FromAssistant)) return null;
        return new Transcript(turns, titles.TryGetValue(id, out var title) ? title : "", WriteTime(file), isWork);
    }

    private static string ContentText(JsonElement item)
    {
        if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return "";
        return string.Join("\n", content.EnumerateArray()
            .Where(b => b.ValueKind == JsonValueKind.Object && Str(b, "type") is "text" or "Text")
            .Select(b => Str(b, "text"))).Trim();
    }

    /// <summary>
    /// The person's own words of a user message. The app puts attached files and other notes
    /// first and the typed request after a heading.
    /// </summary>
    internal static string Request(string text)
    {
        foreach (var marker in RequestMarkers)
        {
            int at = text.LastIndexOf(marker, StringComparison.Ordinal);
            if (at >= 0) return text[(at + marker.Length)..].Trim();
        }
        text = text.Trim();
        return text.StartsWith('<') || text.StartsWith("# ", StringComparison.Ordinal) ? "" : text;
    }
}
