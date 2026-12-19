using System.IO;
using Cotabby.App.Settings;
using Cotabby.App.UI.Controls;
using Cotabby.Core.Models;

namespace Cotabby.App.UI.Settings.Panes;

internal static class EnginePane
{
    /// <summary>An empty id means the power source does not change the model.</summary>
    private static (string Value, string Label)[] PowerModels =>
    [
        ("", "現在のモデルを維持"),
        .. ModelCatalog.Available().Select(model => (model.Id, model.DisplayName)),
    ];

    public static SettingsPane Build(Rows r)
    {
        var context = r.Context;
        var runtimeStatus = new StatusLine();
        context.OnRefresh(() =>
        {
            var runtime = context.Host.Runtime;
            runtimeStatus.Set(runtime.IsReady, runtime.IsReady ? $"準備完了 · {runtime.ActiveModel?.DisplayName}" : "未読み込み");
        });

        return new SettingsPane("エンジンとモデル", "\uE950", "エンジンとモデルを選択",
        [
            new SettingsCard("エンジン",
                r.Combo("エンジン",
                    "ローカルモデルは、ダウンロードしたモデルファイルをこのPC上で実行します。"
                    + "エンドポイントは、自分で管理しているOpenAI互換サーバーに接続します。",
                    [(EngineKind.Local, "ローカルモデル"), (EngineKind.Endpoint, "OpenAI互換エンドポイント")],
                    s => s.Engine, (s, v) => s.Engine = v)
                    .Tagged("backend provider runtime local ollama openai compatible lm studio vllm on-device エンジン ローカル エンドポイント モデル")),
            new SettingsCard("電源",
                r.Toggle("電源に応じて切り替え",
                    "バッテリー駆動時と電源接続時で、使うローカルモデルを変えます。"
                    + "たとえば、バッテリー時は小さいモデルで節電し、充電中は大きいモデルを使えます。",
                    s => s.PowerModelSwitching, (s, v) => s.PowerModelSwitching = v)
                    .Tagged("battery plugged energy ac charger adaptive auto switch 電源 バッテリー 切り替え 充電"),
                r.Combo("バッテリー時", "バッテリー駆動中に使うローカルモデルです。", PowerModels,
                    s => s.BatteryModelId, (s, v) => s.BatteryModelId = v)
                    .Tagged("unplugged low power energy saver model バッテリー 省電力 モデル")
                    .VisibleWhen(s => s.PowerModelSwitching),
                r.Combo("電源接続時", "電源に接続している間に使うローカルモデルです。", PowerModels,
                    s => s.PluggedInModelId, (s, v) => s.PluggedInModelId = v)
                    .Tagged("ac charger wall power wired model 電源接続 充電 モデル")
                    .VisibleWhen(s => s.PowerModelSwitching)),
            .. Local(
                new SettingsCard("状態",
                    r.Labeled("モデルの状態", "ローカルモデルが読み込まれ、使える状態かどうかを表示します。", runtimeStatus)
                        .Tagged("loaded ready runtime running health loading 状態 読み込み 準備完了 モデル")),
                new SettingsCard("モデル",
                    r.Stacked("モデルのダウンロード",
                        "ダウンロードして実行できる厳選モデルです。ダウンロード済みのモデルをクリックすると切り替わります。"
                        + "電源に応じた切り替えがオンの場合、選んだモデルは現在の電源状態用になります。",
                        new ModelList(context))
                        .Tagged("selected active choose current default catalog fetch install get library "
                            + "delete remove add your own import gguf custom refresh rescan モデル ダウンロード 削除 追加 インポート 更新")),
                new SettingsCard("フォルダー", ModelsFolder(r))),
            .. new EndpointSection(r).Cards().Select(card => card.VisibleWhen(s => s.Engine == EngineKind.Endpoint)),
        ]);
    }

    /// <summary>The row that shows the models folder. The Advanced pane lists it too.</summary>
    public static SettingsRow ModelsFolder(Rows r) =>
        r.Action("モデルフォルダー", ModelCatalog.DefaultLocalDirectory(), "フォルダーを開く", OpenModelsFolder)
        .Tagged("path directory open reveal location storage downloaded files フォルダー 場所 保存先 モデル");

    public static void OpenModelsFolder()
    {
        var folder = ModelCatalog.DefaultLocalDirectory();
        Directory.CreateDirectory(folder);
        Ui.OpenPath(folder);
    }

    private static IEnumerable<SettingsCard> Local(params SettingsCard[] cards) =>
        cards.Select(card => card.VisibleWhen(s => s.Engine == EngineKind.Local));
}
