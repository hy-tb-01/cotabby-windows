using System.IO;
using System.Windows;
using System.Windows.Controls;
using Cotabby.App.UI.Controls;
using Cotabby.Core.History;
using Microsoft.Win32;

namespace Cotabby.App.UI.Settings.Panes;

/// <summary>
/// The Typing History card. The switches and exclusions are ordinary settings. Import and Delete
/// All go to <see cref="TypingHistoryStore"/>, which owns the archive and recording.
/// </summary>
internal static class TypingHistorySection
{
    public static SettingsCard Build(Rows r)
    {
        var context = r.Context;
        var store = context.Host.TypingHistory;

        // The store changes off the UI thread, for example when an import finishes.
        void OnStoreChanged() => Application.Current?.Dispatcher.InvokeAsync(context.Refresh);
        store.Changed += OnStoreChanged;
        context.Closed += () => store.Changed -= OnStoreChanged;

        return new SettingsCard("入力履歴",
            r.Toggle("自分の入力履歴を使う",
                "よく入力するフレーズを補完し、あなたの書き方の例をモデルに示します。"
                + "使われるのはローカルモデルだけで、エンドポイントには送信されません。",
                s => s.TypingHistoryEnabled, (s, v) => s.TypingHistoryEnabled = v)
                .Tagged("history personalize personalization learn phrases my writing 入力履歴 履歴 学習 パーソナライズ フレーズ"),
            r.Toggle("入力内容を記録",
                "Cotabbyが動作している入力欄のテキストを、暗号化してこのPCに保存します。"
                + "パスワード欄、ターミナル、無効にしたアプリは記録されません。",
                s => s.TypingHistoryRecording, (s, v) => s.TypingHistoryRecording = v)
                .EnabledWhen(_ => store.Status == TypingHistoryStatus.Ready)
                .Tagged("history record privacy learn my writing 入力履歴 記録 プライバシー 保存"),
            Rows.Custom(r.ProcessList(s => s.TypingHistoryExcludedApps, app => $"記録しない: {app}"))
                .VisibleWhen(s => s.TypingHistoryExcludedApps.Count > 0),
            r.Stacked("保存済みの履歴", "", Manage(context, store))
                .Tagged("history typing history cotypist import delete erase exclude app privacy 入力履歴 インポート 削除 除外 アプリ"));
    }

    private static StackPanel Manage(SettingsContext context, TypingHistoryStore store)
    {
        var count = Ui.Text("");
        var message = Ui.Text("", "Caption");
        message.TextWrapping = TextWrapping.Wrap;
        message.Margin = new Thickness(0, 2, 0, 0);
        var exclude = Ui.Button("アプリを除外…", () => ChooseAppToExclude(context));
        var import = Ui.Button("Cotypistのエクスポートをインポート…", () => ChooseExportToImport(store));
        var deleteAll = Ui.Button("すべて削除…", () => ConfirmDeleteAll(store));
        var buttons = Ui.Across(exclude, import, deleteAll);
        buttons.Margin = new Thickness(0, 10, 0, 0);

        context.OnRefresh(() =>
        {
            var status = store.Status;
            int records = store.RecordCount;
            count.Text = status switch
            {
                TypingHistoryStatus.Loading => "入力履歴を開いています…",
                TypingHistoryStatus.Unavailable => "保存済みの履歴を読み込めません",
                _ => records == 1 ? "1件を保存済み" : $"{records:N0}件を保存済み",
            };
            var (text, isError) = StatusMessage(store);
            message.Text = text ?? "";
            message.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
            if (isError) message.SetResourceReference(TextBlock.ForegroundProperty, "OrangeBrush");
            else message.ClearValue(TextBlock.ForegroundProperty);
            import.IsEnabled = status == TypingHistoryStatus.Ready && !store.IsImporting;
            deleteAll.IsEnabled = CanDeleteAll(store);
        });
        return new StackPanel { Children = { count, message, buttons } };
    }

    /// <summary>
    /// Delete All also clears an archive that can no longer be opened, and stays available after a
    /// failed deletion so it can be retried. Never during an import, which would add entries back.
    /// </summary>
    private static bool CanDeleteAll(TypingHistoryStore store)
    {
        if (store.IsImporting) return false;
        if (store.Status == TypingHistoryStatus.Unavailable) return true;
        return store.RecordCount > 0 || store.DeletionError is not null;
    }

    private static (string? Text, bool IsError) StatusMessage(TypingHistoryStore store)
    {
        if (store.DeletionError is { } deletionError) return (deletionError, true);
        if (store.Status == TypingHistoryStatus.Unavailable) return (store.UnavailableMessage, true);
        if (store.IsImporting) return ("インポート中…", false);
        return (store.LastImportMessage, false);
    }

    private static void ConfirmDeleteAll(TypingHistoryStore store)
    {
        int records = store.RecordCount;
        var answer = MessageBox.Show(
            "記録済みとインポート済みのすべてのエントリと、その暗号化キーを削除します。この操作は元に戻せません。",
            records > 0 ? $"入力履歴{records:N0}件をすべて削除しますか?" : "入力履歴をすべて削除しますか?",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) store.DeleteAll();
    }

    /// <summary>Asks for user_inputs.json from a decrypted Cotypist export.</summary>
    private static void ChooseExportToImport(TypingHistoryStore store)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Cotypistのエクスポートをインポート: user_inputs.jsonを選択",
            Filter = "JSONファイル (*.json)|*.json",
            Multiselect = false,
        };
        if (dialog.ShowDialog() != true) return;
        _ = store.ImportCotypistExportAsync(dialog.FileName);
    }

    /// <summary>Asks for an app's executable. Recording is excluded by its process name.</summary>
    private static void ChooseAppToExclude(SettingsContext context)
    {
        var dialog = new OpenFileDialog
        {
            Title = "記録しないアプリを選択",
            Filter = "アプリ (*.exe)|*.exe",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Multiselect = false,
        };
        if (dialog.ShowDialog() != true) return;
        context.AddProcess(s => s.TypingHistoryExcludedApps, Path.GetFileNameWithoutExtension(dialog.FileName));
    }
}
