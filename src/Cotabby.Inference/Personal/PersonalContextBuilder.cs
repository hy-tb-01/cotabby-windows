using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cotabby.Core.Context;
using Cotabby.Core.Suggestions;
using Microsoft.Extensions.Logging;

namespace Cotabby.Inference.Personal;

/// <summary>One message of a conversation with an AI agent.</summary>
internal sealed record Turn(bool FromAssistant, string Text);

/// <summary>A conversation the writer held with an agent, oldest turn first.</summary>
/// <param name="Work">The session's folder is listed as work, so it goes only to the work model.</param>
internal sealed record Transcript(IReadOnlyList<Turn> Turns, string Title, DateTime At, bool Work = false);

/// <summary>
/// Where each agent keeps its conversations on this PC, and the scope config: a JSON file whose
/// <c>work</c> array lists folder names whose conversations must never be read. Its path comes
/// from the <c>COTABBY_SCOPE_CONFIG</c> environment variable; with none set, nothing is left out.
/// </summary>
public sealed record PersonalSources(
    string ClaudeProjects,
    string CodexSessions,
    string CodexSessionIndex,
    string AntigravitySummaries,
    string ScopeConfig)
{
    public const string ScopeConfigVariable = "COTABBY_SCOPE_CONFIG";

    public static PersonalSources ForCurrentUser()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new PersonalSources(
            Path.Combine(home, ".claude", "projects"),
            Path.Combine(home, ".codex", "sessions"),
            Path.Combine(home, ".codex", "session_index.jsonl"),
            Path.Combine(home, ".gemini", "antigravity", "conversation_summaries.db"),
            Environment.GetEnvironmentVariable(ScopeConfigVariable) ?? "");
    }
}

/// <summary>
/// Builds the writer's own context for an endpoint request while they type into Claude Code (the
/// Claude app), the Codex app or Antigravity: how they usually write to an agent, how they answer
/// one, and the conversation they are answering now. Other apps get nothing from here and are
/// predicted from the screen text alone. Everything is read from local files, read only.
/// Conversations whose folder is listed as work in the scope config are never read, so they never
/// reach the endpoint.
/// </summary>
public sealed partial class PersonalContextBuilder
{
    internal const string ConversationHeading = "## いまの会話(";
    private const int StyleSamples = 20;
    private const int ReplyPairs = 12;
    private const int HistoryTurns = 14;
    private const int LastAssistantChars = 4000;
    private const int OlderTurnChars = 700;
    private const int MaxSampleChars = 150;
    private const int MaxPairReplyChars = 160;
    private const int PairAssistantTailChars = 260;
    private static readonly TimeSpan CorpusLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CorpusWindow = TimeSpan.FromDays(30);
    private static readonly TimeSpan ConversationLifetime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FreshConversationWait = TimeSpan.FromSeconds(1.5);

    private readonly PersonalSources _sources;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    private Corpus? _corpus;
    private DateTime _corpusBuiltAt = DateTime.MinValue;
    private Task? _corpusLoad;
    private (string Key, DateTime At, Transcript? Conversation) _conversation;
    private Task? _conversationLoad;
    private string _conversationLoadKey = "";

    public PersonalContextBuilder(PersonalSources sources, ILogger logger)
    {
        _sources = sources;
        _logger = logger;
    }

    public static PersonalContextBuilder ForCurrentUser(ILogger logger) => new(PersonalSources.ForCurrentUser(), logger);

    /// <summary>The agent app a process belongs to, or null for any other app.</summary>
    internal static AgentApp? AppOf(string processName) => processName.ToLowerInvariant() switch
    {
        "claude" => AgentApp.ClaudeCode,
        "codex" => AgentApp.Codex,
        "antigravity" => AgentApp.Antigravity,
        _ => null,
    };

    internal enum AgentApp { ClaudeCode, Codex, Antigravity }

    /// <summary>
    /// The context block for a request, or null for an app other than the three agents, and while
    /// nothing is known yet. Never blocks on the disk: what is not loaded yet is left out.
    /// </summary>
    public string? Build(SuggestionRequest request)
    {
        if (AppOf(request.ProcessName) is not { } app) return null;
        var corpus = CurrentCorpus();
        // An empty field is asked for the next message once the conversation has moved on, so it
        // waits briefly for the fresh transcript instead of answering the last one again.
        bool emptyField = string.IsNullOrWhiteSpace(request.Prefix);
        // A summon wants the conversation as it is now, typed text or not.
        var conversation = Conversation(app, request.WindowTitle, waitForFresh: emptyField || request.Forced);
        // With nothing typed, the conversation is all there is to go on.
        if (emptyField && conversation is not { Turns.Count: > 0 }) return null;
        if (corpus is null && conversation is null) return null;

        var sb = new StringBuilder();
        if (corpus is { Samples.Count: > 0 })
        {
            sb.AppendLine("## 書き手の普段の口調サンプル(別の会話での過去の発言。話題は無関係なので口調と長さだけ真似る)");
            foreach (var s in corpus.Samples) sb.Append("- ").AppendLine(s);
            sb.AppendLine();
        }
        if (corpus is { Pairs.Count: > 0 })
        {
            sb.AppendLine("## 過去事例: AIの発言の締め → 書き手の返信(別の会話。反応の仕方だけ参考にし、話題や固有名詞は使わない)");
            foreach (var (a, u) in corpus.Pairs) sb.Append("- AI『…").Append(a).Append("』\n  → 書き手『").Append(u).AppendLine("』");
            sb.AppendLine();
        }
        if (conversation is { Turns.Count: > 0 })
        {
            var turns = conversation.Turns.Count > HistoryTurns
                ? conversation.Turns.Skip(conversation.Turns.Count - HistoryTurns).ToList()
                : conversation.Turns;
            sb.Append(ConversationHeading).Append(AppLabel(app)).AppendLine(")");
            if (conversation.Title.Length > 0) sb.Append("タイトル: ").AppendLine(conversation.Title);
            sb.AppendLine();
            sb.AppendLine("## 直近の会話(古い順)。[書き手]があなたが演じる本人、[アシスタント]は相手のAI");
            int lastAssistant = -1;
            for (int i = 0; i < turns.Count; i++) if (turns[i].FromAssistant) lastAssistant = i;
            for (int i = 0; i < turns.Count; i++)
            {
                var t = turns[i];
                if (i == lastAssistant)
                {
                    sb.AppendLine("[アシスタント](最後の発言)").AppendLine(Quoted(Shorten(t.Text, LastAssistantChars, 0.25)));
                }
                else
                {
                    sb.AppendLine(t.FromAssistant ? "[アシスタント]" : "[書き手]").AppendLine(Quoted(Shorten(t.Text, OlderTurnChars, 1.0 / 3)));
                }
                sb.AppendLine();
            }
            sb.AppendLine((turns[^1].FromAssistant, emptyField) switch
            {
                (true, true) => "→ 入力欄はまだ空。書き手はこれから、この最後のアシスタント発言への返信を打ち始める。",
                (true, false) => "→ 書き手はいま、この最後のアシスタント発言への返信を入力欄に打っている。",
                (false, true) => "→ 入力欄はまだ空。書き手は返信を待たずに、次の発言を打ち始める。",
                _ => "→ 書き手は返信を待たずに、次の発言を入力欄に打っている。",
            });
        }
        // AppendLine writes CRLF on Windows; the prompt keeps the LF the messages use.
        string block = sb.ToString().Replace("\r\n", "\n").TrimEnd();
        return block.Length == 0 ? null : block;
    }

    private static string AppLabel(AgentApp app) => app switch
    {
        AgentApp.ClaudeCode => "Claude Code",
        AgentApp.Codex => "Codex",
        _ => "Antigravity",
    };

    // ---- Corpus: the writer's own messages to every agent -----------------------------------------

    private sealed record Corpus(IReadOnlyList<string> Samples, IReadOnlyList<(string Ai, string User)> Pairs, IReadOnlyList<string> WorkNames);

    private Corpus? CurrentCorpus()
    {
        lock (_gate)
        {
            bool stale = DateTime.UtcNow - _corpusBuiltAt > CorpusLifetime;
            if (stale && _corpusLoad is not { IsCompleted: false })
            {
                _corpusLoad = Task.Run(() =>
                {
                    try
                    {
                        var built = LoadCorpus();
                        lock (_gate)
                        {
                            _corpus = built;
                            _corpusBuiltAt = DateTime.UtcNow;
                        }
                        _logger.LogInformation(
                            "Personal context: {Samples} voice samples and {Pairs} reply examples loaded; {Work} work folders left out.",
                            built.Samples.Count, built.Pairs.Count, built.WorkNames.Count);
                    }
                    catch (Exception ex)
                    {
                        lock (_gate) _corpusBuiltAt = DateTime.UtcNow;
                        _logger.LogWarning(ex, "Personal context could not be loaded.");
                    }
                });
            }
            return _corpus;
        }
    }

    private Corpus LoadCorpus()
    {
        var work = WorkNames();
        var since = DateTime.UtcNow - CorpusWindow;
        var transcripts = new List<Transcript>();
        foreach (var (source, read) in new (string, Func<IEnumerable<Transcript>>)[]
        {
            ("Claude Code", () => ClaudeCodeTranscripts.Recent(_sources.ClaudeProjects, since, work, 120)),
            ("Codex", () => CodexTranscripts.Recent(_sources.CodexSessions, _sources.CodexSessionIndex, since, work, 60)),
            ("Antigravity", () => AntigravityTranscripts.Recent(_sources.AntigravitySummaries, since, work, 60)),
        })
        {
            try
            {
                transcripts.AddRange(read());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Personal context: {Source} history could not be read.", source);
            }
        }
        var (samples, pairs) = Distill(transcripts.OrderByDescending(t => t.At));
        return new Corpus(samples, pairs, work);
    }

    /// <summary>Voice samples and reply examples, newest first in, oldest first out.</summary>
    internal static (List<string> Samples, List<(string, string)> Pairs) Distill(IEnumerable<Transcript> newestFirst)
    {
        var samples = new List<string>();
        var pairs = new List<(string, string)>();
        var seenSamples = new HashSet<string>();
        var seenPairs = new HashSet<string>();
        foreach (var transcript in newestFirst)
        {
            if (samples.Count >= StyleSamples && pairs.Count >= ReplyPairs) break;
            string? lastAssistant = null;
            var fileSamples = new List<string>();
            var filePairs = new List<(string, string)>();
            foreach (var turn in transcript.Turns)
            {
                if (turn.FromAssistant)
                {
                    lastAssistant = turn.Text;
                    continue;
                }
                string text = turn.Text.Replace("\r", "").Replace('\n', ' ').Trim();
                if (text.Length == 0) continue;
                if (text.Length <= MaxSampleChars) fileSamples.Add(text);
                if (lastAssistant is not null && text.Length <= MaxPairReplyChars)
                {
                    string tail = WhitespaceRun().Replace(lastAssistant.Trim(), " ");
                    if (tail.Length > PairAssistantTailChars) tail = tail[^PairAssistantTailChars..];
                    filePairs.Add((tail, text));
                }
                lastAssistant = null;
            }
            for (int i = fileSamples.Count - 1; i >= 0 && samples.Count < StyleSamples; i--)
            {
                if (seenSamples.Add(fileSamples[i])) samples.Add(fileSamples[i]);
            }
            for (int i = filePairs.Count - 1; i >= 0 && pairs.Count < ReplyPairs; i--)
            {
                if (seenPairs.Add(filePairs[i].Item2)) pairs.Add(filePairs[i]);
            }
        }
        samples.Reverse();
        pairs.Reverse();
        return (samples, pairs);
    }

    // ---- The conversation being answered -----------------------------------------------------------

    /// <summary>
    /// True for an agent app or a browser, whose requests go to Claude and never to the usual
    /// endpoint. Office matters are typed in private agent sessions too, so all of them go there.
    /// </summary>
    public static bool GoesToClaude(SuggestionRequest request) =>
        BrowserAppDetector.IsBrowser(request.ProcessName) || AppOf(request.ProcessName) is not null;

    /// <summary>
    /// True when the window's conversation is work, or cannot be told yet. A browser is always taken
    /// as work: it holds mail, office pages and AI chats alike, and nothing tells them apart
    /// reliably. False for any other app with no transcripts.
    /// </summary>
    public bool IsWorkWindow(SuggestionRequest request)
    {
        if (BrowserAppDetector.IsBrowser(request.ProcessName)) return true;
        if (AppOf(request.ProcessName) is not { } app) return false;
        return Conversation(app, request.WindowTitle, waitForFresh: true) is not { Work: false };
    }

    // The work folders, read once. Read apart from the corpus, so a conversation opened before the
    // corpus has loaded is still told apart.
    private IReadOnlyList<string>? _workNames;

    private IReadOnlyList<string> WorkNames() => _workNames ??= LoadWorkNames(_sources.ScopeConfig);

    private Transcript? Conversation(AgentApp app, string windowTitle, bool waitForFresh = false)
    {
        var work = WorkNames();
        string key = app + "|" + windowTitle;
        Task? loading;
        lock (_gate)
        {
            bool fresh = _conversation.Key == key && DateTime.UtcNow - _conversation.At < ConversationLifetime;
            if (!fresh && !(_conversationLoad is { IsCompleted: false } && _conversationLoadKey == key))
            {
                _conversationLoadKey = key;
                // Read in the background so a request never waits on the disk. A new window has no
                // conversation for its first request; the next one has it.
                _conversationLoad = Task.Run(() =>
                {
                    Transcript? found = null;
                    try
                    {
                        found = app switch
                        {
                            AgentApp.ClaudeCode => ClaudeCodeTranscripts.Open(_sources.ClaudeProjects, AppTitle(windowTitle, "Claude"), work),
                            AgentApp.Codex => CodexTranscripts.Open(_sources.CodexSessions, _sources.CodexSessionIndex, AppTitle(windowTitle, "Codex"), work),
                            _ => AntigravityTranscripts.Open(_sources.AntigravitySummaries, work),
                        };
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Personal context: the open {App} conversation could not be read.", app);
                    }
                    lock (_gate)
                    {
                        // A load for a window the user has since left must not replace the current one.
                        if (_conversationLoadKey == key || _conversation.Key == key)
                        {
                            if (_conversation.Key != key || _conversation.Conversation?.Title != found?.Title)
                            {
                                _logger.LogInformation(
                                    "Personal context: window \"{Window}\" reads {Conversation}.", windowTitle,
                                    found is null ? "no conversation"
                                    : $"\"{found.Title}\" ({found.Turns.Count} turns{(found.Work ? ", work" : "")})");
                            }
                            _conversation = (key, DateTime.UtcNow, found);
                        }
                    }
                });
            }
            loading = waitForFresh && _conversationLoadKey == key && _conversationLoad is { IsCompleted: false } load
                ? load
                : null;
            if (loading is null) return _conversation.Key == key ? _conversation.Conversation : null;
        }
        try
        {
            loading.Wait(FreshConversationWait);
        }
        catch (AggregateException)
        {
            // The load logs its own failure.
        }
        lock (_gate) return _conversation.Key == key ? _conversation.Conversation : null;
    }

    // ---- Shared helpers ---------------------------------------------------------------------------

    internal static IReadOnlyList<string> LoadWorkNames(string scopeConfig)
    {
        if (scopeConfig.Length == 0) return [];
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(scopeConfig));
            if (doc.RootElement.TryGetProperty("work", out var work) && work.ValueKind == JsonValueKind.Array)
            {
                return work.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!.ToLowerInvariant())
                    .Where(s => s.Length > 0)
                    .ToList();
            }
        }
        catch (Exception)
        {
            // No scope config: nothing is known to be work.
        }
        return [];
    }

    internal static bool IsWork(string folder, IReadOnlyList<string> work)
    {
        string f = Uri.UnescapeDataString(folder).Replace('\\', '/').ToLowerInvariant();
        return work.Any(w => f.Contains(w, StringComparison.Ordinal));
    }

    internal static string AppTitle(string windowTitle, string appName)
    {
        var m = Regex.Match(windowTitle, @"^(.*?)\s*[·・\-–—|?]\s*" + Regex.Escape(appName) + @"\s*$", RegexOptions.IgnoreCase);
        string title = (m.Success ? m.Groups[1].Value : windowTitle).Trim();
        return title.Equals(appName, StringComparison.OrdinalIgnoreCase) ? "" : title;
    }

    internal static bool TitlesMatch(string stored, string window)
    {
        if (stored.Length == 0 || window.Length == 0) return false;
        // Long titles are cut with an ellipsis in one place or the other.
        string a = stored.TrimEnd('…', '.'), b = window.TrimEnd('…', '.');
        return a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
    }

    internal static DateTime WriteTime(string file)
    {
        try
        {
            return File.GetLastWriteTimeUtc(file);
        }
        catch (IOException)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>
    /// Drops the start of a suggestion that repeats the end of the typed text, as in a reply to
    /// 「OK、じゃあ」 that begins 「じゃあ」. Three characters at least, so a word that merely starts
    /// with the last letters typed is kept.
    /// </summary>
    /// <remarks>
    /// A suggestion that instead copies text from earlier in the draft, as when the model restates
    /// the whole message from its first words, is dropped: accepting it would paste the same
    /// sentences again, and the next answer would copy them once more.
    /// </remarks>
    public static string TrimTypedOverlap(string suggestion, string typed)
    {
        if (suggestion.Length == 0 || typed.Length == 0) return suggestion;
        string tail = typed.Length > 80 ? typed[^80..] : typed;
        for (int n = Math.Min(tail.Length, suggestion.Length - 1); n >= 3; n--)
        {
            if (tail.EndsWith(suggestion[..n], StringComparison.Ordinal)) return suggestion[n..];
        }
        return CopiesDraft(suggestion, typed) ? "" : CutRepeatedSentence(suggestion, typed);
    }

    /// <summary>
    /// Ends a suggestion before the first of its sentences the draft already holds, as in
    /// 「で同じ候補が出る。ログ見て原因わかったら直して。」 after a draft that already asked
    /// 「ログ見て原因わかったら直して。」. Only sentences of <see cref="CopiedPrefixLength"/>
    /// characters or more count, so a short 「了解。」 may be said twice.
    /// </summary>
    internal static string CutRepeatedSentence(string suggestion, string typed)
    {
        string draft = typed.Length > 400 ? typed[^400..] : typed;
        int start = 0;
        while (start < suggestion.Length)
        {
            int end = suggestion.IndexOfAny(SentenceEnds, start);
            end = end < 0 ? suggestion.Length : end + 1;
            string sentence = suggestion[start..end].Trim();
            if (start > 0 && sentence.Length >= CopiedPrefixLength && draft.Contains(sentence, StringComparison.Ordinal))
            {
                return suggestion[..start];
            }
            start = end;
        }
        return suggestion;
    }

    private static readonly char[] SentenceEnds = ['。', '！', '？', '!', '?'];

    /// <summary>Characters a suggestion may share with the draft before it counts as a copy.</summary>
    internal const int CopiedPrefixLength = 6;

    /// <summary>Characters in a row a suggestion for an empty field may share with the writer's messages.</summary>
    internal const int RepeatedRunLength = 10;

    /// <summary>
    /// The writer's messages in a context <see cref="Build"/> made, one per line, so a suggestion
    /// for an empty field can be told apart from a message already sent.
    /// </summary>
    public static string WriterTurns(string personalContext)
    {
        int section = personalContext.IndexOf("## 直近の会話", StringComparison.Ordinal);
        if (section < 0) return "";
        var sb = new StringBuilder();
        bool writer = false;
        foreach (var line in personalContext[section..].Split('\n'))
        {
            if (line.StartsWith("[書き手]", StringComparison.Ordinal)) writer = true;
            else if (line.StartsWith("[アシスタント]", StringComparison.Ordinal) || line.StartsWith("→ ", StringComparison.Ordinal)) writer = false;
            else if (writer && line.Trim().Length > 0) sb.Append(line.Trim()).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// True when a suggestion for an empty field restates what the writer already sent: it shares
    /// <see cref="RepeatedRunLength"/> characters in a row with those messages, or is a shorter one
    /// of them whole.
    /// </summary>
    public static bool RepeatsWriter(string suggestion, string writerTurns)
    {
        string s = suggestion.Trim();
        if (writerTurns.Length == 0 || s.Length < CopiedPrefixLength) return false;
        if (s.Length < RepeatedRunLength) return writerTurns.Contains(s, StringComparison.Ordinal);
        for (int i = 0; i + RepeatedRunLength <= s.Length; i++)
        {
            if (writerTurns.Contains(s.Substring(i, RepeatedRunLength), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// True when the suggestion starts with a run of <see cref="CopiedPrefixLength"/> characters
    /// found somewhere in the draft. A shorter suggestion, such as a lone 「。」, is never a copy.
    /// </summary>
    /// <summary>
    /// True for a note about the task instead of text to type, as when a model with nothing to add
    /// writes 「（入力済みの文章が既に言い切っているので、言い足すことはない。）」. Such notes come
    /// in brackets: one that wraps the whole suggestion, or one that opens it and speaks of the draft.
    /// Told not to, a model writes the same note without the brackets, so a phrase that only such a
    /// note uses counts wherever it stands.
    /// </summary>
    public static bool IsMetaNote(string suggestion)
    {
        string s = suggestion.Trim();
        if (s.TrimEnd('。') == "空") return true;
        if (NoteOnlyPhrases.Any(p => s.Contains(p, StringComparison.Ordinal))) return true;
        // 「書き手が添えそうな事情を、本人の口調で続けます。」: a plan for the answer, not the answer.
        if (s.Contains("書き手", StringComparison.Ordinal) && (s.Contains("書きます", StringComparison.Ordinal) || s.Contains("続けます", StringComparison.Ordinal))) return true;
        if (s.Length < 2 || s[0] is not ('（' or '(' or '［' or '[')) return false;
        char close = s[0] switch { '（' => '）', '(' => ')', '［' => '］', _ => ']' };
        if (s[^1] == close || s.TrimEnd('。', '.')[^1] == close) return true;
        return MetaWords.Any(w => s.Contains(w, StringComparison.Ordinal));
    }

    /// <summary>
    /// True when the suggestion opens as an answer to the draft: 「はい、」 or 「分かりました」 right
    /// after a question or in the middle of a sentence. After a finished sentence or a line break
    /// the writer may well say it themselves, so there it stays.
    /// </summary>
    public static bool AnswersDraft(string suggestion, string typed)
    {
        string draft = typed.TrimEnd(' ', '\u3000');
        if (draft.Length == 0 || draft[^1] is '。' or '！' or '!' or '\n' or '\r' or '、' or '」') return false;
        string s = suggestion.TrimStart();
        return AnswerOpenings.Any(o => s.StartsWith(o, StringComparison.Ordinal));
    }

    private static readonly string[] AnswerOpenings =
        ["はい、", "はい。", "分かりました", "わかりました", "承知しました", "承知いたしました", "かしこまりました"];

    private static readonly string[] NoteOnlyPhrases =
        ["入力済みの文章", "言い足すことはない", "言い足すことはありません", "言い足すことがない", "続きはありません", "出力しません", "出力することはありません",
            "その続きとして", "書き手は「", "書き手は『", "入力済みの文は", "予測した限りでは", "予測対象の文", "答えは書かず", "書き手の口調", "入力途中は", "書き足します", "知りたい範囲を書", "事情や条件を書",
            "空で返", "続きを予測", "文脈が不足", "原稿の続き"];

    private static readonly string[] MetaWords = ["入力済み", "入力欄", "入力途中", "書き手", "言い足す", "続きはない", "出力"];

    internal static bool CopiesDraft(string suggestion, string typed)
    {
        if (suggestion.Length < CopiedPrefixLength) return false;
        string draft = typed.Length > 400 ? typed[^400..] : typed;
        return draft.Contains(suggestion[..CopiedPrefixLength], StringComparison.Ordinal);
    }

    /// <summary>Markdown headings in a message would read as sections of this block, so they lose their marks.</summary>
    internal static string Quoted(string text) => HeadingMark().Replace(text, "■ ");

    internal static string Shorten(string text, int max, double headRatio)
    {
        text = text.Trim();
        if (text.Length <= max) return text;
        int head = (int)(max * headRatio);
        return text[..head] + "\n…(中略)…\n" + text[^(max - head)..];
    }

    internal static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    internal static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    [GeneratedRegex(@"(?m)^#{1,6}\s+")]
    private static partial Regex HeadingMark();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();
}
