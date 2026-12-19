using Cotabby.Core.Support;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Cotabby.App.UI.Controls;
using Cotabby.Core.Overlay;
using Cotabby.Core.Overlay.Font;

namespace Cotabby.App.UI.Settings.Panes;

internal static class AppearancePane
{
    // The ranges and steps match the macOS app.
    private const double MinOpacity = SettingsValues.MinOpacity;
    private const double MinSize = SettingsValues.MinSizeMultiplier;
    private const double MaxSize = SettingsValues.MaxSizeMultiplier;
    private const double FastestFade = SettingsValues.MinFadeSeconds;
    private const double SlowestFade = SettingsValues.MaxFadeSeconds;
    private const double PreviewFontSize = 16;

    /// <summary>Half dark and half light, which reads as following the system theme.</summary>
    private static readonly Brush AutomaticFill = new LinearGradientBrush(
        [
            new GradientStop(Color.FromRgb(0x3A, 0x3A, 0x3A), 0.5),
            new GradientStop(Color.FromRgb(0xD6, 0xD6, 0xD6), 0.5),
        ],
        new Point(0, 0), new Point(1, 0));

    public static SettingsPane Build(Rows r) => new("外観", "\uE790", "ゴーストテキストのスタイルと表示",
        new SettingsCard("プレビュー", Rows.Custom(Preview(r.Context))),
        new SettingsCard("表示",
            r.Segmented("候補のスタイル",
                "インラインは入力中の行の続きをゴーストテキストで表示します。ポップアップはカーソルの下にカードを表示します。"
                + "自動では、インラインだと入力済みの文字に重なる場合だけカードを使います。",
                [
                    (SuggestionDisplayMode.Auto, "自動"),
                    (SuggestionDisplayMode.Inline, "インライン"),
                    (SuggestionDisplayMode.Popup, "ポップアップ"),
                ],
                s => s.DisplayMode, (s, v) => s.DisplayMode = v)
                .Tagged("mirror card ghost overlay render mode position 表示 位置 カード インライン ポップアップ"),
            r.Toggle("生成中も候補を表示",
                "モデルが書くそばから、ゴーストテキストをトークン単位で表示し、途中でも確定できるようにします。"
                + "オフの場合は、候補が書き終わってから表示します。",
                s => s.StreamWhileGenerating, (s, v) => s.StreamWhileGenerating = v)
                .Tagged("stream streaming live tokens progressive incremental early partial typewriter 生成中 ストリーミング 逐次 途中"),
            r.Toggle("候補をフェードイン",
                "新しい候補を、一度に表示せずなめらかにフェードインさせます。",
                s => s.FadeInSuggestions, (s, v) => s.FadeInSuggestions = v)
                .Tagged("animation animate transition smooth appear instant motion フェード アニメーション なめらか"),
            // The slider runs from slow to fast, so its value is the duration mirrored inside the range.
            r.Slider("フェードの速さ", "右にドラッグすると、新しい候補がより素早くフェードインします。",
                FastestFade, SlowestFade, 0.05, v => $"{Mirror(v) * 1000:0} ms",
                s => Mirror(s.FadeInSeconds), (s, v) => s.FadeInSeconds = Mirror(v))
                .Tagged("duration faster slower quick animation 速さ 速度 フェード 長さ")
                .VisibleWhen(s => s.FadeInSuggestions),
            r.Toggle("確定キーのヒントを表示",
                "ゴーストテキストの横に確定キーのバッジを表示し、どのキーで挿入できるかを分かりやすくします。",
                s => s.ShowAcceptanceHint, (s, v) => s.ShowAcceptanceHint = v)
                .Tagged("badge keycap tip label tab ヒント バッジ キー 確定")),
        new SettingsCard("ゴーストテキスト",
            r.Stacked("ゴーストテキストの色",
                "インライン候補の色です。自動はライト/ダークに合わせて切り替わります。", Swatches(r.Context))
                .Tagged("theme dark light tint highlight shade 色 カラー テーマ ダーク ライト"),
            r.Slider("ゴーストテキストの不透明度", "確定する前のインライン候補をどれだけ薄く表示するかを調整します。",
                MinOpacity, 1.0, 0.1, v => $"{v * 100:0}%",
                s => s.GhostTextOpacity, (s, v) => s.GhostTextOpacity = v)
                .Tagged("transparency fade alpha translucent dim brightness visibility 不透明度 透明 薄さ 濃さ"),
            r.Slider("ゴーストテキストのサイズ",
                "候補の表示サイズを微調整します。大きすぎると感じるときは下げてください。",
                MinSize, MaxSize, 0.1, v => $"{v * 100:0}%",
                s => s.GhostTextSizeMultiplier, (s, v) => s.GhostTextSizeMultiplier = v)
                .Tagged("font scale bigger smaller larger zoom multiplier サイズ 大きさ 拡大 縮小 文字"),
            // Each limit pushes the other along so the floor never sits above the ceiling.
            r.Slider("ゴーストテキストの最小サイズ",
                "文字が極端に小さい入力欄でも、候補がこのサイズより小さく表示されることはありません。",
                GhostFontSizeLimits.MinimumFloor, GhostFontSizeLimits.MaximumFloor, 1, v => $"{v:0}",
                s => s.GhostFontSizeFloor,
                (s, v) => (s.GhostFontSizeFloor, s.GhostFontSizeCeiling) = (v, Math.Max(s.GhostFontSizeCeiling, v)))
                .Tagged("smallest minimum floor limit min tiny too small point size clamp font 最小 サイズ 下限 小さい"),
            r.Slider("ゴーストテキストの最大サイズ",
                "文字が非常に大きい入力欄でも、候補がこのサイズより大きく表示されることはありません。",
                GhostFontSizeLimits.MinimumCeiling, GhostFontSizeLimits.MaximumCeiling, 1, v => $"{v:0}",
                s => s.GhostFontSizeCeiling,
                (s, v) => (s.GhostFontSizeCeiling, s.GhostFontSizeFloor) = (v, Math.Min(s.GhostFontSizeFloor, v)))
                .Tagged("largest maximum ceiling cap limit max too big oversized point size clamp font 最大 サイズ 上限 大きい")));

    private static double Mirror(double fade) => Math.Round(FastestFade + SlowestFade - fade, 2);

    private static Border Preview(SettingsContext context)
    {
        var typed = new TextBlock { Text = "候補は ", VerticalAlignment = VerticalAlignment.Center };
        var ghost = new TextBlock { Text = "このように表示されます", VerticalAlignment = VerticalAlignment.Center };
        var hintLabel = Ui.Text("", "KeycapText");
        var hint = new Border { Margin = new Thickness(6, 0, 0, 0), Child = hintLabel }.Styled("Keycap");

        context.OnRefresh(() =>
        {
            var settings = context.Settings;
            typed.FontSize = ghost.FontSize = PreviewFontSize * settings.GhostTextSizeMultiplier;
            ghost.Opacity = settings.GhostTextOpacity;
            if (GhostTextPalette.Resolve(settings.GhostTextColor) is { } color)
            {
                ghost.Foreground = new SolidColorBrush(color);
            }
            else
            {
                ghost.Themed(TextBlock.ForegroundProperty, "TextSecondary");
            }
            hintLabel.Text = settings.AcceptWord.Label;
            hint.Visibility = Ui.Shown(settings.ShowAcceptanceHint && settings.AcceptWord.IsBound);
        });

        return new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 11, 0, 11),
            MinHeight = 48,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { typed, ghost, hint } },
        }.Themed(Border.BackgroundProperty, "InputBg").Themed(Border.BorderBrushProperty, "CardBorder");
    }

    private static StackPanel Swatches(SettingsContext context)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        context.OnRefresh(() =>
        {
            panel.Children.Clear();
            foreach (var (id, label) in GhostTextPalette.Presets)
            {
                bool selected = string.Equals(context.Settings.GhostTextColor, id, StringComparison.OrdinalIgnoreCase);
                panel.Children.Add(Swatch(id, label, selected, () => context.Change(s => s.GhostTextColor = id)));
            }
        });
        return panel;
    }

    private static Grid Swatch(string id, string label, bool selected, Action choose)
    {
        var cell = new Grid
        {
            Width = 26,
            Height = 26,
            Margin = new Thickness(0, 0, 5, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = label,
        };
        if (selected)
        {
            cell.Children.Add(new Ellipse { Width = 24, Height = 24, StrokeThickness = 2 }
                .Themed(Shape.StrokeProperty, "AccentBrush"));
        }
        cell.Children.Add(new Ellipse
        {
            Width = 18,
            Height = 18,
            Fill = GhostTextPalette.Resolve(id) is { } color ? new SolidColorBrush(color) : AutomaticFill,
            // A faint outline keeps light swatches visible on white cards.
            Stroke = new SolidColorBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00)),
            StrokeThickness = 1,
        });
        cell.MouseLeftButtonUp += (_, _) => choose();
        return cell;
    }
}
