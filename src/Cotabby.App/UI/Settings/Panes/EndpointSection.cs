using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Cotabby.App.UI.Controls;
using Cotabby.Inference.OpenAICompatible;

namespace Cotabby.App.UI.Settings.Panes;

/// <summary>
/// The rows for an OpenAI-compatible endpoint. The API key goes only to the credential
/// store. It is never written to the settings file or shown again after saving.
/// </summary>
internal sealed class EndpointSection
{
    private readonly Rows _rows;
    private readonly SettingsContext _context;
    private readonly OpenAICompatibleConnectionModel _connection;
    private readonly CancellationTokenSource _closed = new();
    // Counts Test Connection clicks, so only the latest one acts on what its refresh found.
    private int _testAttempt;

    private readonly StatusLine _status = new();
    private readonly Button _test;
    private readonly ComboBox _discovered = new ComboBox { Width = 220, ToolTip = "サーバーで見つかったモデル" }.Styled("Combo");
    private readonly PasswordBox _key = new PasswordBox { Width = 240 }.Styled("PasswordInput");
    private readonly TextBlock _keyStatus = Ui.Text("", "Caption");
    private readonly PasswordBox _claudeKey = new PasswordBox { Width = 240 }.Styled("PasswordInput");
    private readonly TextBlock _claudeKeyStatus = Ui.Text("", "Caption");

    public EndpointSection(Rows rows)
    {
        _rows = rows;
        _context = rows.Context;
        _connection = new OpenAICompatibleConnectionModel(_context.Host.EndpointClient);
        _test = Ui.Button("接続をテスト", TestConnection, "AccentBtn");

        _context.Closed += _closed.Cancel;
        _connection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OpenAICompatibleConnectionModel.State)) ShowConnection();
        };
        _discovered.SelectionChanged += (_, _) =>
        {
            if (_discovered.SelectedItem is string model && model != _context.Settings.EndpointModel)
            {
                _context.Change(s => s.EndpointModel = model);
            }
        };
        // Showing the rows lists the server's models, so one can be picked without a connection test.
        _discovered.IsVisibleChanged += (_, _) =>
        {
            if (_discovered.IsVisible && _connection.State is OpenAICompatibleConnectionState.Idle) ListModels();
        };
        ShowConnection();
        ShowKeyStatus();
        ShowClaudeKeyStatus();
    }

    public SettingsCard[] Cards() =>
    [
        new SettingsCard("接続", ServerUrl(), ApiKey(), ClaudeApiKey()),
        new SettingsCard("エンドポイントのモデル",
            Model(),
            _rows.Segmented("API形式",
                "チャットは /v1/chat/completions を使います(推奨)。テキストは /v1/completions を使い、"
                + "生のプロンプトの続きを書くベースモデル向けです。",
                [(true, "チャット補完"), (false, "テキスト補完")],
                s => s.EndpointUsesChatApi, (s, v) => s.EndpointUsesChatApi = v)
                .Tagged("endpoint chat completion text completion api mode request openai エンドポイント チャット テキスト 補完 API形式")),
    ];

    private SettingsRow ServerUrl()
    {
        var url = new TextBox { Tag = OpenAICompatibleEndpointConfiguration.DefaultBaseUrl }.Styled("Input");
        _rows.Bind(url, s => s.EndpointBaseUrl, (s, v) =>
        {
            s.EndpointBaseUrl = v.Trim();
            // Models listed by the previous server do not apply to the new one.
            _connection.Invalidate();
        });
        var useDefault = Ui.Button("Ollamaの既定値を使う", () => _context.Change(s =>
        {
            s.EndpointBaseUrl = OpenAICompatibleEndpointConfiguration.DefaultBaseUrl;
            _connection.Invalidate();
        }));
        var warning = Ui.Text("", "Caption").Themed(TextBlock.ForegroundProperty, "OrangeBrush");
        warning.Margin = new Thickness(0, 8, 0, 0);

        _context.OnRefresh(() =>
        {
            var settings = _context.Settings;
            useDefault.IsEnabled = settings.EndpointBaseUrl != OpenAICompatibleEndpointConfiguration.DefaultBaseUrl;
            warning.Text = TryValidate(out var configuration, out var problem) ? configuration.PrivacyWarning ?? "" : problem;
            warning.Visibility = Ui.Shown(warning.Text.Length > 0);
        });

        DockPanel.SetDock(_test, Dock.Right);
        _test.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(useDefault, Dock.Right);
        var content = new StackPanel
        {
            Children =
            {
                new DockPanel { Children = { _test, url } },
                new DockPanel { Margin = new Thickness(0, 8, 0, 0), Children = { useDefault, _status } },
                warning,
            },
        };
        return _rows.Stacked("サーバーURL",
            "OpenAI互換サーバーのアドレスです。アドレスにパスがない場合、Cotabbyが /v1 を補います。"
            + "Ollamaの既定は http://127.0.0.1:11434 です。", content)
            .Tagged("endpoint url host ollama localhost openai v1 connect connection status lm studio vllm サーバー URL アドレス 接続 エンドポイント");
    }

    private SettingsRow ApiKey()
    {
        var save = Ui.Button("保存", () => StoreKey(() => _context.Host.EndpointCredentials.SaveApiKey(_key.Password)));
        var clear = Ui.Button("クリア", () => StoreKey(_context.Host.EndpointCredentials.DeleteApiKey));
        var content = new StackPanel { Children = { Ui.Across(_key, save, clear), _keyStatus } };
        _keyStatus.Margin = new Thickness(0, 8, 0, 0);
        return _rows.Stacked("APIキー",
            "任意のベアラートークンです。Windowsアカウント用に暗号化して保存されます。Ollamaでは不要です。", content)
            .Tagged("endpoint token bearer credential authentication password APIキー トークン 認証 資格情報");
    }

    private SettingsRow ClaudeApiKey()
    {
        var store = _context.Host.ClaudeCredentials;
        var save = Ui.Button("保存", () => StoreClaudeKey(() => store.SaveApiKey(_claudeKey.Password)));
        var clear = Ui.Button("クリア", () => StoreClaudeKey(store.DeleteApiKey));
        var content = new StackPanel { Children = { Ui.Across(_claudeKey, save, clear), _claudeKeyStatus } };
        _claudeKeyStatus.Margin = new Thickness(0, 8, 0, 0);
        return _rows.Stacked("Claude APIキー(AIエージェントとブラウザ用)",
            "Claude・Codex・Antigravity と、ブラウザの入力欄の予測を Claude Sonnet 5.6 に API で直接送ります。Windowsアカウント用に暗号化して保存されます。"
            + "空のときは Claude Code(サブスク)経由で送ります。", content)
            .Tagged("claude anthropic sonnet api key work 会社 業務 APIキー");
    }

    private void StoreClaudeKey(Action store)
    {
        try
        {
            store();
            _claudeKey.Clear();
            ShowClaudeKeyStatus();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _claudeKeyStatus.Text = "保存済みのキーを更新できませんでした。" + ex.Message;
        }
    }

    private void ShowClaudeKeyStatus()
    {
        bool stored;
        try
        {
            stored = _context.Host.ClaudeCredentials.ReadApiKey() is not null;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            stored = false;
        }
        _claudeKeyStatus.Text = stored
            ? "保存済みです。AIエージェントとブラウザの入力は Claude API に送ります。"
            : "保存されていません。AIエージェントとブラウザの入力は Claude Code 経由で送ります。";
    }

    private SettingsRow Model()
    {
        var model = new TextBox { Tag = "モデル識別子を入力", Width = 220, Margin = new Thickness(0, 8, 0, 0) }.Styled("Input");
        _rows.Bind(model, s => s.EndpointModel, (s, v) => s.EndpointModel = v.Trim());
        _context.OnRefresh(SelectDiscovered);
        return _rows.Labeled("モデル",
            "一覧から選ぶか、識別子を手入力します。変更はすぐに反映されます。",
            new StackPanel { Margin = new Thickness(0, 9, 0, 9), Children = { _discovered, model } })
            .Tagged("endpoint identifier ollama lm studio vllm モデル 識別子 エンドポイント");
    }

    /// <summary>Builds the endpoint configuration, or gives the user-facing problem with the settings.</summary>
    private bool TryValidate(
        [NotNullWhen(true)] out OpenAICompatibleEndpointConfiguration? configuration,
        [NotNullWhen(false)] out string? problem)
    {
        var settings = _context.Settings;
        try
        {
            configuration = new OpenAICompatibleEndpointConfiguration(settings.EndpointSettings);
            problem = null;
            return true;
        }
        catch (OpenAICompatibleEndpointException ex)
        {
            configuration = null;
            problem = ex.Message;
            return false;
        }
    }

    private async void TestConnection()
    {
        int attempt = ++_testAttempt;
        if (!TryValidate(out var configuration, out var problem))
        {
            _connection.SetFailure(problem);
            return;
        }
        try
        {
            await _connection.RefreshAsync(configuration, ReadKey(), _closed.Token);

            // A refresh cancelled by closing the window, overtaken by a later test or made stale by
            // a new server address returns quietly, and its models must not pick the endpoint model.
            if (_closed.IsCancellationRequested || attempt != _testAttempt
                || _connection.State is not OpenAICompatibleConnectionState.Ready)
            {
                return;
            }
            var current = _context.Settings.EndpointModel;
            var preferred = OpenAICompatibleModelSelectionResolver.PreferredSelection(current, _connection.Models);
            if (preferred is not null && preferred != current) _context.Change(s => s.EndpointModel = preferred);
        }
        catch (Exception ex)
        {
            _context.Host.LogError(ex, "Testing the endpoint connection failed.");
        }
    }

    /// <summary>Fills the model list. Unlike a test, it never changes the selected model.</summary>
    private async void ListModels()
    {
        if (!TryValidate(out var configuration, out _)) return;
        try
        {
            await _connection.RefreshAsync(configuration, ReadKey(), _closed.Token);
        }
        catch (Exception ex)
        {
            _context.Host.LogError(ex, "Listing the endpoint's models failed.");
        }
    }

    private void ShowConnection()
    {
        var state = _connection.State;
        _status.Set(state is OpenAICompatibleConnectionState.Ready, state.Summary);
        _test.IsEnabled = state is not OpenAICompatibleConnectionState.Connecting;
        _discovered.ItemsSource = _connection.Models.Select(model => model.Id).ToList();
        _discovered.IsEnabled = _connection.Models.Count > 0;
        SelectDiscovered();
    }

    private void SelectDiscovered() => _discovered.SelectedItem = _context.Settings.EndpointModel;

    private void StoreKey(Action store)
    {
        try
        {
            store();
            _key.Clear();
            ShowKeyStatus();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _keyStatus.Text = "保存済みのキーを更新できませんでした。" + ex.Message;
        }
    }

    private void ShowKeyStatus() => _keyStatus.Text = ReadKey() is null ? "APIキーは保存されていません。" : "APIキーが保存されています。";

    /// <summary>The stored key, or null when there is none or it cannot be decrypted.</summary>
    private string? ReadKey()
    {
        try
        {
            return _context.Host.EndpointCredentials.ReadApiKey();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
