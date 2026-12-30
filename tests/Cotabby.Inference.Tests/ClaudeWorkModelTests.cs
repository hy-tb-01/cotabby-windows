using Cotabby.Core.Suggestions;
using Cotabby.Inference.ClaudeCli;
using Cotabby.Inference.OpenAICompatible;
using Microsoft.Extensions.Logging;

namespace Cotabby.Inference.Tests;

public class ClaudeWorkModelTests : IDisposable
{
    private readonly StubHttpMessageHandler _server = new();
    private readonly OpenAICompatibleApiClient _client;

    public ClaudeWorkModelTests() => _client = new OpenAICompatibleApiClient(_server);

    public void Dispose() => _client.Dispose();

    private static readonly SuggestionRequest Request = new()
    {
        RequestId = "req-9",
        Prefix = "Hello",
        Suffix = "",
        SingleLine = false,
        MaxTokens = 8,
    };

    [Fact]
    public void Cost_UsesHaikuPricesAndTheLongPromptRateBeyond100KTokens()
    {
        Assert.Equal(0.0001m + 0.000005m, ClaudeModel.Haiku.Cost(1_000, 10));
        Assert.Equal((200_000 * 0.50m + 1_000 * 2.50m) / 1_000_000m, ClaudeModel.Haiku.Cost(200_000, 1_000));
    }

    [Fact]
    public void Cost_BillsCacheReadsAtATenthAndWritesAtOneAndAQuarter()
    {
        // 100 fresh tokens, 8,000 read from the cache, 0 written, 20 out.
        Assert.Equal((100 * 0.10m + 8_000 * 0.01m + 20 * 0.50m) / 1_000_000m, ClaudeModel.Haiku.Cost(100, 20, 8_000, 0));
        Assert.Equal((100 * 0.10m + 8_000 * 0.125m + 20 * 0.50m) / 1_000_000m, ClaudeModel.Haiku.Cost(100, 20, 0, 8_000));
        // The long-prompt rate counts the cached tokens too.
        Assert.Equal((10 * 0.50m + 120_000 * 0.05m) / 1_000_000m, ClaudeModel.Haiku.Cost(10, 0, 120_000, 0));
    }

    [Fact]
    public void Cost_UsesSonnetsOwnCacheReadPrice() =>
        Assert.Equal((200 * 2m + 10_000 * 0.10m + 8_000 * 2.5m + 70 * 10m) / 1_000_000m, ClaudeModel.Sonnet.Cost(200, 70, 10_000, 8_000));

    [Fact]
    public void CacheParts_KeepTheVoiceSamplesApartFromTheConversation()
    {
        Assert.Equal(["## 口調\n- a\n\n", "## いまの会話(Claude Code)\nb"], ClaudeApiWorkModel.CacheParts("## 口調\n- a\n\n## いまの会話(Claude Code)\nb"));
        Assert.Equal(["## いまの会話(Codex)\nb"], ClaudeApiWorkModel.CacheParts("## いまの会話(Codex)\nb"));
    }

    [Theory]
    [InlineData("https://example.com/", 0)]
    [InlineData("label:佐藤", 0)]
    [InlineData("https://example.com/ を", 1)]
    [InlineData("佐藤さん", 1)]
    public async Task AnAddressOrASearchFilterAlone_IsNotSent(string typed, int calls)
    {
        var work = new FakeWorkModel("Claude API model test", available: true);
        var engine = new OpenAICompatibleSuggestionEngine(
            _client, new InMemoryCredentialStore(null),
            new OpenAICompatibleEndpointSettings(OpenAICompatibleEndpointConfiguration.DefaultBaseUrl, "local-model", OpenAICompatibleApiMode.ChatCompletions),
            new LinesLogger(), toWorkModel: _ => true, workModel: work);

        await engine.GenerateAsync(Request with { Prefix = typed }, CancellationToken.None);

        Assert.Equal(calls, work.Calls);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public void ApiModel_IsAvailableOnlyOnceAKeyIsStored()
    {
        var store = new InMemoryCredentialStore(null);
        var api = new ClaudeApiWorkModel(store, ClaudeModel.Sonnet);
        var cli = new FakeWorkModel("cli", available: true);
        var chosen = new FirstAvailableWorkModel(api, cli);

        Assert.False(api.IsAvailable);
        Assert.Equal("cli", chosen.Name);

        store.SaveApiKey("stored-key");
        Assert.True(api.IsAvailable);
        Assert.Equal($"Claude API model {ClaudeModel.Sonnet.Id}", chosen.Name);
    }

    [Fact]
    public async Task WorkSession_GoesToTheWorkModelAndLogsWhatItCost()
    {
        var logger = new LinesLogger();
        var work = new FakeWorkModel("Claude API model test", available: true)
        {
            Answer = new WorkAnswer(" world", 1_000, 10, 0.000105m, 8_000, 0),
        };
        var engine = new OpenAICompatibleSuggestionEngine(
            _client, new InMemoryCredentialStore(null),
            new OpenAICompatibleEndpointSettings(OpenAICompatibleEndpointConfiguration.DefaultBaseUrl, "local-model", OpenAICompatibleApiMode.ChatCompletions),
            logger, toWorkModel: _ => true, workModel: work);

        string text = await engine.GenerateAsync(Request, CancellationToken.None);

        Assert.Equal(" world", text);
        Assert.Empty(_server.Requests);
        Assert.Equal(1, work.Calls);
        Assert.Contains(logger.Lines, l => l.Contains("Claude API model test (work session)")
            && l.Contains("cost=$0.000105 (in=1000, cached=8000, cache write=0, out=10)") && l.Contains("$0.0001 since start"));
    }

    [Theory]
    // Quoting the assistant, whose words fill the screen, is what the prediction is for.
    [InlineData("既定で古いsite/distを見るのは危ないから、新しいビルドを指すように直して。",
        "既定で古いsite/distを見るのは危ないから、新しいビルドを指すように直して。")]
    // A copy of what the writer already sent is still cut.
    [InlineData("あと、本番のログを見てから定期実行側にも組み込んで溜まらない状態を確認して報告して。", "あと、")]
    public async Task AReadConversation_CutsOnlyACopyOfTheWritersOwnWords(string answer, string expected)
    {
        const string assistant = "ゲートは既定で古いsite/distを見るので、作業ツリーの変更が反映されません。";
        var work = new FakeWorkModel("Claude API model test", available: true) { Answer = new WorkAnswer(answer) };
        var engine = new OpenAICompatibleSuggestionEngine(
            _client, new InMemoryCredentialStore(null),
            new OpenAICompatibleEndpointSettings(OpenAICompatibleEndpointConfiguration.DefaultBaseUrl, "local-model", OpenAICompatibleApiMode.ChatCompletions),
            new LinesLogger(),
            _ => "## 直近の会話\n[書き手]\n本番のログを見てから定期実行側にも組み込んで溜まらない状態を確認して報告して。\n[アシスタント]\n" + assistant + "\n",
            toWorkModel: _ => true, workModel: work);
        var request = Request with
        {
            Prefix = "了解です。", SingleLine = true, ProcessName = "claude",
            ScreenContext = "本番のログを見てから定期実行側にも組み込んで溜まらない状態を確認して報告して。\n" + assistant,
        };

        Assert.Equal(expected, await engine.GenerateAsync(request, CancellationToken.None));
    }

    private sealed class FakeWorkModel(string name, bool available) : IWorkModel
    {
        public WorkAnswer Answer { get; init; } = new("");
        public int Calls { get; private set; }
        public string Name => name;
        public bool IsAvailable => available;

        public Task<WorkAnswer> GenerateAsync(
            string systemPrompt, string? context, string field, int maxTokens, CancellationToken ct, Action<string>? onPartial = null)
        {
            Calls++;
            return Task.FromResult(Answer);
        }
    }

    private sealed class LinesLogger : ILogger<OpenAICompatibleSuggestionEngine>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
