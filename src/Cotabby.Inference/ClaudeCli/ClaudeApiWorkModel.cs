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

    // Prompt cache, 5-minute entries: a read is a tenth of the input price, a write 1.25 times it.
    private const decimal CacheReadFactor = 0.1m;
    private const decimal CacheWriteFactor = 1.25m;

    /// <summary>
    /// The least the model may write. The suggestion is cut to a line or a sentence afterwards, and a
    /// stop at the cap mid-sentence leaves less to show, so leave it room; it usually stops far sooner.
    /// </summary>
    internal const int MinOutputTokens = 256;

    private readonly object _gate = new();
    private (string Key, AnthropicClient Client)? _client;

    public string Name => $"Claude API model {Model}";

    public bool IsAvailable => Key() is not null;

    /// <summary>The price of one request in US dollars.</summary>
    /// <param name="inputTokens">Uncached input tokens, as usage reports them (cache tokens are counted apart).</param>
    internal static decimal Cost(long inputTokens, long outputTokens, long cacheReadTokens = 0, long cacheWriteTokens = 0)
    {
        bool longPrompt = inputTokens + cacheReadTokens + cacheWriteTokens > LongPromptTokens;
        decimal input = longPrompt ? LongInputPerMillion : InputPerMillion;
        decimal output = longPrompt ? LongOutputPerMillion : OutputPerMillion;
        return (inputTokens * input
            + cacheReadTokens * input * CacheReadFactor
            + cacheWriteTokens * input * CacheWriteFactor
            + outputTokens * output) / 1_000_000m;
    }

    public async Task<WorkAnswer> GenerateAsync(
        string systemPrompt, string? context, string field, int maxTokens, CancellationToken ct, Action<string>? onPartial = null)
    {
        // Two cache breakpoints: the system prompt, which never changes, and the conversation, which
        // changes only when a turn is added. The field comes last, uncached, since every keystroke changes it.
        var content = new List<ContentBlockParam>();
        if (!string.IsNullOrEmpty(context))
        {
            content.Add(new TextBlockParam { Text = context, CacheControl = new CacheControlEphemeral() });
        }
        content.Add(new TextBlockParam { Text = field });
        var client = Client() ?? throw new InvalidOperationException("No Claude API key is stored.");
        var parameters = new MessageCreateParams
        {
            Model = Model,
            // A suggestion is a line at most; thinking would only delay it.
            MaxTokens = Math.Max(maxTokens, MinOutputTokens),
            Thinking = new ThinkingConfigDisabled(),
            System = new List<TextBlockParam> { new() { Text = systemPrompt, CacheControl = new CacheControlEphemeral() } },
            Messages = [new UserMessageParam { Content = content }],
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
        long cacheRead = message.Usage.CacheReadInputTokens ?? 0;
        long cacheWrite = message.Usage.CacheCreationInputTokens ?? 0;
        string answer = string.Concat(message.Content.Select(b => b.Value).OfType<TextBlock>().Select(b => b.Text));
        return new WorkAnswer(answer, input, output, Cost(input, output, cacheRead, cacheWrite), cacheRead, cacheWrite);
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
