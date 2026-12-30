using Anthropic;
using Anthropic.Helpers;
using Anthropic.Models.Messages;
using Cotabby.Core.Suggestions;
using Cotabby.Inference.Personal;

namespace Cotabby.Inference.ClaudeCli;

/// <summary>A Claude model as the API bills and runs it. Prices are US dollars per million tokens.</summary>
/// <param name="CacheReadPerMillion">Input read back from the prompt cache.</param>
/// <param name="AlwaysThinks">Thinking cannot be turned off, so it is held down by effort and by instruction.</param>
/// <param name="LongInputPerMillion">Input price for prompts over 100K tokens, where it differs.</param>
/// <param name="LongOutputPerMillion">Output price for prompts over 100K tokens, where it differs.</param>
public sealed record ClaudeModel(
    string Id, decimal InputPerMillion, decimal OutputPerMillion, decimal CacheReadPerMillion, bool AlwaysThinks,
    decimal? LongInputPerMillion = null, decimal? LongOutputPerMillion = null)
{
    public static readonly ClaudeModel Haiku = new("claude-haiku-5-5", 0.10m, 0.50m, 0.01m, false, 0.50m, 2.50m);
    public static readonly ClaudeModel Sonnet = new("claude-sonnet-5-6", 2m, 10m, 0.10m, true);

    // Prompt cache entries of 5 minutes: a write is 1.25 times the input price.
    private const decimal CacheWriteFactor = 1.25m;
    private const long LongPromptTokens = 100_000;

    /// <summary>The price of one request in US dollars.</summary>
    /// <param name="inputTokens">Uncached input tokens, as usage reports them (cache tokens are counted apart).</param>
    internal decimal Cost(long inputTokens, long outputTokens, long cacheReadTokens = 0, long cacheWriteTokens = 0)
    {
        bool longPrompt = inputTokens + cacheReadTokens + cacheWriteTokens > LongPromptTokens;
        decimal input = longPrompt ? LongInputPerMillion ?? InputPerMillion : InputPerMillion;
        decimal output = longPrompt ? LongOutputPerMillion ?? OutputPerMillion : OutputPerMillion;
        decimal cacheRead = CacheReadPerMillion * input / InputPerMillion;
        return (inputTokens * input
            + cacheReadTokens * cacheRead
            + cacheWriteTokens * input * CacheWriteFactor
            + outputTokens * output) / 1_000_000m;
    }
}

/// <summary>
/// Claude through the Claude API, with the key the person stored for work sessions.
/// Streams, so the coordinator can keep a request alive while its words arrive, and reports
/// the tokens and the price of each request.
/// </summary>
public sealed class ClaudeApiWorkModel(IOpenAICompatibleCredentialStore credentials, ClaudeModel model) : IWorkModel
{
    /// <summary>
    /// The least the model may write. The suggestion is cut to a line or a sentence afterwards, and a
    /// stop at the cap mid-sentence leaves less to show, so leave it room; it usually stops far sooner.
    /// </summary>
    internal const int MinOutputTokens = 256;

    // Thinking counts against the cap, and would leave an empty answer if it used it up.
    private const int MinOutputTokensThinking = 1024;

    // From Anthropic's prompting guide for Claude Sonnet 5.6, whose thinking cannot be disabled.
    private const string MinimalThinking =
        "\nUse absolutely minimal thinking, however long or hard the request is. Go on instinct and reply immediately. " +
        "Even one line of thinking is a noticeable delay.";

    private readonly object _gate = new();
    private (string Key, AnthropicClient Client)? _client;

    public string Name => $"Claude API model {model.Id}";

    public bool IsAvailable => Key() is not null;

    public async Task<WorkAnswer> GenerateAsync(
        string systemPrompt, string? context, string field, int maxTokens, CancellationToken ct, Action<string>? onPartial = null)
    {
        // Cache breakpoints: the system prompt, which never changes; the voice samples, which every
        // conversation shares; and the conversation, which changes only when a turn is added. The
        // field comes last, uncached, since every keystroke changes it.
        var content = new List<ContentBlockParam>();
        if (!string.IsNullOrEmpty(context))
        {
            foreach (var part in CacheParts(context)) content.Add(new TextBlockParam { Text = part, CacheControl = new CacheControlEphemeral() });
        }
        content.Add(new TextBlockParam { Text = field });
        var client = Client() ?? throw new InvalidOperationException("No Claude API key is stored.");
        var parameters = new MessageCreateParams
        {
            Model = model.Id,
            // A suggestion is a line at most; thinking would only delay it.
            MaxTokens = Math.Max(maxTokens, model.AlwaysThinks ? MinOutputTokensThinking : MinOutputTokens),
            Thinking = model.AlwaysThinks ? new ThinkingConfigAdaptive() : new ThinkingConfigDisabled(),
            System = new List<TextBlockParam> { new() { Text = model.AlwaysThinks ? systemPrompt + MinimalThinking : systemPrompt, CacheControl = new CacheControlEphemeral() } },
            Messages = [new UserMessageParam { Content = content }],
        };
        if (model.AlwaysThinks) parameters = parameters with { OutputConfig = new OutputConfig { Effort = Effort.Low } };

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
        return new WorkAnswer(answer, input, output, model.Cost(input, output, cacheRead, cacheWrite), cacheRead, cacheWrite);
    }

    /// <summary>The context cut where the open conversation starts, so a new turn leaves what is before it cached.</summary>
    internal static IReadOnlyList<string> CacheParts(string context)
    {
        int at = context.IndexOf(PersonalContextBuilder.ConversationHeading, StringComparison.Ordinal);
        return at > 0 ? [context[..at], context[at..]] : [context];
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
