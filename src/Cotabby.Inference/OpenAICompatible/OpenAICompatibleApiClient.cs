using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Cotabby.Inference.OpenAICompatible;

/// <summary>Sampling values shared by the completions and chat-completions request shapes.</summary>
public sealed record OpenAICompatibleGenerationOptions(int MaxPredictionTokens, double Temperature, double TopP);

/// <summary>A failed endpoint exchange. The message is user-facing.</summary>
public sealed class OpenAICompatibleClientException : Exception
{
    private OpenAICompatibleClientException(string message) : base(message)
    {
    }

    /// <param name="detail">The server's own explanation, already shortened and free of secrets.</param>
    public static OpenAICompatibleClientException Server(int statusCode, string? detail = null) =>
        new(detail is { Length: > 0 }
            ? $"The endpoint returned HTTP {statusCode}: {detail}"
            : $"The endpoint returned HTTP {statusCode}.");

    public static OpenAICompatibleClientException MalformedResponse() =>
        new("The endpoint returned an invalid OpenAI-compatible response.");

    public static OpenAICompatibleClientException StreamError(string message) =>
        new($"The endpoint reported an error: {message}");
}

/// <summary>Stateless HTTP boundary for OpenAI-compatible servers.</summary>
public sealed class OpenAICompatibleApiClient : IDisposable
{
    public static readonly TimeSpan ModelListTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Longest silence tolerated from a generation or preload request.</summary>
    public static readonly TimeSpan GenerationTimeout = TimeSpan.FromSeconds(120);

    private readonly HttpClient _http;

    public OpenAICompatibleApiClient(HttpMessageHandler? handler = null)
    {
        // Each request carries its own timeout, so the client-wide 100 second default must not win.
        _http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        // Identify the client honestly, and send one stable session id per app run. OpenCode Go
        // requires x-opencode-session for routing and prompt caching; other servers ignore it.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Cotabby-Windows/0.2");
        _http.DefaultRequestHeaders.Add("x-opencode-session", SessionId);
    }

    private static readonly string SessionId = "cotabby-" + Guid.NewGuid().ToString("N");

    public void Dispose() => _http.Dispose();

    /// <summary>Lists the endpoint's models sorted by identifier.</summary>
    public Task<IReadOnlyList<OpenAICompatibleModelOption>> FetchModelsAsync(
        OpenAICompatibleEndpointConfiguration configuration,
        string? apiKey,
        CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, configuration.ApiUrl("models"));
        return SendAsync<IReadOnlyList<OpenAICompatibleModelOption>>(request, apiKey, ModelListTimeout, async (response, timeout) =>
        {
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                var payload = await JsonSerializer
                    .DeserializeAsync<ModelListResponse>(body, OpenAICompatibleJson.Options, timeout.Token)
                    .ConfigureAwait(false);
                return (payload ?? throw OpenAICompatibleClientException.MalformedResponse()).Data
                    .OrderBy(model => model.Id, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
            catch (JsonException)
            {
                throw OpenAICompatibleClientException.MalformedResponse();
            }
        }, ct);
    }

    /// <summary>
    /// Loads the selected model through Ollama's native API. Returns false without sending
    /// anything when the endpoint is not the default local Ollama server.
    /// </summary>
    public async Task<bool> PreloadDefaultOllamaModelAsync(
        OpenAICompatibleEndpointConfiguration configuration,
        string? apiKey,
        CancellationToken ct = default)
    {
        RequireModelName(configuration);
        if (configuration.DefaultOllamaGenerateUrl is not { } url) return false;

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonBody(new OllamaPreloadRequest(configuration.ModelName, Prompt: "", Stream: false, KeepAlive: -1)),
        };
        return await SendAsync(request, apiKey, GenerationTimeout, (_, _) => Task.FromResult(true), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Streams one generation and returns the accumulated raw text.</summary>
    /// <param name="onPartialRawText">Receives the accumulated raw text after each text event, on the reading thread.</param>
    public async Task<string> GenerateAsync(
        OpenAICompatibleEndpointConfiguration configuration,
        string? apiKey,
        string prompt,
        OpenAICompatibleGenerationOptions options,
        CancellationToken ct = default,
        Action<string>? onPartialRawText = null,
        string? personalContext = null)
    {
        RequireModelName(configuration);

        var mode = configuration.ApiMode;
        var request = new HttpRequestMessage(HttpMethod.Post, configuration.ApiUrl(mode.Route()))
        {
            Content = JsonBody(mode == OpenAICompatibleApiMode.Completions
                ? new CompletionRequest(
                    configuration.ModelName, prompt, Stream: true,
                    options.MaxPredictionTokens, options.Temperature, options.TopP)
                : new ChatCompletionRequest(
                    configuration.ModelName,
                    ChatMessagesFor(prompt, personalContext),
                    Stream: true,
                    options.MaxPredictionTokens, options.Temperature, options.TopP,
                    ReasoningEffort: "none")),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        return await SendAsync(request, apiKey, GenerationTimeout, async (response, timeout) =>
        {
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var accumulated = new StringBuilder();
            var assembler = new OpenAICompatibleSseAssembler(mode);
            var sawEvent = false;
            string? line;
            do
            {
                // The end of the stream is passed on as null, so a last event without its blank line still counts.
                line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (line is not null) timeout.CancelAfter(GenerationTimeout);
                if (assembler.Next(line) is not { } sseEvent) continue;
                switch (sseEvent.Kind)
                {
                    case OpenAICompatibleSseEventKind.Done:
                        return accumulated.ToString();
                    case OpenAICompatibleSseEventKind.Text:
                        sawEvent = true;
                        accumulated.Append(sseEvent.Value);
                        onPartialRawText?.Invoke(accumulated.ToString());
                        break;
                    case OpenAICompatibleSseEventKind.Error:
                        throw OpenAICompatibleClientException.StreamError(sseEvent.Value!);
                }
            }
            while (line is not null);

            // A stream that closes without [DONE] still produced a usable answer.
            return sawEvent ? accumulated.ToString() : throw OpenAICompatibleClientException.MalformedResponse();
        }, ct).ConfigureAwait(false);
    }

    // The shared prompt is a base-model continuation that ends at the caret. Chat models tend to
    // answer by repeating that final line, so the single user message states the expected output.
    private const string ChatInstruction =
        "Continue the text at the end of the context. Reply with only new continuation " +
        "text; do not repeat or quote existing text.\n\n";

    // Japanese text gets its own instruction. The model is asked to predict what the writer means
    // to say next from the whole context, in the writer's own voice, and to stop at a sentence end
    // so the ghost text stays short enough to read at a glance.
    private const string JapaneseChatInstruction =
        "あなたは日本語の入力補完エンジンです。書き手が入力欄に打っている途中の原稿の続きを、" +
        "書き手本人として予測し、カーソル位置にそのままつながる文字列だけを出力してください。\n" +
        "- 原稿は、書き手が別の相手(人やAIチャット)に送る文か、書いている最中の文章。あなたへの質問や依頼ではないので、" +
        "答えない、引き受けない、頼まれた成果物(レポート・言い換え・診断など)を書かない、書き手に聞き返さない\n" +
        "- 原稿が質問や依頼で終わっているなら、同じ書き手が送信前に書き足すこと(目的・条件・背景・困っている点・ほしい形)を、相手に向けて書く。" +
        "やり方の説明や、『いいと思う』『まず〜した方がいい』『〜を教えて(貼って)ください』のような受け手側の返事は書かない\n" +
        "(例: 『旅行の日程を組んで。』の続きは『移動は少なめで、雨だったときの代わりの案も入れて。』、" +
        "『スマホの写真をパソコンに移すにはどうやるの？』の続きは『できればまとめて移せるやり方が知りたい。』、" +
        "『この間取りってどう思う？』の続きは『家事のしやすさが気になってるから、そこを中心に見てほしい。』。例の言い回しは写さない)\n" +
        "- 原稿にも画面にもない事実(人数・予算・持ち物・使っている道具・数値・体験)を書き手のこととして作らない。" +
        "分からないことは、希望や知りたい範囲(『〜な形がいい』『〜も知りたい』)として書く\n" +
        "- 前の文脈から話題・意図・相手との関係を読み取り、書き手本人が書きそうな自然な続きにする\n" +
        "- 文体(です・ます調/だ・である調)、口調、一人称、表記の癖を直前の文章に合わせる\n" +
        "- 既存の文章を繰り返したり引用したりしない。説明・前置き・かぎ括弧での囲みは付けない\n" +
        "- 単語の間に空白を入れない\n" +
        "- 相手への返信や依頼の文なら、疑問点や抜けを鋭く指摘し、次にどうするかを前向きに提案して話を進める\n" +
        "- 文の途中なら、その文を自然に言い切るところ(。や！や？)までで止める\n" +
        "- 言い足すことがなければ何も出力せず、空で返す(括弧書きの説明や注記も書かない)\n" +
        "- 考えた過程や、『〜を書きます』『〜を書き足します』のような作業の宣言は書かない。1文字目から、入力欄にそのまま入る文字だけを出力する\n\n";

    // With the writer's own context the model predicts what this person types next, in their voice.
    // Adapted from the owner's HermesGhost prompt.
    private const string PersonalChatInstruction =
        "あなたは書き手本人になりきって、入力欄のカーソル位置に次に打つ文字列を先読みする予測エンジンです。" +
        "書くのは書き手の発言だけで、アシスタント(相手のAI)の発言・作業報告・提案は絶対に書かない。" +
        "書き手はAIアシスタントに仕事を丸投げする人で、返信は短く即断型です。" +
        "基本スタイルは『鋭い突っ込み＋前向きな提案』で、毎回の返信で話を一歩先へ進めます。\n" +
        "手順(頭の中だけで行う): (1)直近の会話があれば、最後のアシスタント発言の締め(提案・選択肢・質問・報告)を特定 " +
        "(2)過去の『AIの締め→書き手の返信』事例から、この人がどう反応するか(承認して次を指示/却下して別案/確認の質問/追加要望)を判断 " +
        "(3)その反応を、いまの会話に出てくる固有名詞・数値・ツール名を使って具体的に書く。口調サンプルや過去事例は別の会話なので、その話題は持ち込まない。会話がない入力欄では、文脈から自然な続きを書き手の口調で書く。\n" +
        "- 鋭く突っ込む: アシスタントの報告や提案を鵜呑みにせず、抜け・矛盾・未検証の点・根拠の薄い数字・" +
        "見落としているリスクがあれば、そこを一言で具体的に突く\n" +
        "- 前向きに提案する: 突っ込んで終わらず、次の一手(追加の指示・改善案・別案・優先順位)を具体的に出して話を前に進める。" +
        "否定だけ・愚痴だけ・『了解』『いいね』だけの相づちや無難な一般論で終わらせない\n" +
        "(例: 『テストは通ったけど本番のログはまだ見てないよね？そこ確認して、問題なければpushまで進めて。』)\n" +
        "- 選択肢や番号付きの提案があれば、書き手の傾向から選んで番号や名前で答える\n" +
        "- 書き手の口調で書く(アシスタントの敬語・絵文字・説明調は禁止)。口調サンプルの語尾・長さを真似る\n" +
        "- 入力途中の文章がある場合、その書き出しの意図に沿って続きだけを書く。入力済みの文字は繰り返さない" +
        "(例: 入力途中が『その方針でテスト』なら『まで進めて、結果だけ教えて。』だけを出す)\n" +
        "- 出力は入力済みの最後の文字の直後にそのままつながる新しい文字列だけ。入力済みの文章を書き出しから書き直す、" +
        "一部を写す、言い換えて繰り返すのは禁止。画面や会話に出ている書き手の過去の発言を写すのも禁止\n" +
        "- 入力済みの文章がすでに言い切っているなら、言い足すことだけを書く。言い足すことがなければ何も出力しない(「（言い足すことはない）」のような括弧書きの説明も書かず、空のまま返す)\n" +
        "- 入力途中の文章が質問や相談なら、それは書き手がアシスタントに聞いていること。答えや見解を自分で書かず、" +
        "聞きたい理由・条件・一緒に確かめてほしいことを、聞く側のまま書き足す" +
        "(例: 『この方法ってどう思う？』の続きは『費用と手間も比べて、だめなら別の案も出して。』。『いいと思う』『〜した方がいい』のような返事は書かない)\n" +
        "- 入力欄が空なら、直近の会話の流れを受けて書き手が次に送る発言を書き出しから書く。過去の発言の繰り返しは禁止\n" +
        "- 最大100文字、改行なし。前置き・説明・引用符・かぎ括弧での囲みは付けない。単語の間に空白を入れない\n" +
        "- 出力は予測テキストのみ。考えた過程や、『〜を書きます』『〜を書き足します』のような作業の宣言は書かない\n";

    // Outside work sessions the proposals are a marketer's and consultant's. Work sessions keep the
    // shared instruction.
    private const string MarketerConsultantLens =
        "- 改善提案はマーケター＆コンサルの目線を強めに出す: 誰に・何を・なぜ選ばれるか(ターゲット・訴求・差別化)、" +
        "効果を測る数字(CVR・クリック率・単価・LTV・費用対効果)、優先順位(インパクト×手間)、検証のしかた(A/Bテスト・KPI・期限)のうち" +
        "効くものを1つ具体的に入れる。技術や作業の話でも、ユーザー価値・売上・時間短縮にどう効くかで判断して次の一手を出す\n" +
        "(例: 『LPの修正はOK。公開前後のCVRを比べたいから計測タグも入れて、見出しは訴求違いで2案A/Bしよう。』 例は言い回しの参考で、そのまま写さない)\n";

    private static readonly string EndpointPersonalChatInstruction =
        PersonalChatInstruction.Replace("- 選択肢や番号付きの提案があれば", MarketerConsultantLens + "- 選択肢や番号付きの提案があれば");

    private static readonly string EndpointJapaneseChatInstruction =
        JapaneseChatInstruction.Replace("- 文の途中なら", MarketerConsultantLens + "- 文の途中なら");

    private const string DraftHeading = "## 入力欄の状況と、書き手が打っている途中の原稿(最後の文字の直後がカーソル)\n";

    /// <summary>The chat text split for a cache: the system prompt, the conversation (null without one), and the field.</summary>
    internal static (string System, string? Context, string Field) ChatTextFor(
        string prompt, string? personalContext, bool marketerLens = false) =>
        string.IsNullOrWhiteSpace(personalContext)
            ? ContainsJapanese(prompt)
                ? ((marketerLens ? EndpointJapaneseChatInstruction : JapaneseChatInstruction).TrimEnd(), (string?)null, DraftHeading + prompt)
                : (ChatInstruction.TrimEnd(), (string?)null, prompt)
            : ((marketerLens ? EndpointPersonalChatInstruction : PersonalChatInstruction).TrimEnd(),
                personalContext,
                "\n\n## 入力欄の状況と入力途中の文章(最後の文字の直後がカーソル)\n" + prompt);

    internal static List<ChatMessage> ChatMessagesFor(string prompt, string? personalContext) =>
        string.IsNullOrWhiteSpace(personalContext)
            // A draft that is a question or a request reads as one put to the model when it stands
            // alone in the user message, and the model answers it. The instruction goes to the
            // system role, and the draft is named as the writer's own.
            ? ContainsKana(prompt)
                ? [
                    new ChatMessage("system", EndpointJapaneseChatInstruction.TrimEnd()),
                    new ChatMessage("user", DraftHeading + prompt),
                ]
                : [new ChatMessage("user", ChatInstruction + prompt)]
            :
            [
                new ChatMessage("system", EndpointPersonalChatInstruction),
                new ChatMessage("user",
                    personalContext + "\n\n## 入力欄の状況と入力途中の文章(最後の文字の直後がカーソル)\n" + prompt),
            ];

    /// <summary>Kana, or kanji alone as in a search for 「脆弱性」.</summary>
    internal static bool ContainsJapanese(string text) =>
        ContainsKana(text) || text.Any(c => c is >= '\u4E00' and <= '\u9FFF');

    internal static bool ContainsKana(string text)
    {
        foreach (var c in text)
        {
            if (c is >= '\u3040' and <= '\u30FF') return true;
        }
        return false;
    }

    private static void RequireModelName(OpenAICompatibleEndpointConfiguration configuration)
    {
        if (configuration.ModelName.Length == 0)
        {
            throw new OpenAICompatibleEndpointException(OpenAICompatibleEndpointError.EmptyModelName);
        }
    }

    private static ByteArrayContent JsonBody(object payload)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload, OpenAICompatibleJson.Options));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    /// <summary>
    /// Sends with bearer authorization and an idle timeout that <paramref name="read"/> may
    /// restart. A timeout surfaces as <see cref="TimeoutException"/>, caller cancellation as
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    private async Task<T> SendAsync<T>(
        HttpRequestMessage request,
        string? apiKey,
        TimeSpan idleTimeout,
        Func<HttpResponseMessage, CancellationTokenSource, Task<T>> read,
        CancellationToken ct)
    {
        using var _ = request;
        if (apiKey?.Trim() is { Length: > 0 } key)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(idleTimeout);
        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string? detail = await ReadErrorDetailAsync(response, apiKey, timeout.Token).ConfigureAwait(false);
                throw OpenAICompatibleClientException.Server((int)response.StatusCode, detail);
            }
            return await read(response, timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The request timed out.");
        }
    }

    /// <summary>Longest server explanation shown with a failed status.</summary>
    private const int ErrorDetailLength = 200;

    /// <summary>Bytes of a failed response read for its explanation.</summary>
    private const int ErrorBodyBytes = 8 * 1024;

    /// <summary>
    /// Longest wait for a failed response's explanation. The status is already known, so a body
    /// that stalls must not hold it back until the request's own timeout.
    /// </summary>
    private static readonly TimeSpan ErrorBodyTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The server's explanation of a failed status, or null when the body has none worth
    /// showing. A failure to read it only loses the explanation. The API key is redacted, since
    /// some servers echo the credential they rejected.
    /// </summary>
    private static async Task<string?> ReadErrorDetailAsync(
        HttpResponseMessage response, string? apiKey, CancellationToken ct)
    {
        string body;
        using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bodyTimeout.CancelAfter(ErrorBodyTimeout);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(bodyTimeout.Token).ConfigureAwait(false);
            var buffer = new byte[ErrorBodyBytes];
            int length = 0;
            while (length < buffer.Length
                && await stream.ReadAsync(buffer.AsMemory(length), bodyTimeout.Token).ConfigureAwait(false) is var read and > 0)
            {
                length += read;
            }
            body = Encoding.UTF8.GetString(buffer, 0, length);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }

        string? detail = ErrorDetail(body);
        if (detail is null) return null;
        if (apiKey?.Trim() is { Length: > 0 } key) detail = detail.Replace(key, "[API key]", StringComparison.Ordinal);
        detail = string.Join(' ', detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return detail.Length > ErrorDetailLength ? detail[..ErrorDetailLength].TrimEnd() + "…" : detail;
    }

    /// <summary>
    /// The message in the error shapes OpenAI-compatible servers use, or plain text. An HTML page
    /// from a proxy says nothing the status does not.
    /// </summary>
    private static string? ErrorDetail(string body)
    {
        var trimmed = body.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('<')) return null;
        if (!trimmed.StartsWith('{')) return trimmed;
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return NonEmpty(error.GetString());
                if (error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("message", out var nested)
                    && nested.ValueKind == JsonValueKind.String)
                {
                    return NonEmpty(nested.GetString());
                }
            }
            foreach (var name in (ReadOnlySpan<string>)["message", "detail"])
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    return NonEmpty(value.GetString());
                }
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }

        static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
    }
}

public enum OpenAICompatibleSseEventKind
{
    Ignore,
    Done,
    Text,
    Error,
}

public readonly record struct OpenAICompatibleSseEvent(OpenAICompatibleSseEventKind Kind, string? Value = null)
{
    public static readonly OpenAICompatibleSseEvent Ignore = new(OpenAICompatibleSseEventKind.Ignore);
    public static readonly OpenAICompatibleSseEvent Done = new(OpenAICompatibleSseEventKind.Done);
    public static OpenAICompatibleSseEvent Text(string text) => new(OpenAICompatibleSseEventKind.Text, text);
    public static OpenAICompatibleSseEvent Error(string message) => new(OpenAICompatibleSseEventKind.Error, message);
}

/// <summary>Pure line decoder for OpenAI's data-only SSE streams.</summary>
public static class OpenAICompatibleSseDecoder
{
    internal static readonly string[] MetadataPrefixes = [":", "event:", "id:", "retry:"];

    /// <exception cref="OpenAICompatibleClientException">The payload is not a stream chunk.</exception>
    public static OpenAICompatibleSseEvent Decode(string line, OpenAICompatibleApiMode mode)
    {
        var payload = line.Trim();
        if (payload.Length == 0 || MetadataPrefixes.Any(prefix => payload.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return OpenAICompatibleSseEvent.Ignore;
        }
        if (payload.StartsWith("data:", StringComparison.Ordinal))
        {
            payload = payload["data:".Length..].TrimStart();
            // Some servers and proxies send an empty data line as a keep-alive. It carries no
            // chunk, and treating it as malformed would end an otherwise healthy stream.
            if (payload.Length == 0) return OpenAICompatibleSseEvent.Ignore;
        }
        return DecodePayload(payload, mode);
    }

    /// <summary>Decodes one event's data, with any <c>data:</c> prefixes already removed.</summary>
    /// <exception cref="OpenAICompatibleClientException">The payload is not a stream chunk.</exception>
    public static OpenAICompatibleSseEvent DecodePayload(string payload, OpenAICompatibleApiMode mode) =>
        TryDecodePayload(payload, mode, out var sseEvent)
            ? sseEvent
            : throw OpenAICompatibleClientException.MalformedResponse();

    /// <summary>
    /// Like <see cref="DecodePayload"/>, but false instead of throwing, so a caller can tell an
    /// event that is still incomplete from one that is whole.
    /// </summary>
    public static bool TryDecodePayload(string payload, OpenAICompatibleApiMode mode, out OpenAICompatibleSseEvent sseEvent)
    {
        payload = payload.Trim();
        sseEvent = OpenAICompatibleSseEvent.Ignore;
        if (payload == "[DONE]")
        {
            sseEvent = OpenAICompatibleSseEvent.Done;
            return true;
        }

        StreamChunk? chunk;
        try
        {
            chunk = JsonSerializer.Deserialize<StreamChunk>(payload, OpenAICompatibleJson.Options);
        }
        catch (JsonException)
        {
            return false;
        }
        if (chunk is null) return false;

        switch (chunk.Error)
        {
            // OpenAI nests the message in an object. Ollama and others send a plain string.
            case { ValueKind: JsonValueKind.String } error:
                if (error.GetString() is { Length: > 0 } message)
                {
                    sseEvent = OpenAICompatibleSseEvent.Error(message);
                    return true;
                }
                break;
            case { ValueKind: JsonValueKind.Object } error:
                if (!error.TryGetProperty("message", out var nested) || nested.ValueKind != JsonValueKind.String)
                {
                    return false;
                }
                if (nested.GetString() is { Length: > 0 } nestedMessage)
                {
                    sseEvent = OpenAICompatibleSseEvent.Error(nestedMessage);
                    return true;
                }
                break;
            case null or { ValueKind: JsonValueKind.Null }:
                break;
            default:
                return false;
        }

        if (chunk.Choices is not [{ } choice, ..]) return true;
        var text = mode == OpenAICompatibleApiMode.Completions
            ? choice.Text
            : choice.Delta?.Content ?? choice.Message?.Content;
        if (!string.IsNullOrEmpty(text)) sseEvent = OpenAICompatibleSseEvent.Text(text);
        return true;
    }
}

/// <summary>
/// Joins a stream's lines into events. Following the SSE format, consecutive <c>data:</c> lines
/// form one event that a blank line ends. Most servers send one line per event, so a payload is
/// decoded as soon as it is whole rather than at the blank line. Lines without a field name are
/// taken as data too, which also reads a server that ignored streaming and sent one JSON body.
/// </summary>
public sealed class OpenAICompatibleSseAssembler(OpenAICompatibleApiMode mode)
{
    private readonly StringBuilder _pending = new();

    /// <summary>
    /// Takes the next line, or null at the end of the stream, and returns the event it completes.
    /// </summary>
    /// <exception cref="OpenAICompatibleClientException">An event ended that is not a stream chunk.</exception>
    public OpenAICompatibleSseEvent? Next(string? line)
    {
        var trimmed = line?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            // A blank line or the end of the stream ends the event, which has to be whole by now.
            if (_pending.Length == 0) return null;
            var payload = _pending.ToString();
            _pending.Clear();
            return OpenAICompatibleSseDecoder.DecodePayload(payload, mode);
        }
        if (OpenAICompatibleSseDecoder.MetadataPrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.Ordinal))) return null;

        var data = trimmed.StartsWith("data:", StringComparison.Ordinal) ? trimmed["data:".Length..].TrimStart() : trimmed;
        // Some servers and proxies send an empty data line as a keep-alive.
        if (_pending.Length == 0 && data.Length == 0) return null;
        if (_pending.Length > 0) _pending.Append('\n');
        _pending.Append(data);

        if (!OpenAICompatibleSseDecoder.TryDecodePayload(_pending.ToString(), mode, out var sseEvent)) return null;
        _pending.Clear();
        return sseEvent;
    }
}

internal static class OpenAICompatibleJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };
}

internal sealed record ModelListResponse(IReadOnlyList<OpenAICompatibleModelOption> Data);

// Ollama treats an empty, non-streaming generate request as a model load. A keep_alive of -1
// keeps the weights resident until Ollama stops or is asked to unload them.
internal sealed record OllamaPreloadRequest(string Model, string Prompt, bool Stream, int KeepAlive);

internal sealed record CompletionRequest(
    string Model,
    string Prompt,
    bool Stream,
    int MaxTokens,
    double Temperature,
    double TopP);

internal sealed record ChatMessage(string Role, string Content);

// A reasoning_effort of none keeps reasoning-capable models from spending the short token budget
// on an invisible thinking channel. Models without reasoning ignore the field.
internal sealed record ChatCompletionRequest(
    string Model,
    IReadOnlyList<ChatMessage> Messages,
    bool Stream,
    int MaxTokens,
    double Temperature,
    double TopP,
    string ReasoningEffort);

// The error is an object with a message or a plain string, depending on the server.
internal sealed record StreamChunk(IReadOnlyList<StreamChoice?>? Choices = null, JsonElement? Error = null);

internal sealed record StreamChoice(string? Text = null, StreamContent? Delta = null, StreamContent? Message = null);

internal sealed record StreamContent(string? Content = null);