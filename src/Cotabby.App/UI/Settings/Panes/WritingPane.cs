using System.Windows;
using System.Windows.Controls;
using Cotabby.App.Settings;
using Cotabby.App.UI.Controls;
using Cotabby.Core.Spelling;
using Cotabby.Core.Suggestions;

namespace Cotabby.App.UI.Settings.Panes;

internal static class WritingPane
{
    /// <summary>The Length option that turns on the custom word range. No preset uses this id.</summary>
    private const string CustomLength = "";

    /// <summary>The same cap the macOS app puts on extended context.</summary>
    private const int MaxExtendedContextLength = 1200;

    private static readonly (string Value, string Label)[] Lengths =
    [
        .. WordCountPreset.All.Select(preset => (preset.Id, $"{preset.Title} · {preset.Label}")),
        (CustomLength, "カスタム範囲"),
    ];

    public static SettingsPane Build(Rows r)
    {
        var context = r.Context;
        var languages = new LanguageEditor(context.Host);
        context.OnRefresh(languages.Refresh);

        return new SettingsPane("文章", "\uE70F", "長さ、プロフィール、修正",
            new SettingsCard("長さ",
                r.Radios("長さ",
                    "1回の候補でCotabbyが目指す語数です。短いほど軽快で、"
                    + "長いほど多くの内容をカバーできますが、生成に時間がかかります。",
                    Lengths,
                    s => s.UseCustomWordRange ? CustomLength : s.CompletionLengthPreset,
                    (s, v) =>
                    {
                        s.UseCustomWordRange = v == CustomLength;
                        if (!s.UseCustomWordRange) s.CompletionLengthPreset = v;
                    })
                    .Tagged("words short long count verbose brief size concise min max range custom 長さ 語数 短い 長い 範囲 カスタム"),
                r.Number("最小", "候補に含まれる最小の語数です。",
                    WordCountPreset.MinimumWords, WordCountPreset.MaximumWords,
                    s => s.CustomLowWords, (s, v) => SetCustomRange(s, v, s.CustomHighWords))
                    .VisibleWhen(s => s.UseCustomWordRange),
                r.Number("最大", "候補に含まれる最大の語数です。",
                    WordCountPreset.MinimumWords, WordCountPreset.MaximumWords,
                    s => s.CustomHighWords, (s, v) => SetCustomRange(s, Math.Min(s.CustomLowWords, v), v))
                    .VisibleWhen(s => s.UseCustomWordRange),
                r.Toggle("複数行の候補を許可",
                    "複数行にわたる続きの候補を許可します。オフの場合は1行だけの候補になります。",
                    s => s.AllowMultiLine, (s, v) => s.AllowMultiLine = v)
                    .Tagged("multiline newline wrap paragraph line break 複数行 改行 段落"),
                r.Toggle("単語の途中でも候補を表示",
                    "単語を入力している途中でも候補を表示します。オフの場合は、単語を打ち終えるまで待ちます。",
                    s => s.SuggestWithinWords, (s, v) => s.SuggestWithinWords = v)
                    .Tagged("mid word partial unfinished typing boundary 単語 途中 入力中"),
                r.Toggle("入力中に先読み",
                    "ローカルモデルが予測した単語をそのまま入力している間も予測を続け、入力を止めたときに"
                    + "残りを表示します。消費電力が増える場合があります。",
                    s => s.PredictAheadWhileTyping, (s, v) => s.PredictAheadWhileTyping = v)
                    .Tagged("faster speed latency lookahead speculative background prefetch 先読み 高速 応答時間 予測"),
                r.Toggle("後続の単語を表示",
                    "現在の単語に続くフレーズをプレビューします。オフにすると1語ずつ表示します。"
                    + "続きの単語は、入力を終えたときや各単語を確定したときにすぐ表示できるよう準備されます。",
                    s => s.ShowFollowingWords, (s, v) => s.ShowFollowingWords = v)
                    .Tagged("one word at a time preview phrase next words reveal single 後続 先読み 1語ずつ プレビュー")),
            new SettingsCard("確定",
                r.Segmented("確定の単位",
                    "単語確定キーを1回押したときに確定する範囲です。単語は1語ずつ、"
                    + "フレーズは次の文の区切りまでをまとめて挿入します。",
                    [(AcceptanceGranularity.Word, "単語"), (AcceptanceGranularity.Phrase, "フレーズ")],
                    s => s.AcceptanceMode, (s, v) => s.AcceptanceMode = v)
                    .Tagged("tap behavior how to accept 確定 単位 単語 フレーズ 動作"),
                r.Toggle("単語と一緒に句読点も確定",
                    "単語を確定するとき、続く句読点(カンマやピリオドなど)も一緒に確定し、"
                    + "入力の手間を省きます。",
                    s => s.AcceptPunctuationWithWord, (s, v) => s.AcceptPunctuationWithWord = v)
                    .Tagged("comma period trailing 句読点 カンマ 読点 句点"),
                r.Toggle("確定後にスペースを追加",
                    "候補を確定して単語が完成したときにスペースも追加し、そのまま入力を続けられるようにします。"
                    + "すでに句読点やスペースで終わっている場合は追加しません。",
                    s => s.AddSpaceAfterAccept, (s, v) => s.AddSpaceAfterAccept = v)
                    .Tagged("spacebar trailing whitespace gap separator スペース 空白 確定後")),
            new SettingsCard("プロフィール",
                r.Text("名前", "名前と言語はAIに渡され、補完をあなたに合わせるために使われます。",
                    "Cotabbyに何と呼ばれたいですか?", s => s.UserName, (s, v) => s.UserName = v.Trim())
                    .Tagged("persona profile you user first name identity 名前 プロフィール 呼び名"),
                r.Stacked("言語",
                    "候補を書く言語です。対応状況は選択中のモデルによるため、"
                    + "使えない言語もあります。",
                    languages)
                    .Tagged("locale translate multilingual english spanish french german japanese chinese bilingual 言語 日本語 英語 多言語")),
            new SettingsCard("修正",
                r.Toggle("打ち間違い時は候補を隠す",
                    "入力し終えた単語のスペルが違うように見えるとき、通常の補完を一時停止します。",
                    s => s.SuppressCompletionsOnTypo, (s, v) => s.SuppressCompletionsOnTypo = v)
                    .Tagged("misspell spelling suppress error mistake スペル 打ち間違い 誤字 抑制"),
                r.Toggle("打ち間違いの修正候補を表示",
                    "単語を入力し終えると、確定キーで適用できる緑色の置き換え候補を表示します。",
                    s => s.OfferTypoCorrections, (s, v) => s.OfferTypoCorrections = v)
                    .Tagged("correct fix spelling autocorrect spell check mistake rewrite 修正 スペル 自動修正 打ち間違い")
                    .EnabledWhen(s => s.SuppressCompletionsOnTypo),
                r.Toggle("打ち間違いを自動修正",
                    "スペースキーを押した時点で、確定キーを使わずにスペルの違う単語を置き換えます。",
                    s => s.AutoFixTypos, (s, v) => s.AutoFixTypos = v)
                    .Tagged("automatic autocorrect spelling replace instant 自動修正 自動 置き換え 即時")
                    .EnabledWhen(s => s.SuppressCompletionsOnTypo && s.OfferTypoCorrections),
                r.Stacked("スペル辞書",
                    "修正にCotabbyが使ってよい内蔵辞書を選びます。"
                    + "複数を有効にした場合は、周囲の文章からCotabbyが1つを選びます。",
                    DictionaryChips(context))
                    .Tagged("dictionary language multilingual english german spanish french hebrew italian russian 辞書 スペル 言語")),
            new SettingsCard("文脈",
                r.Toggle("クリップボードの文脈を含める",
                    "直近にコピーした内容を候補の参考にします。",
                    s => s.ClipboardContext, (s, v) => s.ClipboardContext = v)
                    .Tagged("paste copy クリップボード コピー 貼り付け"),
                r.Toggle("アプリの文脈を含める",
                    "アプリ名とウィンドウ名を候補の生成に含めます。エンドポイントを選択している場合は、"
                    + "この文脈がそのサーバーに送信されます。",
                    s => s.IncludeAppContext, (s, v) => s.IncludeAppContext = v)
                    .Tagged("application window title surface アプリ ウィンドウ 文脈"),
                r.Toggle("画面の文脈を含める",
                    "入力欄の周りに表示されている文字(返信先の会話や文書など)を読み取ります。"
                    + "読み取りはこのPC上で行われ、保存されません。エンドポイントを選択している場合は、"
                    + "入力欄のすぐ上にある短い抜粋がそのサーバーに送信されます。",
                    s => s.ScreenContext, (s, v) => s.ScreenContext = v)
                    .Tagged("ocr screenshot visible window conversation nearby text vision read screen 画面 スクリーン OCR 文脈 読み取り")
                    .EnabledWhen(_ => context.Host.ScreenContextAvailable),
                r.Stacked("拡張文脈",
                    "モデルに覚えておいてほしい自分に関するメモです。用語集、名前、文体のメモなどを書けます。"
                    + "候補を作るたびに送信されるため、長いメモは補完を遅くします。",
                    ExtendedContext(r))
                    .Tagged("glossary reference notes jargon instructions memory background vocabulary 拡張文脈 メモ 用語集 指示")),
            TypingHistorySection.Build(r));
    }

    private static void SetCustomRange(AppSettings settings, int low, int high) =>
        (settings.CustomLowWords, settings.CustomHighWords) = WordCountPreset.Clamp(low, high);

    private static WrapPanel DictionaryChips(SettingsContext context)
    {
        var panel = new WrapPanel();
        context.OnRefresh(() =>
        {
            panel.Children.Clear();
            var enabled = context.Settings.SpellingDictionaries;
            foreach (var language in SpellingDictionaryCatalog.AllLanguages)
            {
                string code = language.Code();
                string label = language.DisplayName();
                panel.Children.Add(Chips.Checkable(label, enabled.Contains(code), () => context.Change(s =>
                {
                    // Corrections need a dictionary, so the last one stays on.
                    if (!s.SpellingDictionaries.Remove(code)) s.SpellingDictionaries.Add(code);
                    else if (s.SpellingDictionaries.Count == 0) s.SpellingDictionaries.Add(code);
                })));
            }
        });
        return panel;
    }

    private static StackPanel ExtendedContext(Rows r)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 120,
            MaxLength = MaxExtendedContextLength,
        }.Styled("Input");
        var count = Ui.Text("", "Caption");
        box.TextChanged += (_, _) => count.Text = $"{box.Text.Length} / {MaxExtendedContextLength} 文字";
        r.Bind(box, s => s.ExtendedContext, (s, v) => s.ExtendedContext = v);

        var clear = Ui.Button("クリア", () => r.Context.Change(s => s.ExtendedContext = ""));
        DockPanel.SetDock(clear, Dock.Right);
        count.VerticalAlignment = VerticalAlignment.Center;
        return new StackPanel
        {
            Children = { box, new DockPanel { Margin = new Thickness(0, 8, 0, 0), Children = { clear, count } } },
        };
    }
}
