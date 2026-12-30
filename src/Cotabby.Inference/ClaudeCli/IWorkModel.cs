namespace Cotabby.Inference.ClaudeCli;

/// <summary>What a work model wrote, and what it cost when that is known.</summary>
/// <param name="Text">The raw answer.</param>
/// <param name="InputTokens">Tokens read, or null when the model does not report them.</param>
/// <param name="OutputTokens">Tokens written, or null when the model does not report them.</param>
/// <param name="CostUsd">The request's price in US dollars, or null when it is not billed per request.</param>
/// <param name="CacheReadTokens">Tokens read back from the prompt cache, at a tenth of the input price.</param>
/// <param name="CacheWriteTokens">Tokens written to the prompt cache, at 1.25 times the input price.</param>
public sealed record WorkAnswer(
    string Text,
    long? InputTokens = null,
    long? OutputTokens = null,
    decimal? CostUsd = null,
    long? CacheReadTokens = null,
    long? CacheWriteTokens = null);

/// <summary>Where a work session's requests go instead of the usual endpoint.</summary>
public interface IWorkModel
{
    /// <summary>For the log: the route and the model, as in "Claude API model claude-sonnet-5-6".</summary>
    string Name { get; }

    bool IsAvailable { get; }

    /// <param name="context">What changes seldom between keystrokes (the conversation), sent ahead of
    /// <paramref name="field"/> so it can be cached; null when there is none.</param>
    /// <param name="field">The field's state and the draft, which changes with every keystroke.</param>
    Task<WorkAnswer> GenerateAsync(
        string systemPrompt, string? context, string field, int maxTokens, CancellationToken ct, Action<string>? onPartial = null);
}

/// <summary>The first work model that is available, so the API is used once its key is stored.</summary>
public sealed class FirstAvailableWorkModel(params IWorkModel[] models) : IWorkModel
{
    private IWorkModel? Current => models.FirstOrDefault(m => m.IsAvailable);

    public string Name => Current?.Name ?? "no work model";

    public bool IsAvailable => Current is not null;

    public Task<WorkAnswer> GenerateAsync(
        string systemPrompt, string? context, string field, int maxTokens, CancellationToken ct, Action<string>? onPartial = null) =>
        (Current ?? throw new InvalidOperationException("No work model is available."))
            .GenerateAsync(systemPrompt, context, field, maxTokens, ct, onPartial);
}
