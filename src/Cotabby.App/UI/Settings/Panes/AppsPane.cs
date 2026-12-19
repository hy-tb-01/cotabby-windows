using Cotabby.App.UI.Controls;

namespace Cotabby.App.UI.Settings.Panes;

internal static class AppsPane
{
    public const string ProcessNameHint = "プロセス名(.exeなし)";

    public static SettingsPane Build(Rows r) => new("アプリ", "\uE71D", "Cotabbyを止めておく場所",
        new SettingsCard("無効にするアプリ",
            Rows.Note("これらのアプリでは、Cotabbyは補完しません。"),
            Rows.Custom(r.ProcessList(s => s.BlockedApps, app => app,
                "無効にしているアプリはありません。対応するすべての入力欄でCotabbyが動作します。")),
            r.Stacked("アプリを無効にする", "アプリのプロセス名を入力してください(例: notepad)。",
                Ui.AddBox(ProcessNameHint, name => r.Context.AddProcess(s => s.BlockedApps, ProcessName(name))))
                .Tagged("disabled apps exclude block ignore blacklist deny list exception skip off in 無効 除外 ブロック アプリ")),
        new SettingsCard("ターミナル",
            r.Toggle("統合ターミナルで候補を表示",
                "VS CodeとCursorの統合ターミナルでゴーストテキストを表示します。シェルのプロンプトに候補が出ないよう、"
                + "既定ではオフです。同じウィンドウ内のエディターとチャットでは、この設定に関係なく候補が表示されます。",
                s => s.SuggestInIntegratedTerminals, (s, v) => s.SuggestInIntegratedTerminals = v)
                .Tagged("vscode vs code cursor shell xterm command line cli console ターミナル コマンドライン シェル"),
            Rows.Note("Windows Terminal、PowerShell、コマンドプロンプトなどのターミナルアプリは常に除外されます。")));

    /// <summary>The process name as Windows reports it, without the extension people tend to type.</summary>
    public static string ProcessName(string typed) =>
        typed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? typed[..^4] : typed;
}
