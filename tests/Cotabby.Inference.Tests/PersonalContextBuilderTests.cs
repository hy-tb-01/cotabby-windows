using System.Text.Json;
using Cotabby.Core.Suggestions;
using Cotabby.Inference.Personal;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cotabby.Inference.Tests;

public sealed class PersonalContextBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cotabby-personal-" + Guid.NewGuid().ToString("N"));

    public PersonalContextBuilderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A background load may still hold a file; the temp folder is cleaned up later anyway.
        }
    }

    private PersonalSources Sources => new(
        Path.Combine(_root, "claude"), Path.Combine(_root, "codex", "sessions"), Path.Combine(_root, "codex", "session_index.jsonl"),
        Path.Combine(_root, "agy.db"), Path.Combine(_root, "scope.json"));

    // ---- Claude Code ------------------------------------------------------------------------------

    private static string User(string text, string cwd = @"E:\Proj\app", string entry = "claude-desktop", string userType = "external") =>
        JsonSerializer.Serialize(new { type = "user", entrypoint = entry, userType, cwd, message = new { role = "user", content = text } });

    private static string Assistant(string text, string cwd = @"E:\Proj\app") =>
        JsonSerializer.Serialize(new { type = "assistant", cwd, message = new { role = "assistant", content = new object[] { new { type = "text", text } } } });

    private static string Title(string title) => JsonSerializer.Serialize(new { type = "custom-title", customTitle = title });

    private string ClaudeTranscript(string folder, params string[] lines)
    {
        var dir = Path.Combine(_root, "claude", folder);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllLines(file, lines);
        return file;
    }

    [Fact]
    public void ClaudeCode_KeepsWhatThePersonTypedAndJoinsOneReply()
    {
        var file = ClaudeTranscript("a",
            Title("補完の調整"),
            User("入れて試して"),
            Assistant("入れました。"),
            Assistant("動作も確認しました。"),
            User("<system-reminder>x</system-reminder>"),
            User("自動実行の依頼", entry: "sdk-cli"),
            User("Wordにして"));

        var t = ClaudeCodeTranscripts.Read(file, [])!;

        Assert.Equal("補完の調整", t.Title);
        Assert.Equal(["入れて試して", "入れました。\n動作も確認しました。", "Wordにして"], t.Turns.Select(x => x.Text));
        Assert.Equal([false, true, false], t.Turns.Select(x => x.FromAssistant));
    }

    [Fact]
    public void ClaudeCode_ReadsOnlyTheSessionTheWindowNames()
    {
        ClaudeTranscript("a", Title("補完の調整"), User("入れて試して"), Assistant("入れました。"));
        ClaudeTranscript("b", Title("別の作業"), User("記事を書いて"), Assistant("書きました。"));
        string root = Path.Combine(_root, "claude");

        Assert.Equal("補完の調整", ClaudeCodeTranscripts.Open(root, "補完の調整", [])?.Title);
        // A window whose session has no transcript gets none, not the newest other session.
        Assert.Null(ClaudeCodeTranscripts.Open(root, "まだ記録のない会話", []));
        Assert.NotNull(ClaudeCodeTranscripts.Open(root, "", []));
    }

    [Fact]
    public void ClaudeCode_MarksWorkFoldersAndLeavesOutScriptedSessions()
    {
        var work = ClaudeTranscript("w", User("仕事の件", cwd: @"E:\ClaudeCode\office_tasks"));
        var scripted = ClaudeTranscript("s", User("毎朝の集計", entry: "sdk-ts"));

        Assert.True(ClaudeCodeTranscripts.Read(work, ["office_tasks"])?.Work);
        Assert.False(ClaudeCodeTranscripts.Read(work, [])?.Work);
        Assert.Null(ClaudeCodeTranscripts.Read(scripted, []));
        // Work sessions never become voice samples, which go to every request.
        Assert.Empty(ClaudeCodeTranscripts.Recent(Path.Combine(_root, "claude"), DateTime.MinValue, ["office_tasks"], 10));
    }

    [Fact]
    public void ClaudeCode_FindsASessionWhoseFolderWasLastTouchedLongAgo()
    {
        var file = ClaudeTranscript("a", Title("補完の調整"), User("入れて試して"), Assistant("入れました。"));
        // Appending to a file leaves its folder's time as it was.
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(file)!, DateTime.UtcNow.AddDays(-5));

        Assert.NotNull(ClaudeCodeTranscripts.Open(Path.Combine(_root, "claude"), "補完の調整", []));
    }

    [Fact]
    public void ClaudeCode_FindsTheNamedSessionBehindManyNewerOnes()
    {
        var file = ClaudeTranscript("a", Title("仮の題名"), User("入れて試して"), Title("補完の調整"), Assistant(new string('あ', 200_000)));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-5));
        for (int i = 0; i < 60; i++) ClaudeTranscript("s" + i, User("毎時の集計", entry: "sdk-ts"), Assistant("済み"));
        string root = Path.Combine(_root, "claude");

        Assert.Equal(2, ClaudeCodeTranscripts.Open(root, "補完の調整", [])?.Turns.Count);
        // A session renamed since is found by its new title only.
        Assert.Null(ClaudeCodeTranscripts.Open(root, "仮の題名", []));
        File.AppendAllText(file, Title("別の題名") + "\n" + "{\"type\":\"custom-title\",\"custom");
        Assert.NotNull(ClaudeCodeTranscripts.Open(root, "別の題名", []));
    }

    [Fact]
    public void ClaudeCode_KeepsAFirstMessageThatFollowsAReminder()
    {
        var file = ClaudeTranscript("a", User("<system-reminder>x</system-reminder>\n番号を探して"), Assistant("探します。"));

        Assert.Equal(["番号を探して", "探します。"], ClaudeCodeTranscripts.Read(file, [])!.Turns.Select(t => t.Text));
    }

    [Fact]
    public void ClaudeCode_ReadsAScheduledSessionBeforeThePersonAnswersIt()
    {
        ClaudeTranscript("a", Title("朝の点検"), User("<scheduled-task name=\"x\">点検して</scheduled-task>"), Assistant("合格率は62%でした。"));
        string root = Path.Combine(_root, "claude");

        var t = ClaudeCodeTranscripts.Open(root, "朝の点検", []);

        Assert.Equal(["合格率は62%でした。"], t!.Turns.Select(x => x.Text));
        Assert.True(ClaudeCodeTranscripts.Open(root, "朝の点検", ["app"])!.Work);
        // It holds nothing of the person's voice, and a window without a title does not mean it.
        Assert.Empty(ClaudeCodeTranscripts.Recent(root, DateTime.MinValue, [], 10));
        Assert.Null(ClaudeCodeTranscripts.Open(root, "", []));
    }

    [Theory]
    [InlineData("はい、そこを詰めましょう。", "合格率を上げるように工夫の余地", true)]
    [InlineData("分かりました、見直します", "もう一回分けて見たい", true)]
    [InlineData("はい、あります。", "工夫の余地ってある？", true)]
    [InlineData("承知しました。木曜で進めます。", "ご連絡ありがとうございます。", false)]
    [InlineData("はい、木曜で大丈夫です。", "お疲れさまです\n", false)]
    [InlineData("ってある？", "合格率を上げるように工夫の余地", false)]
    public void AnswersDraft_CatchesAReplyToTheWriter(string suggestion, string typed, bool answers) =>
        Assert.Equal(answers, PersonalContextBuilder.AnswersDraft(suggestion, typed));

    [Theory]
    [InlineData("サイト診断みたいなことをやってほしい。", true)]
    [InlineData("レポートをmarkdownでだして。", true)]
    [InlineData("全体の雰囲気はいいと思います。", false)]
    public void DraftReminder_SaysNotToTakeOnARequest(string typed, bool requests) =>
        Assert.Equal(requests, Cotabby.Inference.OpenAICompatible.OpenAICompatibleSuggestionEngine.DraftReminder(typed).Contains("引き受けるのは相手"));

    [Theory]
    [InlineData("この間取りってどう思う？\nhttps://example.com/", true)]
    [InlineData("どう思う?", true)]
    [InlineData("https://example.com/?a=1 を見て。", false)]
    public void DraftReminder_SaysNotToAnswerAQuestion(string typed, bool asks) =>
        Assert.Equal(asks, Cotabby.Inference.OpenAICompatible.OpenAICompatibleSuggestionEngine.DraftReminder(typed).Contains("答えを知っていても書かない"));

    [Theory]
    [InlineData("出力された文字の中で、書き手は「返事になる」と問題を指摘している。その続きとして、一言を書く。")]
    [InlineData("空で返します。")]
    [InlineData("空")]
    [InlineData("申し訳ありませんが、入力欄の文字だけでは続きを予測できる文脈が不足しています。")]
    [InlineData("書き手が添えそうな事情や知りたい範囲を、本人の口調で続けます。")]
    [InlineData("これまでの説明は読み、どこが知りたいかを書き足します。")]
    [InlineData("予測した限りでは、入力済みの文は質問で言い切っているので、付け足す形で続けます。")]
    public void IsMetaNote_CatchesAnExplanationOfTheTask(string note) => Assert.True(PersonalContextBuilder.IsMetaNote(note));

    [Fact]
    public async Task IsWorkWindow_SendsWorkAndUnknownSessionsToTheWorkModel()
    {
        File.WriteAllText(Sources.ScopeConfig, """{"work":["office_tasks"]}""");
        ClaudeTranscript("w", Title("見積の確認"), User("仕事の件", cwd: @"E:\ClaudeCode\office_tasks"), Assistant("確認しました。"));
        ClaudeTranscript("p", Title("補完の調整"), User("入れて試して"), Assistant("入れました。"));
        var builder = new PersonalContextBuilder(Sources, NullLogger.Instance);

        await Eventually(builder, Request("claude", "補完の調整 - Claude"), "入れました");
        Assert.False(builder.IsWorkWindow(Request("claude", "補完の調整 - Claude")));
        Assert.True(builder.IsWorkWindow(Request("claude", "見積の確認 - Claude")));
        // A session with no transcript yet cannot be told apart, so it is taken as work.
        Assert.True(builder.IsWorkWindow(Request("claude", "まだ記録のない会話 - Claude")));
        Assert.False(builder.IsWorkWindow(Request("slack", "見積の確認")));
        // A browser holds office pages and private ones alike, so all of it stays off the endpoint.
        Assert.True(builder.IsWorkWindow(Request("chrome", "受信トレイ")));
        Assert.True(builder.IsWorkWindow(Request("msedge", "新しいタブ")));
        // Every agent session and browser goes to Claude, private ones too; other apps do not.
        Assert.True(PersonalContextBuilder.GoesToClaude(Request("claude", "補完の調整 - Claude")));
        Assert.True(PersonalContextBuilder.GoesToClaude(Request("codex", "x")));
        Assert.True(PersonalContextBuilder.GoesToClaude(Request("chrome", "受信トレイ")));
        Assert.False(PersonalContextBuilder.GoesToClaude(Request("notepad", "無題")));
    }

    // ---- Codex ------------------------------------------------------------------------------------

    private string CodexRollout(string id, string originator, object source, string cwd, params (string Kind, string Text)[] items)
    {
        var day = DateTime.Now;
        var dir = Path.Combine(_root, "codex", "sessions", day.ToString("yyyy"), day.ToString("MM"), day.ToString("dd"));
        Directory.CreateDirectory(dir);
        var lines = new List<string>
        {
            JsonSerializer.Serialize(new { type = "session_meta", payload = new { id, originator, source, cwd } }),
            JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "token_count" } }),
        };
        foreach (var (kind, text) in items)
        {
            lines.Add(JsonSerializer.Serialize(new
            {
                type = "event_msg",
                payload = new { type = "item_completed", item = new { type = kind, content = new object[] { new { type = kind == "UserMessage" ? "text" : "Text", text } } } },
            }));
        }
        var file = Path.Combine(dir, $"rollout-{id}.jsonl");
        File.WriteAllLines(file, lines);
        return file;
    }

    [Fact]
    public void Codex_ReadsTheAppSessionAndTheRequestAfterAttachedFiles()
    {
        Directory.CreateDirectory(Path.Combine(_root, "codex"));
        File.WriteAllLines(Sources.CodexSessionIndex, [JsonSerializer.Serialize(new { id = "s1", thread_name = "MVを制作" })]);
        var file = CodexRollout("s1", "Codex Desktop", "vscode", @"E:\Codex\MV",
            ("UserMessage", "\n# Files mentioned by the user:\n\n## a.jpeg: E:/a.jpeg\n\n## My request:\nMVを作って"),
            ("AgentMessage", "調べます。"),
            ("AgentMessage", "できました。"),
            ("UserMessage", "## My request:\nOK、書き出して"));

        var t = CodexTranscripts.Read(file, CodexTranscripts.Titles(Sources.CodexSessionIndex), [])!;

        Assert.Equal("MVを制作", t.Title);
        Assert.Equal(["MVを作って", "調べます。\nできました。", "OK、書き出して"], t.Turns.Select(x => x.Text));
    }

    [Fact]
    public void Codex_LeavesOutExecRunsAndSubagentsAndMarksWork()
    {
        var exec = CodexRollout("e", "codex_exec", "exec", @"E:\x", ("UserMessage", "集計して"));
        var sub = CodexRollout("b", "Codex Desktop", new { subagent = new { other = 1 } }, @"E:\x", ("UserMessage", "調べて"));
        var work = CodexRollout("w", "Codex Desktop", "vscode", @"E:\ClaudeCode\staff_notes", ("UserMessage", "仕事の件"));
        var titles = new Dictionary<string, string>();

        Assert.Null(CodexTranscripts.Read(exec, titles, []));
        Assert.Null(CodexTranscripts.Read(sub, titles, []));
        Assert.True(CodexTranscripts.Read(work, titles, ["staff_notes"])?.Work);
    }

    // ---- Antigravity ------------------------------------------------------------------------------

    private void AntigravityDb(params (string Id, string Source, string Workspace, string User, string UserMarks, string Agent, string AgentMarks)[] rows)
    {
        using var c = new SqliteConnection($"Data Source={Sources.AntigravitySummaries};Pooling=False");
        c.Open();
        using (var create = c.CreateCommand())
        {
            create.CommandText =
                "create table conversation_summaries (conversation_id text, title text, workspace_uris text, last_modified_time text, source text, parent_conversation_id text);" +
                "create table conversations_fts (conversation_id text, chunk_index int, user_step_byte_offsets blob, agent_step_byte_offsets blob, user_body text, agent_body text);";
            create.ExecuteNonQuery();
        }
        foreach (var r in rows)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "insert into conversation_summaries values ($id, 'タイトル', $ws, $at, $src, '');" +
                "insert into conversations_fts values ($id, -1, '', '', '', '');" +
                "insert into conversations_fts values ($id, 0, $um, $am, $u, $a);";
            cmd.Parameters.AddWithValue("$id", r.Id);
            cmd.Parameters.AddWithValue("$ws", r.Workspace);
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fffffffzzz"));
            cmd.Parameters.AddWithValue("$src", r.Source);
            cmd.Parameters.AddWithValue("$um", System.Text.Encoding.UTF8.GetBytes(r.UserMarks));
            cmd.Parameters.AddWithValue("$am", System.Text.Encoding.UTF8.GetBytes(r.AgentMarks));
            cmd.Parameters.AddWithValue("$u", r.User);
            cmd.Parameters.AddWithValue("$a", r.Agent);
            cmd.ExecuteNonQuery();
        }
    }

    [Fact]
    public void Antigravity_RebuildsTheConversationFromStepOffsets()
    {
        // 「直して\n」 is 10 bytes, so the second request starts at byte 10.
        // 「見ます。\n」 is 13 bytes, and the empty step 3 is a lone line break.
        AntigravityDb(
            ("a1", "", "[\"file:///e%3A/Proj/site\"]", "直して\nOK!デプロイして！\n", "[[0,0],[5,10]]", "見ます。\n\n直しました。", "[[1,0],[3,13],[4,14]]"),
            ("cli", "CORTEX_TRAJECTORY_SOURCE_CLI", "", "自動", "[[0,0]]", "", ""),
            ("w", "", "[\"file:///e%3A/ClaudeCode/office_tasks\"]", "仕事", "[[0,0]]", "", ""));

        var all = AntigravityTranscripts.Recent(Sources.AntigravitySummaries, DateTime.UtcNow.AddDays(-1), ["office_tasks"], 10).ToList();

        var t = Assert.Single(all);
        Assert.Equal(["直して", "見ます。\n直しました。", "OK!デプロイして！"], t.Turns.Select(x => x.Text));
        Assert.Equal([false, true, false], t.Turns.Select(x => x.FromAssistant));
    }

    // ---- Building the block -----------------------------------------------------------------------

    [Fact]
    public void LoadWorkNames_ReadsTheWorkListLowercased()
    {
        File.WriteAllText(Sources.ScopeConfig, """{"work":["Office_Tasks","staff"],"default":"private"}""");

        Assert.Equal(["office_tasks", "staff"], PersonalContextBuilder.LoadWorkNames(Sources.ScopeConfig));
        Assert.Empty(PersonalContextBuilder.LoadWorkNames(Path.Combine(_root, "missing.json")));
    }

    [Theory]
    [InlineData("cotabby-windows 日本語GhostText補完 - Claude", "Claude", "cotabby-windows 日本語GhostText補完")]
    [InlineData("MVを制作 · Codex", "Codex", "MVを制作")]
    [InlineData("Codex", "Codex", "")]
    public void AppTitle_DropsTheAppName(string window, string app, string expected) =>
        Assert.Equal(expected, PersonalContextBuilder.AppTitle(window, app));

    [Theory]
    [InlineData("https://github.com/Msde-7/cotabby-windows?utm_source=chatgp…", "https://github.com/Msde-7/cotabby-windows?utm_source=chatgpt.com", true)]
    [InlineData("補完の調整", "補完の調整", true)]
    [InlineData("補完の調整", "別の会話", false)]
    [InlineData("", "補完の調整", false)]
    public void TitlesMatch_AllowsATitleCutShort(string stored, string window, bool expected) =>
        Assert.Equal(expected, PersonalContextBuilder.TitlesMatch(stored, window));

    [Theory]
    [InlineData("じゃあそのまま進めて。", "OK、じゃあ", "そのまま進めて。")]
    [InlineData("ストアに出して", "テスト", "ストアに出して")]
    [InlineData("その方向で進めて。", "いいね、", "その方向で進めて。")]
    [InlineData("じゃあ", "じゃあ", "じゃあ")]
    public void TrimTypedOverlap_DropsARepeatOfThreeOrMoreCharacters(string suggestion, string typed, string expected) =>
        Assert.Equal(expected, PersonalContextBuilder.TrimTypedOverlap(suggestion, typed));

    [Fact]
    public void Quoted_TakesTheMarksOffHeadings() =>
        Assert.Equal("■ 結果\n本文 ## そのまま", PersonalContextBuilder.Quoted("## 結果\n本文 ## そのまま"));

    private static SuggestionRequest Request(string process, string title, string prefix = "了解") => new()
    {
        RequestId = "r", Prefix = prefix, Suffix = "", SingleLine = true, MaxTokens = 40,
        ProcessName = process, WindowTitle = title,
    };

    private static async Task<string?> Eventually(PersonalContextBuilder builder, SuggestionRequest request, string expected)
    {
        string? context = null;
        for (int i = 0; i < 150 && (context is null || !context.Contains(expected)); i++)
        {
            await Task.Delay(20);
            context = builder.Build(request);
        }
        return context;
    }

    [Fact]
    public async Task Build_AddsVoiceSamplesAndTheOpenClaudeConversation()
    {
        ClaudeTranscript("p",
            Title("補完の調整"),
            User("入れて試して"),
            Assistant("入れました。次は確定単位を直しますか？"),
            User("Wordにして"),
            Assistant("Wordにしました。モデルもfastにしますか？"));
        var builder = new PersonalContextBuilder(Sources, NullLogger.Instance);

        var context = await Eventually(builder, Request("claude", "補完の調整 - Claude"), "最後の発言");

        Assert.NotNull(context);
        Assert.Contains("- Wordにして", context);
        Assert.Contains("AI『…入れました。次は確定単位を直しますか？』\n  → 書き手『Wordにして』", context);
        Assert.Contains("## いまの会話(Claude Code)\nタイトル: 補完の調整", context);
        Assert.Contains("[アシスタント](最後の発言)\nWordにしました。モデルもfastにしますか？", context);
        Assert.Contains("この最後のアシスタント発言への返信", context);
    }

    [Fact]
    public async Task Build_TellsTheModelTheFieldIsEmpty()
    {
        ClaudeTranscript("p",
            Title("補完の調整"),
            User("入れて試して"),
            Assistant("入れました。次は確定単位を直しますか？"));
        var builder = new PersonalContextBuilder(Sources, NullLogger.Instance);

        var context = await Eventually(builder, Request("claude", "補完の調整 - Claude", prefix: ""), "最後の発言");

        Assert.NotNull(context);
        Assert.Contains("入力欄はまだ空", context);
    }

    [Fact]
    public async Task Build_GivesTheCodexAppItsOwnConversation()
    {
        CodexRollout("s1", "Codex Desktop", "vscode", @"E:\Codex\MV",
            ("UserMessage", "## My request:\nMVを作って"), ("AgentMessage", "書き出しますか？"));
        var builder = new PersonalContextBuilder(Sources, NullLogger.Instance);

        var context = await Eventually(builder, Request("Codex", "Codex"), "最後の発言");

        Assert.NotNull(context);
        Assert.Contains("## いまの会話(Codex)", context);
        Assert.Contains("[アシスタント](最後の発言)\n書き出しますか？", context);
    }

    [Fact]
    public async Task Build_LeavesOtherAppsToTheScreenText()
    {
        ClaudeTranscript("p", User("入れて試して"), Assistant("入れました。"));
        var builder = new PersonalContextBuilder(Sources, NullLogger.Instance);

        await Task.Delay(300);

        Assert.Null(builder.Build(Request("chrome", "Gmail - Google Chrome")));
        Assert.Null(builder.Build(Request("sakura", "note-body.txt - サクラエディタ")));
    }

    [Theory]
    // The end of the draft repeated at the start: only the new part stays.
    [InlineData("OK、じゃあ", "じゃあそれで進めて。", "それで進めて。")]
    // The model restates the draft from its first words: nothing is offered.
    [InlineData("Claudeで試してみる。今これで症状出てるならログ見て。ログ見て原因わかったら直して。が連続",
        "Claudeで試してみる。今これで症状出てるならログ見て。ログ見て原因わ", "")]
    [InlineData("今これで症状出てるならログ見て。", "症状出てるならログ見て。", "")]
    // New text, and a short ending the draft already used, are kept.
    [InlineData("その件は", "一旦置いといて、次はサムネイル画像も作って。", "一旦置いといて、次はサムネイル画像も作って。")]
    [InlineData("試してみる。変な候補", "。", "。")]
    // A sentence the draft already holds, later in the suggestion, is cut off with what follows.
    [InlineData("ログ見て原因わかったら直して。が連続", "で同じ候補が出る。ログ見て原因わかったら直して。",
        "で同じ候補が出る。")]
    [InlineData("了解。進めて", "おいて。了解。", "おいて。了解。")]
    public void TrimTypedOverlap_drops_repeated_draft_text(string typed, string suggestion, string expected) =>
        Assert.Equal(expected, PersonalContextBuilder.TrimTypedOverlap(suggestion, typed));

    [Theory]
    [InlineData("続きです。", "続きです。", "Shown")]
    [InlineData("  ", "", "Empty")]
    [InlineData("Claudeで試してみる。今これで", "", "RepeatsDraft")]
    [InlineData("ログ見て原因わかったら直して。", "", "RepeatsDraft")]
    public void Outcome_tells_a_copied_draft_from_an_empty_answer(string raw, string finished, string expected) =>
        Assert.Equal(expected, Cotabby.Inference.OpenAICompatible.OpenAICompatibleSuggestionEngine.Outcome(
            raw, new Cotabby.Core.Support.SuggestionNormalizationResult(raw.Trim(), null), finished,
            "Claudeで試してみる。今これで症状出てるならログ見て。ログ見て原因わかったら直して。"));

    [Fact]
    public void DraftReminder_ends_the_prompt_with_the_draft_tail()
    {
        Assert.Equal("", Cotabby.Inference.OpenAICompatible.OpenAICompatibleSuggestionEngine.DraftReminder(" "));
        string reminder = Cotabby.Inference.OpenAICompatible.OpenAICompatibleSuggestionEngine.DraftReminder(new string('あ', 200) + "その件は");
        Assert.EndsWith("その件は", reminder);
        Assert.Contains("…", reminder);
    }

    [Fact]
    public void WriterTurns_keeps_only_the_writers_messages()
    {
        const string context =
            "## 書き手の普段の口調サンプル(過去の発言)\n- サンプルの発言\n\n" +
            "## 直近の会話(古い順)。[書き手]があなたが演じる本人、[アシスタント]は相手のAI\n" +
            "[書き手]\nログ見て原因わかったら直して。\n\n" +
            "[アシスタント]\n原因は二つありました。\n\n" +
            "[書き手]\nOK、しばらくこのまま使ってみる\n\n" +
            "→ 入力欄はまだ空。書き手は返信を待たずに、次の発言を打ち始める。";
        string writer = PersonalContextBuilder.WriterTurns(context);
        Assert.Contains("ログ見て原因わかったら直して。", writer);
        Assert.Contains("OK、しばらくこのまま使ってみる", writer);
        Assert.DoesNotContain("原因は二つ", writer);
        Assert.DoesNotContain("サンプル", writer);
        Assert.Equal("", PersonalContextBuilder.WriterTurns("no conversation"));
    }

    [Theory]
    [InlineData("了解、ログ見て原因わかったら直して。", true)]
    [InlineData("OK、しばらくこのまま", true)]
    [InlineData("次はテストも足して、終わったらコミットして", false)]
    [InlineData("了解", false)]
    public void RepeatsWriter_tells_a_sent_message_from_a_new_one(string suggestion, bool expected)
    {
        const string writer = "ログ見て原因わかったら直して。\nOK、しばらくこのまま使ってみる\n";
        Assert.Equal(expected, PersonalContextBuilder.RepeatsWriter(suggestion, writer));
    }

    [Theory]
    [InlineData("（入力済みの文章が既に言い切っているので、言い足すことはない。）", true)]
    [InlineData("（入力済みの文章は「お疲れさま！」「うん、お客様向けは後回しでいいかな。", true)]
    [InlineData("(no continuation)", true)]
    [InlineData("入力済みの文章がすでに依頼を言い切っているので、言い足すことはありません。", true)]
    [InlineData("入力済みの文章が既に言い切っているため、言い足すことはありません。", true)]
    [InlineData("（補足なし）。", true)]
    [InlineData("（あとで）確認して。", false)]
    [InlineData("次のPHP更新のときに一緒に消してね。", false)]
    [InlineData("書き手の意図どおりに進めて。", false)]
    public void IsMetaNote_CatchesBracketedNotesAboutTheDraft(string suggestion, bool expected) =>
        Assert.Equal(expected, PersonalContextBuilder.IsMetaNote(suggestion));
}
