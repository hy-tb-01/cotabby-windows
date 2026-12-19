using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Cotabby.App.UI.Controls;
using Cotabby.Core.Metrics;
using Cotabby.Core.Suggestions;
using Cotabby.Win32.Diagnostics;

namespace Cotabby.App.UI.Settings.Panes;

internal static class PerformancePane
{
    private const string Missing = "—";

    /// <summary>
    /// The quality counters as they stood at the last Reset, and when that was. The counters in
    /// <see cref="SuggestionMetrics"/> only grow, so Reset subtracts this baseline. It lasts as long
    /// as the app runs, like the counters.
    /// </summary>
    private static (long Shown, long Accepted, DateTime Since) _qualityBaseline =
        (0, 0, Process.GetCurrentProcess().StartTime);

    public static SettingsPane Build(Rows r)
    {
        var context = r.Context;
        var metrics = context.Host.Coordinator.Metrics;

        TextBlock shown = Value(), accepted = Value(), rate = Value(), words = Value(), since = Value();
        var resetQuality = new Button
        {
            Content = "リセット",
            ToolTip = "表示した候補と確定した候補の数を、今からもう一度数え直します。",
        }.Styled("Btn");
        var latency = Graph("応答時間", "OrangeBrush");
        latency.Line.ScaleFormat = ms => $"{ms:N0} ms";
        latency.Line.EmptyMessage = "まだ候補がありません";
        var latencyCaption = Ui.Text("", "Caption");
        latencyCaption.Margin = new Thickness(0, 8, 0, 0);
        var chart = new StackPanel { Margin = new Thickness(0, 12, 0, 12), Children = { latency.View, latencyCaption } };

        void Update()
        {
            long shownCount = metrics.SuggestionsShown - _qualityBaseline.Shown;
            long acceptedCount = metrics.SuggestionsAccepted - _qualityBaseline.Accepted;
            shown.Text = $"{shownCount:N0}";
            accepted.Text = $"{acceptedCount:N0}";
            rate.Text = shownCount == 0 ? "-" : $"{(double)acceptedCount / shownCount:P0}";
            words.Text = $"{metrics.WordsAccepted:N0}";
            since.Text = _qualityBaseline.Since.ToString("g", CultureInfo.CurrentCulture);
            resetQuality.IsEnabled = shownCount > 0 || acceptedCount > 0;

            var samples = metrics.LatenciesMs;
            latency.Line.Show([.. samples.Select(ms => (double?)ms)], MetricSeries.UpperBound(samples.Select(ms => (double)ms), 100));
            latency.Value.Text = samples.Count == 0 ? Missing : $"{samples[^1]} ms";
            latencyCaption.Text = samples.Count == 0
                ? "どこかで入力すると、候補が出るまでの時間が表示されます。"
                : $"中央値 {samples.Order().ElementAt(samples.Count / 2)} ms · 直近の候補 {samples.Count}件";
        }

        resetQuality.Click += (_, _) =>
        {
            _qualityBaseline = (metrics.SuggestionsShown, metrics.SuggestionsAccepted, DateTime.Now);
            Update();
        };

        // The metrics change off the UI thread, and only a visible pane needs to follow them.
        void OnMetricsChanged() => chart.Dispatcher.BeginInvoke(Update);
        chart.IsVisibleChanged += (_, _) =>
        {
            metrics.Changed -= OnMetricsChanged;
            if (!chart.IsVisible) return;
            metrics.Changed += OnMetricsChanged;
            Update();
        };
        context.Closed += () => metrics.Changed -= OnMetricsChanged;

        return new SettingsPane("パフォーマンス", "\uE9D9", "リソース使用量、候補の品質、応答時間",
            new SettingsCard("リソース使用量(リアルタイム)",
                new SettingsRow("リソース使用量", "アプリのCPU、メモリ、GPUをリアルタイムのグラフで表示します。", LiveResources(context))
                    .Tagged("cpu processor memory ram gpu graphics usage resource graph chart live load monitor メモリ 使用量 リソース グラフ 負荷"),
                Rows.Note(
                    "このペインを開いている間、1秒ごとに更新されます。複数コアにまたがる場合、CPUは100%を超えることがあります。"
                    + "メモリはアプリのプライベートメモリです。GPUはCotabby自身のGPU使用率で、タスクマネージャーと同じく"
                    + "最も使われているエンジンの値です。オープンソースエンジンはここでモデルを実行します。Ollamaなどの"
                    + "OpenAI互換エンドポイントはCotabbyの外で動くため、その負荷は含まれません。GPUグラフの下の行は、"
                    + "このPC上のすべてのアプリの合計です。")),
            new SettingsCard("候補の品質",
                r.Labeled("集計開始",
                    "Cotabbyを起動した時刻、または下のカウンターを最後にリセットした時刻です。「確定した語数」は通算の数です。",
                    Ui.Across(since, resetQuality))
                    .Tagged("quality stats counters reset clear restart since date start 品質 統計 カウンター リセット 集計"),
                r.Labeled("表示した候補", "集計開始以降に表示された候補の数です。", shown)
                    .Tagged("quality stats counters 品質 統計 カウンター"),
                r.Labeled("確定した候補", "そのうち、一部でも確定した候補の数です。", accepted)
                    .Tagged("quality stats counters 品質 統計 カウンター"),
                r.Labeled("確定率", "表示した候補のうち、確定した割合です。", rate)
                    .Tagged("quality stats percent 品質 統計 割合 パーセント"),
                r.Labeled("確定した語数", "これまでに候補から確定した語数です。", words)
                    .Tagged("word count lifetime total 語数 単語数 通算 合計")),
            new SettingsCard("応答時間",
                r.Stacked("応答時間", "最近の候補が表示されるまでにかかった時間です。", chart)
                    .Tagged("speed timing duration recent requests chart graph milliseconds 速度 応答時間 遅延 グラフ ミリ秒")),
            new SettingsCard("トラッキング",
                r.Toggle("パフォーマンストラッキングを有効にする",
                    $"モデルへのリクエストごとに、時刻、モデル、所要時間を記録します。保持されるのは直近の{RequestLog.Capacity}件だけです。",
                    s => s.PerformanceTracking, (s, v) => s.PerformanceTracking = v)
                    .Tagged("stopwatch timing log record requests 計測 ログ 記録 リクエスト"),
                r.Stacked("最近のリクエスト", "", RecentRequests(context))
                    .Tagged("request log history timing latency model clear リクエスト 履歴 ログ 応答時間 クリア")));
    }

    /// <summary>The request log, newest first, with a button that empties it.</summary>
    private static StackPanel RecentRequests(SettingsContext context)
    {
        var log = context.Host.RequestLog;
        var rows = new StackPanel();
        var clear = Ui.Button("クリア", log.Clear);
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        clear.Margin = new Thickness(0, 8, 0, 0);

        void Update()
        {
            var entries = log.Entries;
            rows.Children.Clear();
            clear.Visibility = Ui.Shown(entries.Count > 0);
            if (entries.Count == 0)
            {
                rows.Children.Add(Ui.Text(context.Settings.PerformanceTracking
                    ? "まだリクエストは記録されていません。どこかで入力すると記録されます。"
                    : "パフォーマンストラッキングはオフです。上でオンにすると、リクエストを記録します。", "Caption"));
                return;
            }
            foreach (var entry in entries.Reverse())
            {
                var time = Ui.Text(entry.Timestamp.ToLocalTime().ToString("T", CultureInfo.CurrentCulture), "Mono");
                time.Width = 90;
                var latency = Ui.Text($"{entry.LatencyMs:N0} ms", "Mono");
                DockPanel.SetDock(time, Dock.Left);
                DockPanel.SetDock(latency, Dock.Right);
                var model = Ui.Text(entry.ModelName);
                model.TextTrimming = TextTrimming.CharacterEllipsis;
                rows.Children.Add(new DockPanel { Margin = new Thickness(0, 3, 0, 3), Children = { time, latency, model } });
            }
        }

        var view = new StackPanel { Children = { rows, clear } };
        var refresh = context.OnRefreshWhileVisible(view, Update);
        // Requests are recorded on the generating thread.
        void OnChanged() => rows.Dispatcher.BeginInvoke(refresh);
        log.Changed += OnChanged;
        context.Closed += () => log.Changed -= OnChanged;
        return view;
    }

    /// <summary>
    /// CPU, memory and GPU graphs. Sampling runs only while they are on screen, so a closed pane
    /// or a hidden settings window costs nothing.
    /// </summary>
    private static StackPanel LiveResources(SettingsContext context)
    {
        var store = new SystemMetricsStore(() => new SystemMetricsSampler());
        var cpu = Graph("CPU", "AccentBrush");
        cpu.Line.ScaleFormat = percent => $"{percent:N0}%";
        var memory = Graph("Memory", "GreenBrush");
        memory.Line.ScaleFormat = mb => $"{mb:N0} MB";
        var gpu = Graph("GPU", "PurpleBrush");
        gpu.Line.ScaleFormat = percent => $"{percent:N0}%";
        var device = Ui.Text("", "Caption");
        device.Margin = new Thickness(0, 6, 0, 0);

        var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 8) };
        foreach (var graph in new[] { cpu.View, memory.View, gpu.View }) panel.Children.Add(graph);
        cpu.View.Margin = memory.View.Margin = new Thickness(0, 0, 0, 14);
        panel.Children.Add(device);

        void Update()
        {
            var samples = store.Samples;
            var latest = samples.Count > 0 ? samples[^1] : null;

            cpu.Line.Show([.. samples.Select(s => (double?)s.CpuPercent)],
                MetricSeries.UpperBound(samples.Select(s => s.CpuPercent), 100));
            cpu.Value.Text = latest is null ? Missing : $"{latest.CpuPercent:N0}%";

            memory.Line.Show([.. samples.Select(s => (double?)Megabytes(s.MemoryBytes))],
                MetricSeries.UpperBound(samples.Select(s => Megabytes(s.MemoryBytes)), 128));
            memory.Value.Text = latest is null ? Missing : $"{Megabytes(latest.MemoryBytes):N0} MB";

            // The first reading only sets the baseline, so an empty GPU graph is normal for a moment.
            gpu.Line.EmptyMessage = samples.Count >= 3 ? "CotabbyのGPU使用率を取得できません" : "取得中…";
            gpu.Line.Show([.. samples.Select(s => s.GpuPercent)], 100);
            gpu.Value.Text = latest?.GpuPercent is { } share ? $"{share:N0}%" : Missing;

            string all = latest?.DeviceGpuPercent is { } percent ? $"{percent:N0}%" : Missing;
            string used = latest?.GpuMemoryBytes is { } bytes ? FormatBytes(bytes) : Missing;
            device.Text = $"すべてのアプリ: GPU {all} · 使用中のGPUメモリ {used}";
        }

        // Readings arrive on a timer thread.
        void OnChanged() => panel.Dispatcher.BeginInvoke(Update);
        store.Changed += OnChanged;

        bool sampling = false;
        void Sample(bool on)
        {
            if (on == sampling) return;
            sampling = on;
            if (on) store.BeginSampling();
            else store.EndSampling();
        }

        // A minimized window still counts as visible to WPF, so its state is checked too.
        Window? window = null;
        bool Wanted() => panel.IsVisible && window?.WindowState != WindowState.Minimized;
        void OnWindowState(object? sender, EventArgs e) => Sample(Wanted());
        panel.IsVisibleChanged += (_, _) =>
        {
            if (window is null && Window.GetWindow(panel) is { } owner)
            {
                window = owner;
                window.StateChanged += OnWindowState;
            }
            Sample(Wanted());
        };
        context.Closed += () =>
        {
            store.Changed -= OnChanged;
            if (window is not null) window.StateChanged -= OnWindowState;
            Sample(false);
            store.Dispose();
        };
        Update();
        return panel;
    }

    /// <summary>A graph with its name on the left and the latest value, in the graph's color, on the right.</summary>
    private static (FrameworkElement View, TextBlock Value, Sparkline Line) Graph(string title, string brushKey)
    {
        var name = Ui.Text(title, "Caption");
        name.FontWeight = FontWeights.SemiBold;
        var value = Ui.Text(Missing, "Mono").Themed(TextBlock.ForegroundProperty, brushKey);
        value.FontWeight = FontWeights.SemiBold;
        value.HorizontalAlignment = HorizontalAlignment.Right;

        var header = new Grid { Margin = new Thickness(0, 0, 0, 6), Children = { name, value } };
        var line = new Sparkline()
            .Themed(Sparkline.StrokeProperty, brushKey)
            .Themed(Sparkline.MutedProperty, "TextSecondary");
        return (new StackPanel { Children = { header, line } }, value, line);
    }

    private static double Megabytes(long bytes) => bytes / (1024.0 * 1024);

    private static string FormatBytes(long bytes) => bytes >= 1L << 30
        ? string.Format(CultureInfo.CurrentCulture, "{0:0.0} GB", bytes / (double)(1L << 30))
        : string.Format(CultureInfo.CurrentCulture, "{0:N0} MB", Megabytes(bytes));

    private static TextBlock Value() => Ui.Text("", "Mono");
}
