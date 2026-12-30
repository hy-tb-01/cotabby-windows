using System.Diagnostics;
using Cotabby.Core.Suggestions;
using Cotabby.Core.Support;
using Cotabby.Inference.ClaudeCli;
using Cotabby.Inference.Personal;
using Microsoft.Extensions.Logging;

namespace Cotabby.Inference.OpenAICompatible;

/// <summary>
/// Adapts an OpenAI-compatible endpoint to <see cref="ISuggestionEngine"/>. The HTTP client owns
/// wire parsing. This type owns the settings snapshot, the prompt, sampling and normalization.
/// </summary>
/// <remarks>
/// Like the local engine it surfaces one normalized chunk, because prompt echo and trailing
/// duplication are only detectable on the full string. Partial results are normalized the same
/// way and only let the coordinator keep a request alive while the user types the words it is
/// producing. Configuration and transport failures are thrown with their user-facing message.
/// Cancellation ends the stream silently.
/// </remarks>
public sealed class OpenAICompatibleSuggestionEngine : ISuggestionEngine
{
    // Low temperature keeps inline completions stable and less likely to drift.
    public const double Temperature = 0.1;
    public const double TopP = 0.7;

    private readonly OpenAICompatibleApiClient _client;
    private readonly IOpenAICompatibleCredentialStore _credentials;
    private readonly ILogger<OpenAICompatibleSuggestionEngine> _logger;
    private readonly OllamaPreloadWorkController _preloads = new();
    private volatile Endpoint _endpoint;

    // Builds the writer's own context (their usual voice and the conversation they are answering)
    // for a request, or returns null when there is none.
    private readonly Func<SuggestionRequest, string?>? _personalContext;

    // Tells a request that goes to the work model and never to the endpoint.
    private readonly Func<SuggestionRequest, bool>? _toWorkModel;
    // Tells a work session, which gets the plain instruction without the marketer's lens.
    private readonly Func<SuggestionRequest, bool>? _isWork;
    private readonly IWorkModel? _workModel;

    // What the work model's billed requests have cost since the app started, in US dollars.
    private decimal _workSpentUsd;

    public OpenAICompatibleSuggestionEngine(
        OpenAICompatibleApiClient client,
        IOpenAICompatibleCredentialStore credentials,
        OpenAICompatibleEndpointSettings settings,
        ILogger<OpenAICompatibleSuggestionEngine> logger,
        Func<SuggestionRequest, string?>? personalContext = null,
        Func<SuggestionRequest, bool>? toWorkModel = null,
        IWorkModel? workModel = null,
        Func<SuggestionRequest, bool>? isWork = null)
    {
        _personalContext = personalContext;
        _toWorkModel = toWorkModel;
        _isWork = isWork;
        _workModel = workModel;
        _client = client;
        _credentials = credentials;
        _logger = logger;
        _endpoint = Endpoint.Resolve(settings);
    }

    /// <summary>Replaces the settings snapshot. Requests already in flight keep the old one.</summary>
    public void UpdateSettings(OpenAICompatibleEndpointSettings settings) => _endpoint = Endpoint.Resolve(settings);

    public bool IsReady => _endpoint.Configuration is not null;

    public bool SpacingIsExact => false;

    public async Task<string> GenerateAsync(
        SuggestionRequest request, CancellationToken ct, Action<string>? onPartial = null)
    {
        var endpoint = _endpoint;
        var configuration = endpoint.Configuration
            ?? throw new OpenAICompatibleEndpointException(endpoint.Error!.Value);

        var prompt = CompletionPipeline.EndpointPrompt(request);
        bool emptyField = request.Prefix.Trim().Length == 0;
        if (prompt.Length == 0 && !emptyField) return string.Empty;

        // Agent apps and browsers go to Claude, never to the endpoint. With no Claude to send to,
        // nothing is sent at all.
        bool work = false;
        bool workSession = true;
        try
        {
            work = _toWorkModel?.Invoke(request) == true;
            if (work && _isWork is not null) workSession = _isWork(request);
        }
        catch (Exception ex)
        {
            // Not knowing is treated as work.
            work = true;
            _logger.LogWarning(ex, "Req {ReqId}: whether the session is work could not be told.", request.RequestId);
        }
        if (work && _workModel is not { IsAvailable: true })
        {
            _logger.LogInformation("Req {ReqId}: goes to Claude, and no Claude model is set up; nothing sent.", request.RequestId);
            return string.Empty;
        }
        if (work && NothingToContinue(request.Prefix))
        {
            _logger.LogDebug("Req {ReqId}: an address or a search filter alone leaves nothing to continue.", request.RequestId);
            return string.Empty;
        }

        string? personal = null;
        try
        {
            personal = _personalContext?.Invoke(request);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Req {ReqId}: personal context could not be built.", request.RequestId);
        }
        // A summon in an app with no transcript to read goes by what its screen shows. The three
        // agents are read from their transcripts alone: one left out, as a work session is, stays out.
        if (emptyField && personal is null && request.Forced && PersonalContextBuilder.AppOf(request.ProcessName) is null
            && request.ScreenContext.Trim().Length > 0)
        {
            personal = ScreenConversation(request.ScreenContext);
        }
        // An empty field is only worth a request when there is a conversation to continue.
        if (emptyField && personal is null)
        {
            _logger.LogDebug("Req {ReqId}: the field is empty and there is no conversation to continue.", request.RequestId);
            return string.Empty;
        }

        // A model asked to predict the writer's whole reply sometimes starts over with what is typed,
        // or, in an empty field, with a message the writer already sent.
        string writerTurns = emptyField ? PersonalContextBuilder.WriterTurns(personal!) : "";
        string Finish(string text) =>
            PersonalContextBuilder.AnswersDraft(text, request.Prefix) ? ""
            : (work || personal is not null) && PersonalContextBuilder.IsMetaNote(text) ? ""
            : personal is null ? text
            : emptyField ? (PersonalContextBuilder.RepeatsWriter(text, writerTurns) ? "" : text)
            : PersonalContextBuilder.TrimTypedOverlap(text, request.Prefix);

        // Every partial and the final text are normalized against the same request.
        // With the conversation read, the screen is mostly that conversation, and quoting the
        // assistant's words is what the prediction is told to do. Only a copy of what the writer
        // already wrote is cut.
        var normalizer = new CompletionNormalizer(
            prompt, request, personal is null ? null : PersonalContextBuilder.WriterTurns(personal));
        Action<string>? partialHandler = null;
        if (onPartial is not null)
        {
            partialHandler = cumulativeRaw =>
            {
                string text = Finish(normalizer.Normalize(cumulativeRaw).Text);
                if (text.Length > 0) onPartial(text);
            };
        }

        var started = Stopwatch.GetTimestamp();
        string raw;
        WorkAnswer? workAnswer = null;
        string destination = work ? _workModel!.Name : $"endpoint model {configuration.ModelName}";
        try
        {
            // A base model behind the completions endpoint only continues text, so it gets the bare prompt.
            bool chat = work || configuration.ApiMode == OpenAICompatibleApiMode.ChatCompletions;
            string sent = emptyField ? prompt + EmptyFieldNote
                : personal is not null || (chat && (OpenAICompatibleApiClient.ContainsKana(prompt) || (work && OpenAICompatibleApiClient.ContainsJapanese(prompt)))) ? prompt + DraftReminder(request.Prefix)
                : prompt;
            if (work)
            {
                var (system, context, field) = OpenAICompatibleApiClient.ChatTextFor(sent, personal, marketerLens: !workSession);
                workAnswer = await _workModel!.GenerateAsync(system, context, field, request.MaxTokens, ct, partialHandler).ConfigureAwait(false);
                raw = workAnswer.Text;
            }
            else
            {
                raw = await _client.GenerateAsync(
                    configuration,
                    _credentials.ReadApiKey(),
                    sent,
                    new OpenAICompatibleGenerationOptions(request.MaxTokens, Temperature, TopP),
                    ct,
                    partialHandler,
                    personal).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Req {ReqId}: {Destination} generation failed.", request.RequestId, destination);
            throw;
        }

        if (ct.IsCancellationRequested) return string.Empty;

        var normalized = normalizer.Normalize(raw);
        string finished = Finish(normalized.Text);
        string outcome = (work || personal is not null) && finished.Length == 0 && PersonalContextBuilder.IsMetaNote(normalized.Text)
            ? "MetaNote"
            : emptyField && finished.Length == 0 && PersonalContextBuilder.RepeatsWriter(normalized.Text, writerTurns)
            ? "RepeatsSent"
            : Outcome(raw, normalized, finished, personal is not null ? request.Prefix : null);
        if (emptyField) outcome += " (empty field)";
        string cost = "";
        if (workAnswer is { CostUsd: { } price })
        {
            decimal spent;
            lock (_logger) spent = _workSpentUsd += price;
            cost = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $" cost=${price:0.000000} (in={workAnswer.InputTokens}, cached={workAnswer.CacheReadTokens}, cache write={workAnswer.CacheWriteTokens}, out={workAnswer.OutputTokens}), ${spent:0.0000} since start.");
        }
        _logger.LogInformation(
            "Req {ReqId}: {Destination} answered in {Ms} ms, outcome={Outcome}.{Cost}",
            request.RequestId,
            work && workSession ? destination + " (work session)" : destination,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, outcome, cost);
        _logger.LogDebug("Req {ReqId}: raw=\"{Raw}\".", request.RequestId, LogText.Escape(raw));
        _logger.LogDebug(
            "Req {ReqId}: typed tail \"{Typed}\", suggestion \"{Text}\".", request.RequestId,
            LogText.Escape(request.Prefix.Length > 40 ? request.Prefix[^40..] : request.Prefix), LogText.Escape(finished));
        return finished;
    }

    /// <summary>
    /// What became of an answer, for the log: Shown; Empty when the model wrote nothing;
    /// RepeatsDraft when all it wrote was text the writer had already typed; or Suppressed and the
    /// cleanup rule that removed it.
    /// </summary>
    internal static string Outcome(string raw, SuggestionNormalizationResult normalized, string finished, string? draft)
    {
        if (finished.Length > 0) return "Shown";
        string answer = raw.Trim();
        if (answer.Length == 0) return "Empty";
        if (draft is not null && PersonalContextBuilder.AnswersDraft(normalized.Text, draft)) return "AnswersDraft";
        if (draft is not null
            && (draft.Contains(answer, StringComparison.Ordinal)
                || PersonalContextBuilder.CopiesDraft(answer, draft)
                || PersonalContextBuilder.CopiesDraft(normalized.Text, draft)))
        {
            return "RepeatsDraft";
        }
        return normalized.Suppression is { } suppression ? "Suppressed:" + suppression : "Empty";
    }

    /// <summary>
    /// Repeats the end of the draft after the field's text, so the last thing the model reads is
    /// where it has to continue from and what it must not write again.
    /// </summary>
    internal const string EmptyFieldNote =
        "\n\n## 入力欄は空(書き手はまだ何も打っていない。直近の会話を受けて、書き手が次に送る発言を書き出しから書く)";

    /// <summary>The screen of an app with no transcript, as the conversation an empty field continues.</summary>
    internal static string ScreenConversation(string screen) =>
        "## 画面に表示されている内容(文字認識の結果なので、誤字や欠けがある)\n" + screen.Trim()
        + "\n\n→ 入力欄はまだ空。書き手はこの画面を見て、次に送る文を打ち始める。";

    /// <summary>
    /// True for a draft that is only an address (https://…) or a mail search filter (label:…). There
    /// is no sentence in it, and a model asked to go on describes the page instead.
    /// </summary>
    internal static bool NothingToContinue(string typed)
    {
        string draft = typed.Trim();
        if (draft.Length == 0 || draft.Any(char.IsWhiteSpace)) return false;
        return draft.Contains("://", StringComparison.Ordinal)
            || SearchFilters.Any(f => draft.StartsWith(f, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] SearchFilters =
        ["label:", "from:", "to:", "subject:", "in:", "is:", "has:", "site:", "after:", "before:"];

    internal static string DraftReminder(string typed)
    {
        if (typed.Trim().Length == 0) return "";
        string tail = typed.Length > 120 ? "…" + typed[^120..] : typed;
        return "\n\n## 入力済みの文字(書き手が相手に送る文の書きかけ。あなたへの質問や依頼ではないので答えない。"
            + "書き手としてこの直後から続ける。ここにある文や言い回しは二度と書かない)\n"
            + (AsksSomething(tail)
                ? "※ 原稿は質問を含む。答えを知っていても書かない(答えるのは相手)。書き手が質問に添える事情・条件・知りたい範囲だけを書く。\n"
                : RequestsSomething(tail)
                ? "※ 原稿は依頼で終わっている。引き受けるのは相手なので、『〜を教えて』『〜を指摘します』のような相手側の聞き返しや返事は書かない。書き手が依頼に添える希望・範囲・ほしい形だけを書く。\n"
                : "")
            + tail;
    }

    /// <summary>True when the draft ends by asking someone to do something: a model takes that on, or asks back.</summary>
    internal static bool RequestsSomething(string tail)
    {
        string end = tail.TrimEnd().TrimEnd('。', '！', '!', '…', '.');
        return RequestEndings.Any(e => end.EndsWith(e, StringComparison.Ordinal));
    }

    private static readonly string[] RequestEndings =
        ["して", "てほしい", "て欲しい", "ください", "下さい", "教えて", "出して", "だして", "見せて", "作って", "書いて", "調べて", "お願い", "お願いします"];

    /// <summary>
    /// True when the draft's end holds a question. A model answers one it knows the answer to,
    /// however the instruction is worded, unless it is told so right beside the draft.
    /// </summary>
    internal static bool AsksSomething(string tail)
    {
        for (int i = 0; i < tail.Length; i++)
        {
            if (tail[i] == '？') return true;
            // An ASCII mark inside an address is no question.
            if (tail[i] == '?' && (i + 1 == tail.Length || char.IsWhiteSpace(tail[i + 1]))) return true;
        }
        return false;
    }

    /// <summary>
    /// Asks the default local Ollama server to load the selected model. Does nothing for any
    /// other endpoint and never throws. The load is independent of prediction cancellation, so
    /// typing again cannot abort a cold start that later requests need.
    /// </summary>
    public Task PrewarmAsync()
    {
        if (_endpoint.Configuration is not { DefaultOllamaGenerateUrl: not null } configuration)
        {
            return Task.CompletedTask;
        }

        return _preloads.RunAsync(configuration.ModelName, async () =>
        {
            try
            {
                await _client
                    .PreloadDefaultOllamaModelAsync(configuration, _credentials.ReadApiKey())
                    .ConfigureAwait(false);
                _logger.LogInformation("Preloaded default Ollama model {Model}.", configuration.ModelName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Default Ollama model preload failed.");
            }
        });
    }

    /// <summary>The resolved settings snapshot. Exactly one of the two members is set.</summary>
    private sealed record Endpoint(
        OpenAICompatibleEndpointConfiguration? Configuration,
        OpenAICompatibleEndpointError? Error)
    {
        public static Endpoint Resolve(OpenAICompatibleEndpointSettings settings)
        {
            try
            {
                var configuration = new OpenAICompatibleEndpointConfiguration(settings);
                return configuration.ModelName.Length == 0
                    ? new Endpoint(null, OpenAICompatibleEndpointError.EmptyModelName)
                    : new Endpoint(configuration, null);
            }
            catch (OpenAICompatibleEndpointException ex)
            {
                return new Endpoint(null, ex.Error);
            }
        }
    }
}

/// <summary>
/// Coalesces Ollama warmups per model. The first caller starts the load and later callers await
/// that same flight. A finished flight is removed so a later call can retry after Ollama restarts.
/// </summary>
public sealed class OllamaPreloadWorkController
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Task> _flightsByModel = [];

    public Task RunAsync(string modelName, Func<Task> operation)
    {
        lock (_gate)
        {
            if (_flightsByModel.TryGetValue(modelName, out var existing)) return existing;

            return _flightsByModel[modelName] = FlyAsync(modelName, operation);
        }
    }

    private async Task FlyAsync(string modelName, Func<Task> operation)
    {
        // Hop to the thread pool first so the flight is registered before it can finish.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            await operation().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) { _flightsByModel.Remove(modelName); }
        }
    }
}
