namespace Cotabby.Core.Macros;

/// <summary>One reference row, a query (without the <c>/</c>) and the text it inserts.</summary>
public sealed record MacroReferenceExample(string Input, string Result);

/// <summary>A macro family with a short description and a few worked examples.</summary>
public sealed record MacroReferenceGroup(string Title, string Summary, IReadOnlyList<MacroReferenceExample> Examples);

/// <summary>
/// Reference listing of every macro family for a settings pane. Examples run through the
/// real engine so the listing cannot drift from actual behavior. An example the engine
/// declines is dropped rather than shown with a stale result.
/// </summary>
public static class MacroReferenceCatalog
{
    private static readonly (string Title, string Summary, string[] Inputs)[] Families =
    [
        (
            "計算",
            "四則演算(+ - * /)、べき乗(^)、かっこ、小数、末尾の %(パーセント)に対応した安全な計算です。"
                + "確定すると計算結果だけが入力されます。",
            ["5+5=", "2^10=", "(3+4)*5=", "100*15%=", "12/4="]
        ),
        (
            "単位換算",
            "長さ・重さ・温度・体積の単位を換算します。すべてオフラインで動きます。",
            ["10km->mi", "100f->c", "5ft->m", "2lb->kg", "3cup->ml"]
        ),
        (
            "通貨換算",
            "内蔵のおおよその為替レート表を使い、オフラインで通貨を換算します。"
                + "通貨コード(USD など)、記号($ など)、一般的な名前(dollars など)が使えます。",
            ["100usd->eur", "50gbp->jpy", "100 dollars to yen", "$25 to cad"]
        ),
        (
            "日付と時刻",
            "地域の書式に合わせた日付と時刻です。曜日の指定(next-fri)、相対指定(+3d)、"
                + "書式の指定((iso)、(long)、(short)、(24h))に対応しています。",
            ["today", "now", "tomorrow", "next-fri", "+3d", "+1week", "today(iso)", "now(24h)"]
        ),
        (
            "乱数と生成",
            "乱数、サイコロ(/d20)、コイントス、UUID を生成します。",
            ["random", "random(100)", "random(1,6)", "d20", "coin", "uuid"]
        ),
    ];

    public static IReadOnlyList<MacroReferenceGroup> Build(MacroEngine engine) =>
    [
        .. Families.Select(family => new MacroReferenceGroup(
            family.Title,
            family.Summary,
            [
                .. family.Inputs
                    .Select(input => (Input: input, Result: engine.Evaluate(input)))
                    .Where(example => example.Result is not null)
                    .Select(example => new MacroReferenceExample(example.Input, example.Result!.InsertionText)),
            ])),
    ];
}
