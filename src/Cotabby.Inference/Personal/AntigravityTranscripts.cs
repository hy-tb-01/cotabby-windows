using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using static Cotabby.Inference.Personal.PersonalContextBuilder;

namespace Cotabby.Inference.Personal;

/// <summary>
/// Antigravity stores each conversation as protobuf steps, and also indexes its text for search in
/// <c>conversation_summaries.db</c>: per chunk, the person's text and the agent's text, each with
/// <c>[[step, byte offset], …]</c> marking where every step begins. That index is read here.
/// Conversations started through the CLI are scripts and are left out.
/// </summary>
internal static class AntigravityTranscripts
{
    private const string CliSource = "CORTEX_TRAJECTORY_SOURCE_CLI";

    public static IEnumerable<Transcript> Recent(string db, DateTime since, IReadOnlyList<string> work, int limit)
    {
        if (!File.Exists(db)) return [];
        using var c = Open(db);
        var result = new List<Transcript>();
        foreach (var (id, title, at, isWork) in Conversations(c, since, work, limit))
        {
            // Work conversations never reach the voice samples, which go to every request.
            if (!isWork && Read(c, id, title, at) is { } t) result.Add(t);
        }
        return result;
    }

    /// <summary>The conversation the person touched last.</summary>
    public static Transcript? Open(string db, IReadOnlyList<string> work)
    {
        if (!File.Exists(db)) return null;
        using var c = Open(db);
        foreach (var (id, title, at, isWork) in Conversations(c, DateTime.UtcNow - TimeSpan.FromDays(30), work, 5))
        {
            if (Read(c, id, title, at) is { } t) return t with { Work = isWork };
        }
        return null;
    }

    private static SqliteConnection Open(string db)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = db,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        c.Open();
        return c;
    }

    private static List<(string Id, string Title, DateTime At, bool Work)> Conversations(
        SqliteConnection c, DateTime since, IReadOnlyList<string> work, int limit)
    {
        var found = new List<(string, string, DateTime, bool)>();
        using var cmd = c.CreateCommand();
        cmd.CommandText =
            "select conversation_id, coalesce(title,''), coalesce(workspace_uris,''), last_modified_time " +
            "from conversation_summaries where coalesce(source,'') <> $cli and coalesce(parent_conversation_id,'') = '' " +
            "order by last_modified_time desc limit 200";
        cmd.Parameters.AddWithValue("$cli", CliSource);
        using var r = cmd.ExecuteReader();
        while (r.Read() && found.Count < limit)
        {
            var at = ParseTime(r.IsDBNull(3) ? "" : r.GetString(3));
            if (at < since) break;
            found.Add((r.GetString(0), r.GetString(1), at, IsWork(r.GetString(2), work)));
        }
        return found;
    }

    private static DateTime ParseTime(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t.UtcDateTime
            : DateTime.MinValue;

    private static Transcript? Read(SqliteConnection c, string id, string title, DateTime at)
    {
        var segments = new List<(int Step, bool FromAssistant, string Text)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText =
                "select user_body, agent_body, user_step_byte_offsets, agent_step_byte_offsets " +
                "from conversations_fts where conversation_id = $id and chunk_index >= 0 order by chunk_index";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                segments.AddRange(Split(Text(r, 0), Text(r, 2), fromAssistant: false));
                segments.AddRange(Split(Text(r, 1), Text(r, 3), fromAssistant: true));
            }
        }
        var turns = new List<Turn>();
        foreach (var (_, fromAssistant, text) in segments.OrderBy(s => s.Step).ThenBy(s => s.FromAssistant))
        {
            if (fromAssistant && turns.Count > 0 && turns[^1].FromAssistant)
            {
                turns[^1] = new Turn(true, turns[^1].Text + "\n" + text);
            }
            else
            {
                turns.Add(new Turn(fromAssistant, text));
            }
        }
        return turns.Any(t => !t.FromAssistant) ? new Transcript(turns, title, at) : null;
    }

    private static string Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetValue(i) switch
    {
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        var v => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>Cuts one side's text into its steps. The offsets count UTF-8 bytes.</summary>
    internal static IEnumerable<(int Step, bool FromAssistant, string Text)> Split(string body, string offsets, bool fromAssistant)
    {
        if (body.Length == 0 || offsets.Length == 0) yield break;
        var marks = new List<(int Step, int Offset)>();
        try
        {
            using var doc = JsonDocument.Parse(offsets);
            foreach (var pair in doc.RootElement.EnumerateArray())
            {
                if (pair.GetArrayLength() >= 2) marks.Add((pair[0].GetInt32(), pair[1].GetInt32()));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            yield break;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        for (int i = 0; i < marks.Count; i++)
        {
            int start = Math.Clamp(marks[i].Offset, 0, bytes.Length);
            int end = i + 1 < marks.Count ? Math.Clamp(marks[i + 1].Offset, start, bytes.Length) : bytes.Length;
            string text = Encoding.UTF8.GetString(bytes, start, end - start).Trim();
            if (text.Length > 0) yield return (marks[i].Step, fromAssistant, text);
        }
    }
}
