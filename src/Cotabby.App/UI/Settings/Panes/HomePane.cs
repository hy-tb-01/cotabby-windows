using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Cotabby.App.UI.Controls;
using Cotabby.Core.Macros;

namespace Cotabby.App.UI.Settings.Panes;

internal static class HomePane
{
    public static SettingsPane Build(Rows r, IReadOnlyList<SettingsPane> otherPanes)
    {
        var context = r.Context;
        var status = new StatusLine();
        var words = Ui.Text("", "Mono");
        // The switch sits beside the status, as on upstream's power card.
        var enabled = new CheckBox { ToolTip = "すべての場所でCotabbyをオン/オフにします" }.Styled("Toggle");
        enabled.Click += (_, _) => context.Change(s => s.Enabled = enabled.IsChecked == true);
        context.OnRefresh(() =>
        {
            var (ready, text) = context.Host.Status();
            status.Set(ready, text);
            enabled.IsChecked = context.Settings.Enabled;
            words.Text = $"{context.Host.Coordinator.Metrics.WordsAccepted:N0}";
        });

        return new SettingsPane("ホーム", "\uE80F", "概要と状態",
            new SettingsCard(null, Rows.Custom(Branding.Identity("どこで入力しても、もっと速く書ける。"))),
            new SettingsCard("状態",
                r.Labeled("Cotabby",
                    "どのアプリで入力していても、次の単語を候補として表示します。確定キーを押すと取り込めます。"
                    + "スイッチで、すべての場所のオン/オフを切り替えます。",
                    Ui.Across(status, enabled))
                    .Tagged("enable disable on off toggle pause resume active status power ホーム 状態 有効 無効 オン オフ"),
                r.Labeled("補完した語数", "これまでに候補から確定した語数です。", words)),
            new SettingsCard("クイック設定", Rows.Custom(QuickLinks(context, otherPanes))),
            new SettingsCard("マクロ", Rows.Custom(MacroReference())));
    }

    private static UniformGrid QuickLinks(SettingsContext context, IReadOnlyList<SettingsPane> panes)
    {
        var grid = new UniformGrid { Columns = 2, Margin = new Thickness(-4, 8, -4, 8) };
        foreach (var pane in panes)
        {
            var icon = Ui.Icon(pane.Glyph, 16).Themed(TextBlock.ForegroundProperty, "AccentBrush");
            icon.Width = 28;
            var text = new StackPanel { Children = { Ui.Text(pane.Title), Ui.Text(pane.Summary, "Caption") } };
            var link = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(4),
                Cursor = Cursors.Hand,
                Child = new DockPanel { Children = { icon, text } },
            }.Themed(Border.BackgroundProperty, "InputBg");
            link.MouseLeftButtonUp += (_, _) => context.Navigate(pane);
            grid.Children.Add(link);
        }
        return grid;
    }

    /// <summary>A collapsed list of every macro family. It is built the first time it is opened.</summary>
    private static StackPanel MacroReference()
    {
        var chevron = Ui.Icon("\uE76C", 10);
        var header = new DockPanel
        {
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            MinHeight = 44,
            Children = { chevron, Ui.Text("すべてのマクロ") },
        };
        chevron.Margin = new Thickness(2, 0, 10, 0);
        var body = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 10) };

        header.MouseLeftButtonUp += (_, _) =>
        {
            bool open = body.Visibility != Visibility.Visible;
            if (open && body.Children.Count == 0) FillMacroReference(body);
            body.Visibility = Ui.Shown(open);
            chevron.Text = open ? "\uE70D" : "\uE76C";
        };
        return new StackPanel { Children = { header, body } };
    }

    private static void FillMacroReference(StackPanel body)
    {
        foreach (var group in MacroReferenceCatalog.Build(MacroEngine.Standard()))
        {
            var title = new TextBlock { Text = group.Title, FontSize = 13, FontWeight = FontWeights.SemiBold };
            title.Margin = new Thickness(0, 10, 0, 2);
            body.Children.Add(title);
            body.Children.Add(Ui.Text(group.Summary, "Caption"));
            foreach (var example in group.Examples)
            {
                var input = Ui.Text("/" + example.Input, "Mono");
                input.Width = 190;
                var line = Ui.Across(input, Ui.Text(example.Result, "Mono").Themed(TextBlock.ForegroundProperty, "TextSecondary"));
                line.Margin = new Thickness(0, 5, 0, 0);
                body.Children.Add(line);
            }
        }
    }
}
