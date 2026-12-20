using Anthropic;
using Anthropic.Helpers;
using Anthropic.Models.Messages;
using Cotabby.Core.Suggestions;

namespace Cotabby.Inference.ClaudeCli;

/// <summary>
/// Claude Haiku through the Claude API, with the key the person stored for work sessions.
/// Streams, so the coordinator can keep a request alive while its words arrive, and reports
/// the tokens and the price of each request.
/// </summary>
public sealed class ClaudeApiWorkModel(IOpenAICompatibleCredentialStore credentials) : IWorkModel
{
    public const string Model = "claude-haiku-5-5";

    // Claude Haiku 5.5, US dollars per million tokens, for prompts up to 100K tokens
    // (beyond that $0.50 / $2.50). A completion prompt stays far below that.
    internal const decimal InputPerMillion = 0.10m;
    internal const decimal OutputPerMillion = 0.50m;
    private const long LongPromptTokens = 100_000;
    internal const decimal LongInputPerMillion = 0.50m;
    internal const decimal LongOutputPerMillion = 2.50m;

    private readonly object _gate = new();
    private (string Key, AnthropicClient Client)? _client;

    public string Name => $"Claude API model {Model}";

    public bool IsAvailable => Key() is not null;

    /// <summary>The price of one request in US dollars.</summary>
    internal static decimal Cost(long inputTokens, long outputTokens)
    {
        bool longPrompt = inputTokens > LongPromptTokens;
        return (inputTokens * (longPrompt ? LongInputPerMillion : InputPerMillion)
            + outputTokens * (longPrompt ? LongOutputPerMillion : OutputPerMillion)) / 1_000_000m;
    }

    public async Task<WorkAnswer> GenerateAsync(
        string systemPrompt, string userMessage, int maxTokens, CancellationToken ct, Action<string>? onPartial = null)
    {
        var client = Client() ?? throw new InvalidOperationException("No Claude API key is stored.");
        var parameters = new MessageCreateParams
        {
            Model = Model,
            // A suggestion is a line at most; thinking would only delay it.
            MaxTokens = Math.Max(maxTokens, 64),
            Thinking = new ThinkingConfigDisabled(),
            System = systemPrompt,
            Messages = [new UserMessageParam { Content = userMessage }],
        };

        var aggregator = new MessageContentAggregator();
        var text = new System.Text.StringBuilder();
        await foreach (var streamEvent in client.Messages.CreateStreaming(parameters, ct).CollectAsync(aggregator).WithCancellation(ct))
        {
            if (streamEvent.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var chunk))
            {
                text.Append(chunk.Text);
                onPartial?.Invoke(text.ToString());
            }
        }
        var message = aggregator.Message();
        long input = message.Usage.InputTokens;
        long output = message.Usage.OutputTokens;
        string answer = string.Concat(message.Content.Select(b => b.Value).OfType<TextBlock>().Select(b => b.Text));
        return new WorkAnswer(answer, input, output, Cost(input, output));
    }

    private string? Key()
    {
        try
        {
            return credentials.ReadApiKey() is { Length: > 0 } key ? key : null;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>One client per stored key, made again when the key changes.</summary>
    private AnthropicClient? Client()
    {
        if (Key() is not { } key) return null;
        lock (_gate)
        {
            if (_client is { } current && current.Key == key) return current.Client;
            var client = new AnthropicClient { ApiKey = key, Timeout = TimeSpan.FromSeconds(20), MaxRetries = 1 };
            _client = (key, client);
            return client;
        }
    }
}
