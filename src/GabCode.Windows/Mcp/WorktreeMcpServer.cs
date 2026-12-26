using System.Collections;
using System.IO;
using System.Text;
using System.Text.Json;
using GabCode.Windows.Projects;
using GabCode.Windows.Terminal.Conpty;

namespace GabCode.Windows.Mcp;

internal sealed class WorktreeMcpServer(string? binding)
{
    internal const string Mode = "--mcp-stdio";
    private const int MaximumMessage = 64 * 1024;
    private const string ContextMessage = "Start the MCP client inside a current gabCode worktree terminal.";
    private readonly record struct Reply(object Content, bool IsError = false);
    private bool initialized;

    internal static int Run()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        // Git must discover the bound workspace, not obey redirections inherited from the agent shell.
        foreach (DictionaryEntry v in Environment.GetEnvironmentVariables())
            if (v.Key is string key && key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable(key, null);

        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
        try
        {
            new WorktreeMcpServer(Environment.GetEnvironmentVariable(TerminalMcpJobBinding.Variable)).ServeAsync(input, output).GetAwaiter().GetResult();
            return 0;
        }
        catch (IOException) { return 1; }
    }

    internal async Task ServeAsync(TextReader input, TextWriter output)
    {
        var buffer = new char[4096];
        var message = new StringBuilder();
        var oversized = false;
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory())) != 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (oversized) continue;
                    if (message.Length < MaximumMessage) { message.Append(buffer[i]); continue; }
                    oversized = true;
                    message.Clear();
                    continue;
                }
                if (oversized) await SendAsync(output, RpcError(null, -32700, "Message too large."));
                else if (message.Length != 0) await HandleAsync(message.ToString(), output);
                message.Clear();
                oversized = false;
            }
        }
    }

    private async Task HandleAsync(string line, TextWriter output)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(line); }
        catch (JsonException) { await SendAsync(output, RpcError(null, -32700, "Invalid JSON.")); return; }
        using (document)
        {
            var request = document.RootElement;
            if (request.ValueKind != JsonValueKind.Object || Text(request, "jsonrpc") != "2.0" || Text(request, "method") is not { } method)
            {
                await SendAsync(output, RpcError(null, -32600, "Invalid request."));
                return;
            }
            if (!request.TryGetProperty("id", out var id)) return; // Notifications have no response or mutations.
            if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            {
                await SendAsync(output, RpcError(null, -32600, "Invalid request ID."));
                return;
            }
            request.TryGetProperty("params", out var parameters);
            object result;
            switch (method)
            {
                case "initialize":
                    if (Text(parameters, "protocolVersion") is not { } version)
                    {
                        await SendAsync(output, RpcError(id, -32602, "A protocol version is required."));
                        return;
                    }
                    initialized = true;
                    result = new { protocolVersion = version is "2025-03-26" or "2025-06-18" or "2025-11-25" ? version : "2025-06-18", capabilities = new { tools = new { } }, serverInfo = new { name = "gabCode", version = "1.0.0" } };
                    break;
                case "ping": result = new { }; break;
                case "tools/list" when initialized: result = new { tools = Tools }; break;
                case "tools/call" when initialized:
                    var reply = await CallAsync(parameters);
                    result = new { isError = reply.IsError, structuredContent = reply.Content, content = new[] { new { type = "text", text = JsonSerializer.Serialize(reply.Content) } } };
                    break;
                default:
                    await SendAsync(output, RpcError(id, -32601, "Method unavailable."));
                    return;
            }
            await SendAsync(output, new { jsonrpc = "2.0", id, result });
        }
    }

    private async Task<Reply> CallAsync(JsonElement parameters)
    {
        var name = Text(parameters, "name");
        if (name is not ("list_references" or "add_reference" or "remove_reference")) return Error("invalid_argument", "Unknown worktree reference tool.");
        parameters.TryGetProperty("arguments", out var args);
        var isList = name == "list_references";
        var kind = Text(args, "kind");
        var value = Text(args, "value");
        if (isList ? args.ValueKind != JsonValueKind.Undefined && !ExactProperties(args)
            : !ExactProperties(args, "kind", "value") || kind is not ("markdown" or "issue") || string.IsNullOrWhiteSpace(value))
            return Error("invalid_argument", "Supply only the tool's declared arguments.");

        var scope = TerminalMcpJobBinding.Resolve(binding, Environment.ProcessId);
        if (scope is null || !await IsRecognizedAsync(scope)) return Error("unavailable_context", ContextMessage);
        bool Live() => Directory.Exists(scope.Worktree) && TerminalMcpJobBinding.VerifyDescriptor(binding, Environment.ProcessId);
        var store = new WorktreeReferenceStore(contextIsLive: Live);
        try
        {
            if (isList)
            {
                var current = await store.ReadCollectionAsync(scope.Workspace, scope.Worktree);
                return new(new { references = current.MarkdownPaths.Select(p => Item("markdown", p)).Concat(current.Issues.Select(i => Item("issue", i.Url))).ToArray() });
            }
            var add = name == "add_reference";
            if (kind == "markdown")
            {
                var mutation = add ? await store.AddMarkdownAsync(scope.Workspace, scope.Worktree, value!) : await store.RemoveMarkdownAsync(scope.Workspace, scope.Worktree, value!);
                return Mutation(add, mutation.Changed, kind, mutation.Reference);
            }
            var issue = GitHubIssueReference.Parse(value!);
            var changed = add ? await store.AddIssueAsync(scope.Workspace, scope.Worktree, issue) : await store.RemoveIssueAsync(scope.Workspace, scope.Worktree, issue);
            return Mutation(add, changed.Changed, "issue", changed.Reference.Url);
        }
        catch (WorktreeReferenceContextUnavailableException) { return Error("unavailable_context", ContextMessage); }
        catch (Exception error) when (error is ArgumentException or FormatException or FileNotFoundException or PathTooLongException or NotSupportedException)
        { return Error("invalid_reference", "Supply a Markdown path or an HTTPS GitHub issue URL of the declared kind."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return Error("storage_failure", "Could not read or save local worktree references."); }
    }

    private static async Task<bool> IsRecognizedAsync(TerminalMcpJobBinding.LaunchScope scope)
    {
        if (scope.Git.Length == 0 || !Directory.Exists(scope.Worktree)) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var workspace = WorkspaceDocument.Parse(await File.ReadAllTextAsync(scope.Workspace, timeout.Token));
            var project = workspace.ResolveProjectPath(scope.Workspace);
            var discovery = new GitWorktreeDiscovery(scope.Git, TimeSpan.FromSeconds(3));
            var entries = await discovery.DiscoverEntriesAsync(project, cancellationToken: timeout.Token);
            return entries.Any(e => WorktreePath.Comparer.Equals(e.Path, scope.Worktree)) && Directory.Exists(scope.Worktree);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or FormatException or InvalidOperationException or TimeoutException or OperationCanceledException)
        { return false; }
    }

    private static Task SendAsync(TextWriter output, object reply) => output.WriteLineAsync(JsonSerializer.Serialize(reply));
    private static object RpcError(JsonElement? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
    private static Reply Error(string code, string message) => new(new { code, message }, true);
    private static object Item(string kind, string value) => new { kind, value };
    private static Reply Mutation(bool add, bool changed, string kind, string value) => new(new { status = add ? (changed ? "added" : "already_attached") : (changed ? "removed" : "not_attached"), reference = Item(kind, value) });
    private static string? Text(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    private static bool ExactProperties(JsonElement item, params string[] keys) => item.ValueKind == JsonValueKind.Object &&
        new HashSet<string>(keys, StringComparer.Ordinal).SetEquals(item.EnumerateObject().Select(p => p.Name)) && item.EnumerateObject().Count() == keys.Length;

    private static readonly object MutationSchema = new
    {
        type = "object",
        properties = new { kind = new { type = "string", @enum = new[] { "markdown", "issue" } }, value = new { type = "string", minLength = 1 } },
        required = new[] { "kind", "value" }, additionalProperties = false
    };
    private static readonly object[] Tools =
    [
        new { name = "list_references", description = "List references for this gabCode terminal's worktree.", inputSchema = new { type = "object", properties = new { }, additionalProperties = false } },
        new { name = "add_reference", description = "Attach an existing Markdown file or GitHub issue to this terminal's worktree.", inputSchema = MutationSchema },
        new { name = "remove_reference", description = "Detach a Markdown path or GitHub issue from this terminal's worktree without changing the file or issue.", inputSchema = MutationSchema },
    ];
}
