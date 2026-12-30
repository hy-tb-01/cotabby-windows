using System.Diagnostics;
using System.Text;

namespace Cotabby.Inference.ClaudeCli;

/// <summary>
/// Asks Claude through the Claude Code CLI in print mode, so it runs on the person's own Claude
/// subscription. Used for work sessions, which must not go to the usual endpoint. Settings, hooks,
/// MCP servers, tools and skills are left off, which brings a request from about thirty seconds
/// down to about two, and no session is written, so the request never shows up as a conversation.
/// </summary>
public sealed class ClaudeCliClient : IWorkModel
{
    public const string Model = "claude-sonnet-5-6";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    // Set by a Claude Code session the app was started from. A nested CLI may refuse to run, or
    // report itself as that session, while they are set.
    private static readonly string[] SessionVariables = ["CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT"];

    private readonly string _executable;
    private readonly string _workingDirectory;

    public ClaudeCliClient(string? executable = null, string? workingDirectory = null)
    {
        _executable = executable ?? DefaultExecutable();
        _workingDirectory = workingDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cotabby", "claude-cli");
    }

    /// <summary>Where the native installer puts the CLI.</summary>
    public static string DefaultExecutable() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");

    public bool IsAvailable => File.Exists(_executable);

    public string Name => $"Claude Code model {Model}";

    /// <summary>The CLI runs on the subscription, so no request has a price of its own, and it cannot stream.</summary>
    async Task<WorkAnswer> IWorkModel.GenerateAsync(
        string systemPrompt, string? context, string field, int maxTokens, CancellationToken ct, Action<string>? onPartial) =>
        new(await GenerateAsync(systemPrompt, context + field, ct).ConfigureAwait(false));

    /// <summary>The arguments of one request, apart from the user message, which goes on standard input.</summary>
    internal static IReadOnlyList<string> Arguments(string systemPrompt) =>
    [
        "-p",
        "--model", Model,
        "--tools", "",
        "--no-session-persistence",
        "--strict-mcp-config",
        "--setting-sources", "",
        "--disable-slash-commands",
        "--exclude-dynamic-system-prompt-sections",
        "--system-prompt", systemPrompt,
    ];

    public async Task<string> GenerateAsync(string systemPrompt, string userMessage, CancellationToken ct)
    {
        // An empty folder, so no CLAUDE.md is found from where the CLI runs.
        Directory.CreateDirectory(_workingDirectory);
        var start = new ProcessStartInfo(_executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _workingDirectory,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in Arguments(systemPrompt)) start.ArgumentList.Add(argument);
        foreach (var name in SessionVariables) start.Environment.Remove(name);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Claude Code could not be started.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteAsync(userMessage.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string text = await output.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                string reason = (await error.ConfigureAwait(false)).Trim();
                if (reason.Length == 0) reason = text.Trim();
                throw new InvalidOperationException(
                    $"Claude Code exited with {process.ExitCode}: {(reason.Length > 200 ? reason[..200] : reason)}");
            }
            return text.TrimEnd();
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("Claude Code did not answer in time.");
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It ended on its own meanwhile.
        }
    }
}
