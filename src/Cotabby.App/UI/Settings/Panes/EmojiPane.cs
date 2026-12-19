using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Cotabby.App.Settings;
using Cotabby.App.UI.Controls;
using Cotabby.Core.Emoji;

namespace Cotabby.App.UI.Settings.Panes;

internal static class EmojiPane
{
    private static readonly FontFamily EmojiFont = new("Segoe UI Emoji");

    /// <summary>
    /// Cell colors in <see cref="EmojiSkinTone"/> order. WPF draws emoji in one color,
    /// so the cell behind the sample hand carries the tone it stands for.
    /// </summary>
    private static readonly Color[] SkinToneColors =
    [
        Color.FromRgb(0xFF, 0xCC, 0x4D),
        Color.FromRgb(0xF7, 0xDE, 0xCE),
        Color.FromRgb(0xF3, 0xD2, 0xA2),
        Color.FromRgb(0xD5, 0xAB, 0x88),
        Color.FromRgb(0xAF, 0x7E, 0x57),
        Color.FromRgb(0x7C, 0x53, 0x3E),
    ];

    public static SettingsPane Build(Rows r)
    {
        var context = r.Context;
        return new SettingsPane("絵文字とマクロ", "\uE76E", "インライン絵文字ピッカーとスラッシュマクロ",
            new SettingsCard("絵文字ピッカー",
                r.Toggle("インライン絵文字ピッカー",
                    ":smile のように名前を入力するとその場で検索できます。単語を確定するショートカットを押すと、"
                    + "選んだ絵文字を挿入します。",
                    s => s.EmojiPickerEnabled, (s, v) => s.EmojiPickerEnabled = v)
                    .Tagged("smile colon emoticon face symbol 絵文字 顔文字 ピッカー 検索")),
            new SettingsCard("候補",
                r.Labeled("肌の色",
                    "標準以外の肌の色を選ぶと、候補には選んだ色が先に表示され、標準の絵文字がその次に並びます。",
                    GlyphPicker(context, Enum.GetValues<EmojiSkinTone>(),
                        tone => (tone.SampleGlyph(), $"{tone.DisplayName()} の肌の色", SkinToneColors[(int)tone]),
                        s => s.EmojiSkinTone, (s, v) => s.EmojiSkinTone = v))
                    .Tagged("color complexion 肌 色 肌の色 スキントーン"),
                r.Labeled("人の絵文字のスタイル",
                    "絵文字に選択肢がある場合に、人・男性・女性のどのバリエーションを使うかを選びます。",
                    GlyphPicker(context, Enum.GetValues<EmojiGender>(),
                        gender => (gender.SampleGlyph(), $"{gender.DisplayName()} のバリエーション", null),
                        s => s.EmojiGender, (s, v) => s.EmojiGender = v))
                    .Tagged("gender person man woman neutral default 性別 男性 女性 人 バリエーション"),
                r.Action("絵文字の履歴",
                    "最近使った絵文字や、よく使う絵文字の履歴を消去し、ピッカーの並び順を最初からやり直します。",
                    "履歴を消去", () => context.Host.EmojiPicker.ClearHistory())
                    .Tagged("recent recents reset frequently used 履歴 消去 クリア 最近"))
                .VisibleWhen(s => s.EmojiPickerEnabled),
            new SettingsCard("マクロ",
                r.Toggle("インラインマクロ",
                    "/ に続けてマクロを入力します。日付(today, tmrw, next-fri)、計算(5+5=)、単位(10km to mi)、"
                    + "通貨($100 to eur)、乱数(dice, random(1,6))に対応しています。"
                    + "単語を確定するショートカットを押すと、結果を挿入します。",
                    s => s.MacrosEnabled, (s, v) => s.MacrosEnabled = v)
                    .Tagged("macro math convert currency date random expansion slash snippet formula calculator マクロ 計算 単位 通貨 日付 乱数")));
    }

    /// <summary>A row of emoji cells where one is selected. A fill colors the cell behind the glyph.</summary>
    private static StackPanel GlyphPicker<T>(
        SettingsContext context, IReadOnlyList<T> values, Func<T, (string Glyph, string Name, Color? Fill)> describe,
        Func<AppSettings, T> get, Action<AppSettings, T> set)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        context.OnRefresh(() =>
        {
            panel.Children.Clear();
            var current = get(context.Settings);
            foreach (var value in values)
            {
                var (glyph, name, fill) = describe(value);
                bool selected = EqualityComparer<T>.Default.Equals(value, current);
                var text = new TextBlock
                {
                    Text = glyph,
                    FontFamily = EmojiFont,
                    FontSize = 17,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var cell = new Border
                {
                    Width = 34,
                    Height = 30,
                    Margin = new Thickness(6, 0, 0, 0),
                    CornerRadius = new CornerRadius(7),
                    BorderThickness = new Thickness(selected ? 2 : 1),
                    Cursor = Cursors.Hand,
                    ToolTip = name,
                    Child = text,
                }.Themed(Border.BorderBrushProperty, selected ? "AccentBrush" : "CardBorder");
                if (fill is { } color)
                {
                    // The glyph is drawn dark on light tones and light on dark ones so it stays readable.
                    bool light = (color.R * 299 + color.G * 587 + color.B * 114) / 1000 > 140;
                    cell.Background = new SolidColorBrush(color);
                    text.Foreground = light ? Brushes.Black : Brushes.White;
                }
                else
                {
                    cell.Themed(Border.BackgroundProperty, selected ? "AccentTint" : "InputBg");
                }
                cell.MouseLeftButtonUp += (_, _) => context.Change(s => set(s, value));
                panel.Children.Add(cell);
            }
        });
        return panel;
    }
}
