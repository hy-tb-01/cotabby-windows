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
        Assert.Equal(0.0001m + 0.000005m, ClaudeApiWorkModel.Cost(1_000, 10));
        Assert.Equal((200_000 * 0.50m + 1_000 * 2.50m) / 1_000_000m, ClaudeApiWorkModel.Cost(200_000, 1_000));
    }

    [Fact]
    public void ApiModel_IsAvailableOnlyOnceAKeyIsStored()
    {
        var store = new InMemoryCredentialStore(null);
        var api = new ClaudeApiWorkModel(store);
        var cli = new FakeWorkModel("cli", available: true);
        var chosen = new FirstAvailableWorkModel(api, cli);

        Assert.False(api.IsAvailable);
        Assert.Equal("cli", chosen.Name);

        store.SaveApiKey("stored-key");
        Assert.True(api.IsAvailable);
        Assert.Equal($"Claude API model {ClaudeApiWorkModel.Model}", chosen.Name);
    }

    [Fact]
    public async Task WorkSession_GoesToTheWorkModelAndLogsWhatItCost()
    {
        var logger = new LinesLogger();
        var work = new FakeWorkModel("Claude API model test", available: true)
        {
            Answer = new WorkAnswer(" world", 1_000, 10, 0.000105m),
        };
        var engine = new OpenAICompatibleSuggestionEngine(
            _client, new InMemoryCredentialStore(null),
            new OpenAICompatibleEndpointSettings(OpenAICompatibleEndpointConfiguration.DefaultBaseUrl, "local-model", OpenAICompatibleApiMode.ChatCompletions),
            logger, isWork: _ => true, workModel: work);

        string text = await engine.GenerateAsync(Request, CancellationToken.None);

        Assert.Equal(" world", text);
        Assert.Empty(_server.Requests);
        Assert.Equal(1, work.Calls);
        Assert.Contains(logger.Lines, l => l.Contains("Claude API model test (work session)")
            && l.Contains("cost=$0.000105 (in=1000, out=10)") && l.Contains("$0.0001 since start"));
    }

    private sealed class FakeWorkModel(string name, bool available) : IWorkModel
    {
        public WorkAnswer Answer { get; init; } = new("");
        public int Calls { get; private set; }
        public string Name => name;
        public bool IsAvailable => available;

        public Task<WorkAnswer> GenerateAsync(
            string systemPrompt, string userMessage, int maxTokens, CancellationToken ct, Action<string>? onPartial = null)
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
