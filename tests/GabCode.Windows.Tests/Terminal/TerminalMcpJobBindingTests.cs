using System.IO;
using GabCode.Windows.Terminal.Conpty;

namespace GabCode.Windows.Tests.Terminal;

public sealed class TerminalMcpJobBindingTests
{
    [Fact]
    public async Task Real_conpty_job_binds_child_to_launch_scope_and_rejects_wrong_or_expired_scope()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode MCP job Ω " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var workspace = Path.Combine(root, "project.gabcode-workspace");
            var a = Path.Combine(root, "worktree A");
            var b = Path.Combine(root, "worktree B");
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);
            await using var first = Shell(workspace, a);
            await using var second = Shell(workspace, b);
            var output = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            first.TerminalOutput += (_, e) => { if (e.Data.Contains("BINDING_PROBE=", StringComparison.Ordinal)) output.TrySetResult(e.Data); };
            await Task.WhenAll(first.StartAsync(), second.StartAsync());
            var aInfo = first.McpBinding!;
            var bInfo = second.McpBinding!;
            Assert.True(TerminalMcpJobBinding.VerifyDescriptor(aInfo.Descriptor, first.ProcessId!.Value));
            Assert.False(TerminalMcpJobBinding.VerifyDescriptor(bInfo.Descriptor, first.ProcessId.Value));
            var descriptorJson = System.Text.Json.Nodes.JsonNode.Parse(Convert.FromBase64String(aInfo.Descriptor))!;
            descriptorJson["Scope"]!["Worktree"] = b;
            var forged = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(descriptorJson.ToJsonString()));
            Assert.False(TerminalMcpJobBinding.VerifyDescriptor(forged, first.ProcessId.Value));
            Assert.False(TerminalMcpJobBinding.VerifyDescriptor(aInfo.Descriptor, Environment.ProcessId));
            Assert.True(aInfo.IsProcessBound(first.ProcessId!.Value));
            Assert.False(bInfo.IsProcessBound(first.ProcessId.Value));
            Assert.False(aInfo.IsProcessBound(Environment.ProcessId));
            await first.WriteInputAsync("echo BINDING_PROBE=%GABCODE_MCP_BINDING%\r");
            Assert.Contains(aInfo.Descriptor, await output.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            await first.CloseAsync();
            Assert.False(aInfo.IsProcessBound(Environment.ProcessId));
            Assert.False(aInfo.IsLive);
            Assert.False(TerminalMcpJobBinding.VerifyDescriptor(aInfo.Descriptor, first.ProcessId ?? -1));
            Assert.True(bInfo.IsLive);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Root_shell_exit_revokes_binding_and_terminates_job_owned_descendant()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode MCP exit Ω " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var connection = Shell(Path.Combine(root, "project.gabcode-workspace"), root);
            var childSeen = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var text = new System.Text.StringBuilder();
            connection.TerminalOutput += (_, output) =>
            {
                lock (text)
                {
                    text.Append(output.Data);
                    var match = System.Text.RegularExpressions.Regex.Match(text.ToString(), @"MCP_CHILD=(\d+)");
                    if (match.Success) childSeen.TrySetResult(int.Parse(match.Groups[1].Value));
                }
            };
            await connection.StartAsync();
            var binding = connection.McpBinding!;
            await connection.WriteInputAsync("powershell -NoProfile -Command \"$p=Start-Process -FilePath $env:ComSpec -ArgumentList '/d /c timeout /t 120 > nul' -PassThru; Write-Output ('MCP_CHILD='+$p.Id)\"\r");
            var childId = await childSeen.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var child = System.Diagnostics.Process.GetProcessById(childId);
            Assert.True(TerminalMcpJobBinding.VerifyDescriptor(binding.Descriptor, childId));
            await connection.WriteInputAsync("exit\r");
            await connection.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(binding.IsLive);
            Assert.False(TerminalMcpJobBinding.VerifyDescriptor(binding.Descriptor, childId));
            await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Null(connection.Failure);
        }
        finally { Directory.Delete(root, true); }
    }

    private static ConptyTerminalConnection Shell(string workspace, string worktree) => new(new TerminalProcessOptions(
        Environment.GetEnvironmentVariable("ComSpec")!, "/d /q", worktree, TimeSpan.FromSeconds(2), workspacePath: workspace));
}
