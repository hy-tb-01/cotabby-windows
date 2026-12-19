using Cotabby.App.Hosting;
using Cotabby.App.UI.Controls;

namespace Cotabby.App.UI.Settings.Panes;

internal static class AdvancedPane
{
    public static SettingsPane Build(Rows r)
    {
        var host = r.Context.Host;
        var settingsPath = host.SettingsStore.Path;
        return new SettingsPane("詳細設定", "\uE9E9", "タイミング、ファイル、ログ",
            new SettingsCard("タイミング",
                r.Slider("候補表示までの待ち時間",
                    "キー入力のあと、モデルに問い合わせるまでCotabbyが待つ時間です。"
                    + "短いほど反応が軽快になり、長いほど連続入力中の処理を節約できます。",
                    10, 300, 10, v => $"{v:0} ms",
                    s => s.DebounceMs, (s, v) => s.DebounceMs = (int)v)
                    .Tagged("debounce trigger wait pause typing latency 遅延 待ち時間 ディレイ 応答時間 入力")),
            new SettingsCard("ファイル",
                r.Action("設定ファイル", settingsPath, "開く", () => Ui.OpenPath(settingsPath))
                    .Tagged("path json config preferences location 設定ファイル 場所 パス"),
                EnginePane.ModelsFolder(r),
                r.Action("ログファイル", host.ActiveLogPath, "開く", () => Ui.OpenPath(host.ActiveLogPath))
                    .Tagged("path logs diagnostics debug troubleshooting ログ 診断 デバッグ トラブルシューティング"),
                Rows.Note("Cotabbyを起動する前に環境変数COTABBY_DEBUG_LOG=1を設定すると、詳細ログを書き出します。"
                    + "詳細ログには、入力したテキストが含まれます。")));
    }
}
