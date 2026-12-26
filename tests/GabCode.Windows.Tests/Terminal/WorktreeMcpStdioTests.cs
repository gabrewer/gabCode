using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace GabCode.Windows.Tests.Terminal;

public sealed class WorktreeMcpStdioTests
{
    [Fact]
    public async Task Built_executable_negotiates_lists_tools_and_refuses_unbound_or_invalid_calls_without_ui()
    {
        var output = Path.Combine(AppContext.BaseDirectory, "../../../../../src/GabCode.Windows/bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0-windows/GabCode.Windows.exe");
        var start = new ProcessStartInfo(Path.GetFullPath(output), "--mcp-stdio")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.Environment.Remove("GABCODE_MCP_BINDING");
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"add_reference","arguments":{"kind":"markdown","value":"a.md"}}}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"list_references","arguments":{"worktree":"B"}}}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"remove_reference","arguments":{"kind":"issue","kind":"markdown","value":"a.md"}}}""");
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await stderr);
            var replies = (await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Assert.Equal(5, replies.Length);
            Assert.Equal("2025-06-18", replies[0].GetProperty("result").GetProperty("protocolVersion").GetString());
            Assert.Equal(new[] { "list_references", "add_reference", "remove_reference" }, replies[1].GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
            Assert.Equal("unavailable_context", ToolError(replies[2]));
            Assert.Equal("invalid_argument", ToolError(replies[3]));
            Assert.Equal("invalid_argument", ToolError(replies[4]));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static string? ToolError(JsonElement reply)
    {
        var result = reply.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        return result.GetProperty("structuredContent").GetProperty("code").GetString();
    }
}
