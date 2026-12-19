using System.Windows;

namespace Cotabby.App.UI.Settings.Panes;

internal static class GeneralPane
{
    public static SettingsPane Build(Rows r) => new("一般", "\uE713", "基本のオン/オフと動作",
        new SettingsCard("状態",
            r.Toggle("Cotabbyを有効にする", "アプリを終了せずに、すべての場所でCotabbyをオフにします。",
                s => s.Enabled, (s, v) => s.Enabled = v)
                .Tagged("on off disable toggle global pause resume active status stop start 有効 無効 オン オフ 一時停止 再開"),
            r.Toggle("ログオン時に起動", "Windowsへのサインイン時にCotabbyを自動で起動します。",
                s => s.LaunchAtLogin, (s, v) => s.LaunchAtLogin = v)
                .Tagged("startup launch boot start autostart sign in 起動 自動起動 ログオン サインイン スタートアップ")),
        new SettingsCard("電源",
            r.Toggle("バッテリー節約機能で一時停止", "バッテリー節約機能がオンの間は候補を一時停止し、電力消費を抑えます。",
                s => s.PauseOnBatterySaver, (s, v) => s.PauseOnBatterySaver = v)
                .Tagged("low power energy automatic auto disable 省電力 バッテリー 節約 一時停止")),
        new SettingsCard("タスクトレイ",
            r.Toggle("トレイに語数を表示", "確定した語数の累計をトレイメニューに表示します。",
                s => s.ShowTrayWordCount, (s, v) => s.ShowTrayWordCount = v)
                .Tagged("words stats counter statistics menu 語数 統計 トレイ カウント")),
        new SettingsCard("ヘルプ",
            r.Action("はじめてのガイド", "初回セットアップの案内をもう一度表示します。", "ウェルカムガイドを開く",
                () => WelcomeWindow.ShowFor(r.Context.Host))
                .Tagged("welcome guide tutorial intro help getting started first run ガイド チュートリアル 初回 使い方")),
        new SettingsCard("リセット",
            r.Action("すべての設定をリセット",
                "Cotabbyのすべての設定を初期値に戻します。選択中のモデル、確定した語数、"
                + "ログオン時の起動、入力履歴と絵文字の履歴は変わりません。",
                "すべての設定をリセット…", () => Reset(r.Context))
                .Tagged("defaults restore factory clear start over revert wipe erase 初期化 リセット 初期値 やり直し")));

    private static void Reset(SettingsContext context)
    {
        var answer = MessageBox.Show(
            "Cotabbyのすべての設定が初期値に戻ります。この操作は元に戻せません。",
            "すべての設定を初期値にリセットしますか?",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) context.Host.ResetSettings();
    }
}
