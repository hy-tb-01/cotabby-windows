using System.Windows;
using System.Windows.Controls;
using Cotabby.App.UI.Controls;

namespace Cotabby.App.UI.Settings.Panes;

internal static class AboutPane
{
    private const string WindowsRepository = "https://github.com/Msde-7/cotabby-windows";
    private const string UpstreamRepository = "https://github.com/FuJacob/cotabby";

    private static readonly (string Name, string Role)[] Acknowledgements =
    [
        ("llama.cpp", "ローカルモデルを実行します。"),
        ("LLamaSharp", "Cotabbyとllama.cppをつなぎます。"),
        ("gemoji", "絵文字ピッカーで使う絵文字の名前とキーワードです。"),
        ("SymSpell", "高速なスペル修正です。"),
        ("H.NotifyIcon", "タスクトレイのアイコンです。"),
    ];

    public static SettingsPane Build(Rows r) => new("このアプリについて", "\uE946", "バージョン、ソース、ライセンス",
        new SettingsCard(null, Rows.Custom(Branding.Identity("ローカルで動くWindows向けAI補完"))),
        new SettingsCard("リソース",
            r.Action("Cotabby for Windows", WindowsRepository, "開く", () => Ui.OpenUrl(WindowsRepository))
                .Tagged("github repo repository source code git issues contribute open source ソースコード リポジトリ オープンソース"),
            r.Action("Cotabby for macOS", "移植元のオリジナルアプリです。" + UpstreamRepository, "開く",
                () => Ui.OpenUrl(UpstreamRepository))
                .Tagged("github repo repository source code upstream mac original 元 オリジナル ソースコード"),
            r.Labeled("ライセンス", "Cotabbyは無料のオープンソースソフトウェアです。", Ui.Text("GNU AGPL v3.0", "Caption"))
                .Tagged("licence agpl gnu open source legal ライセンス 法的 オープンソース")),
        new SettingsCard("サポート",
            r.Action("問題を報告",
                "Windows、Cotabby、エンジン、モデルの情報を入力済みの状態で、新しいGitHub Issueを開きます。"
                + "送信するまで、何も送られません。",
                "報告…", () => BugReport.Open(r.Context.Host))
                .Tagged("bug issue feedback help support crash problem github contact 不具合 バグ 問題 報告 フィードバック サポート")),
        new SettingsCard("アンインストール",
            r.Stacked("アンインストール",
                "Cotabbyを終了し、「ログオン時に起動」をオフにしてから、Cotabbyの実行フォルダーを削除してください。"
                + "保存されたデータもすべて消す場合は、次のフォルダーも削除してください。",
                DataFolders())
                .Tagged("remove delete clean up data files folders appdata models settings 削除 アンインストール データ フォルダー")),
        new SettingsCard(null,
            r.Stacked("謝辞", "Cotabbyに同梱しているサードパーティ製パッケージです。", Credits())
                .Tagged("licenses credits thanks attribution third party notices open source ライセンス 謝辞 クレジット サードパーティ")));

    /// <summary>The two folders Cotabby writes to, each with what it holds.</summary>
    private static StackPanel DataFolders()
    {
        var panel = new StackPanel();
        foreach (var (folder, holds) in new[]
                 {
                     (@"%APPDATA%\Cotabby", "設定、エンドポイントのAPIキー、絵文字とリクエストの履歴。"),
                     (@"%LOCALAPPDATA%\Cotabby", "ダウンロードしたモデル、入力履歴、ログ、キャッシュ。"),
                 })
        {
            var path = Ui.Text(folder, "Mono");
            path.Width = 190;
            var line = Ui.Across(path, Ui.Text(holds, "Caption"));
            line.Margin = new Thickness(0, 0, 0, 6);
            panel.Children.Add(line);
        }
        return panel;
    }

    private static StackPanel Credits()
    {
        var panel = new StackPanel();
        foreach (var (name, role) in Acknowledgements)
        {
            var title = new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeights.SemiBold, Width = 110 };
            var line = Ui.Across(title, Ui.Text(role, "Caption"));
            line.Margin = new Thickness(0, 0, 0, 6);
            panel.Children.Add(line);
        }
        return panel;
    }
}
