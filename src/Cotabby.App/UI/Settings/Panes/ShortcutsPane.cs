using System.Windows;
using System.Windows.Controls;
using Cotabby.App.Settings;
using Cotabby.App.UI.Controls;
using Cotabby.Core.Input;

namespace Cotabby.App.UI.Settings.Panes;

internal static class ShortcutsPane
{
    public static SettingsPane Build(Rows r) => new("ショートカット", "\uE765", "候補を確定するキー",
        new SettingsCard("キー",
            r.Shortcut(GlobalShortcut.AcceptWord, "候補の次の単語を挿入します。")
                .Tagged("tab key keybind binding hotkey next word キー 単語 次の単語 ショートカット"),
            r.Shortcut(GlobalShortcut.AcceptAll, "残りの候補をまとめて1キーで挿入します。")
                .Tagged("accept all full complete whole everything keybind binding hotkey 全部 すべて 全文 キー"),
            r.Toggle("ダブルタップで候補全体を確定",
                "「単語を確定」キーをすばやく2回押すと、候補全体を挿入します。"
                + "1回だけ押した場合は、これまでどおり次の単語を挿入します。",
                // It is a double press of Accept Word, so it needs that key.
                s => s.DoubleTapAcceptsAll && s.AcceptWord.IsBound,
                (s, v) => s.DoubleTapAcceptsAll = v && s.AcceptWord.IsBound)
                .Tagged("double-tap twice tab tab press twice accept all ダブルタップ 2回 全部 確定"),
            r.Shortcut(GlobalShortcut.Toggle,
                "タスクトレイを開かずに、どこからでもCotabbyのオン/オフを切り替えます。")
                .Tagged("global on off hotkey pause enable disable keybind binding グローバル オン オフ 一時停止 有効 無効"),
            r.Shortcut(GlobalShortcut.Summon,
                "いまのカーソル位置で候補をすぐ出します。Claude Code・Codex・Antigravityは会話記録を、"
                + "それ以外のアプリは画面の文字を読み直して予測します。入力欄が空でも使えます。")
                .Tagged("summon trigger force suggest now hotkey 呼び出す 強制 予測 候補 今すぐ")),
        new SettingsCard("アプリ別ショートカット",
            Rows.Note("特定のアプリに専用の確定キーを割り当てたり、そのアプリでは確定操作を無効にしたり、"
                + "全体のショートカットをそのまま使ったりできます。"),
            Rows.Custom(r.List(s => s.ShortcutOverrides, entry => Override(r.Context, entry),
                "アプリ別ショートカットはありません。どのアプリでも全体の確定キーを使います。")),
            r.Stacked("アプリを追加", "アプリのプロセス名を入力してください(例: notepad)。",
                Ui.AddBox(AppsPane.ProcessNameHint, name => AddOverride(r.Context, name)))
                .Tagged("per app override process accept key アプリ別 プロセス 上書き 確定キー")));

    private static void AddOverride(SettingsContext context, string name)
    {
        var processName = AppsPane.ProcessName(name);
        if (Find(context.Settings, processName) >= 0) return;
        context.Change(s => s.ShortcutOverrides.Add(new PerAppShortcutOverride { ProcessName = processName }));
    }

    private static int Find(AppSettings settings, string processName) => settings.ShortcutOverrides.FindIndex(
        o => string.Equals(o.ProcessName, processName, StringComparison.OrdinalIgnoreCase));

    private static StackPanel Override(SettingsContext context, PerAppShortcutOverride entry)
    {
        void Replace(PerAppShortcutOverride? updated) => context.Change(s =>
        {
            int index = Find(s, entry.ProcessName);
            if (index < 0) return;
            if (updated is null) s.ShortcutOverrides.RemoveAt(index);
            else s.ShortcutOverrides[index] = updated;
        });

        var name = new TextBlock { Text = entry.ProcessName, FontSize = 13, FontWeight = FontWeights.SemiBold };
        var remove = Ui.Button("削除", () => Replace(null));
        DockPanel.SetDock(remove, Dock.Right);
        name.VerticalAlignment = VerticalAlignment.Center;

        return new StackPanel
        {
            Margin = new Thickness(0, 10, 0, 10),
            Children =
            {
                new DockPanel { Children = { remove, name } },
                OverrideKey(context, entry, GlobalShortcut.AcceptWord, entry.AcceptWord, key => Replace(entry with { AcceptWord = key })),
                OverrideKey(context, entry, GlobalShortcut.AcceptAll, entry.AcceptAll, key => Replace(entry with { AcceptAll = key })),
            },
        };
    }

    /// <summary>
    /// One action of an override. A null key inherits the global shortcut and an unbound
    /// key turns the action off in that app.
    /// </summary>
    private static DockPanel OverrideKey(
        SettingsContext context, PerAppShortcutOverride entry, GlobalShortcut global, KeyBinding? key,
        Action<KeyBinding?> set)
    {
        var recorder = new KeyRecorder
        {
            Conflict = candidate => global.Conflict(context.Settings, entry.ProcessName, candidate),
        };
        recorder.Recorded += binding => set(binding);
        recorder.Show(key switch
        {
            null => $"全体の設定を使用 ({global.LabelFor(context.Settings, entry.ProcessName)})",
            { IsBound: false } => "無効",
            { } bound => bound.Label,
        });

        var inherit = Ui.Button("全体に合わせる", () => set(null));
        inherit.IsEnabled = key is not null;
        var disable = Ui.Button("無効にする", () => set(KeyBinding.Unbound));
        disable.IsEnabled = key is not { IsBound: false };

        var buttons = Ui.Across(recorder, inherit, disable);
        DockPanel.SetDock(buttons, Dock.Right);
        var label = Ui.Text(global.Name, "Caption");
        label.VerticalAlignment = VerticalAlignment.Center;
        return new DockPanel { Margin = new Thickness(0, 8, 0, 0), Children = { buttons, label } };
    }
}
