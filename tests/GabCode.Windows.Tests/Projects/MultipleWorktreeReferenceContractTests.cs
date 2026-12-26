using System.IO;
using System.Text.Json;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

public sealed class MultipleWorktreeReferenceContractTests
{
    [Theory]
    [InlineData("multiple-add-list")]
    [InlineData("duplicate-canonical-issue")]
    [InlineData("migration-restart")]
    [InlineData("detach-missing-preserves-others")]
    [InlineData("duplicate-normalized-markdown")]
    [InlineData("detach-issue-leaves-other-references")]
    [InlineData("invalid-preserves-state")]
    [InlineData("concurrent-add-no-loss")]
    [InlineData("remove-absent")]
    [InlineData("storage-failure")]
    public async Task Store_executes_shared_collection_scenarios(string id)
    {
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../tests/fixtures/mcp-worktree-references/cases.json"));
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(fixture));
        var scenario = document.RootElement.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);
        var root = Path.Combine(Path.GetTempPath(), "gabCode shared fixture Ω " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var storeFile = Path.Combine(root, "refs.json");
        FileStream? writeBlocker = null;
        try
        {
            foreach (var name in new[] { "A", "B" })
            {
                var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                await File.WriteAllTextAsync(Path.Combine(folder, "a.md"), "a");
                await File.WriteAllTextAsync(Path.Combine(folder, "b.md"), "b");
            }
            var store = new WorktreeReferenceStore(storeFile);
            WorktreeReferenceCollection? listed = null;
            string? status = null;
            string? error = null;
            foreach (var step in scenario.GetProperty("steps").EnumerateArray())
            {
                var worktree = step.TryGetProperty("worktree", out var target) ? Path.Combine(root, target.GetString()!) : root;
                var op = step.GetProperty("op").GetString();
                switch (op)
                {
                    case "add":
                    case "remove":
                        var value = step.GetProperty("value").GetString()!;
                        var add = op == "add";
                        try
                        {
                            bool changed;
                            if (step.GetProperty("kind").GetString() == "markdown")
                            {
                                var input = value.StartsWith("A/", StringComparison.Ordinal) ? Path.Combine(root, value) : value;
                                changed = (add ? await store.AddMarkdownAsync(root, worktree, input) : await store.RemoveMarkdownAsync(root, worktree, input)).Changed;
                            }
                            else
                            {
                                var input = GitHubIssueReference.Parse(value);
                                changed = (add ? await store.AddIssueAsync(root, worktree, input) : await store.RemoveIssueAsync(root, worktree, input)).Changed;
                            }
                            status = add ? (changed ? "added" : "already_attached") : (changed ? "removed" : "not_attached");
                        }
                        catch (Exception ex) when (ex is ArgumentException or FormatException or FileNotFoundException)
                        {
                            error = "invalid_reference";
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            error = "storage_failure";
                        }
                        finally
                        {
                            writeBlocker?.Dispose();
                            writeBlocker = null;
                        }
                        break;
                    case "list":
                        listed = await store.ReadCollectionAsync(root, worktree);
                        break;
                    case "migrate":
                        var key = $"{Path.GetFullPath(root)}\u001F{WorktreePath.Normalize(worktree)}";
                        await File.WriteAllTextAsync(storeFile, JsonSerializer.Serialize(new Dictionary<string, object>
                        {
                            [key] = new { MarkdownPath = Path.Combine(worktree, step.GetProperty("markdown").GetString()!), IssueUrl = step.GetProperty("issue").GetString() }
                        }));
                        break;
                    case "restart":
                        store = new WorktreeReferenceStore(storeFile);
                        break;
                    case "delete_file":
                        File.Delete(Path.Combine(root, step.GetProperty("value").GetString()!));
                        break;
                    case "concurrent_add":
                        var secondStore = new WorktreeReferenceStore(storeFile);
                        var values = step.GetProperty("values").EnumerateArray().Select(v => v.GetString()!).ToArray();
                        var writes = await Task.WhenAll(store.AddMarkdownAsync(root, worktree, values[0]), secondStore.AddMarkdownAsync(root, worktree, values[1]));
                        Assert.All(writes, write => Assert.True(write.Changed));
                        break;
                    case "fail_storage":
                        writeBlocker = File.Open(storeFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                        break;
                    default:
                        throw new InvalidDataException($"Unknown store fixture operation: {op}");
                }
            }
            var expected = scenario.GetProperty("expected");
            Assert.Equal(expected.TryGetProperty("error", out var expError) ? expError.GetString() : null, error);
            if (expected.TryGetProperty("status", out var expStatus)) Assert.Equal(expStatus.GetString(), status);
            foreach (var name in new[] { "A", "B" })
            {
                if (!expected.TryGetProperty(name, out var collection)) continue;
                var folder = Path.Combine(root, name);
                var actual = await store.ReadCollectionAsync(root, folder);
                var expectedValues = collection.EnumerateArray().Select(v => v.GetString()!)
                    .Select(v => v.StartsWith("https://", StringComparison.Ordinal) ? v : Path.GetFullPath(Path.Combine(v.StartsWith("A/", StringComparison.Ordinal) ? root : folder, v)))
                    .Order(StringComparer.Ordinal).ToArray();
                string[] Values(WorktreeReferenceCollection items) => items.MarkdownPaths.Concat(items.Issues.Select(i => i.Url)).Order(StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedValues, Values(actual));
                if (listed is not null && name == "A") Assert.Equal(expectedValues, Values(listed));
            }
            Assert.Empty(Directory.GetFiles(root, "refs.json.*.tmp"));
        }
        finally
        {
            writeBlocker?.Dispose();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Legacy_references_migrate_and_append_without_losing_missing_files_or_other_worktrees()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode migration Ω " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var storeFile = Path.Combine(root, "refs.json");
            var workspace = Path.Combine(root, "workspace");
            var a = Path.Combine(root, "a");
            var b = Path.Combine(root, "b");
            var missing = Path.Combine(root, "missing.md");
            var added = Path.Combine(root, "added.md");
            await File.WriteAllTextAsync(added, "test");
            var legacy = new WorktreeReferenceStore(storeFile);
            await File.WriteAllTextAsync(missing, "old");
            await legacy.SaveMarkdownAsync(workspace, a, missing);
            await legacy.SaveIssueAsync(workspace, a, GitHubIssueReference.Parse("https://github.com/acme/repo/issues/1"));
            File.Delete(missing);
            var store = new WorktreeReferenceStore(storeFile);
            await store.AddMarkdownAsync(workspace, a, added);
            await store.AddMarkdownAsync(workspace, b, added);
            var afterRestart = await new WorktreeReferenceStore(storeFile).ReadCollectionAsync(workspace, a);
            Assert.Contains(missing, afterRestart.MarkdownPaths);
            Assert.Contains(added, afterRestart.MarkdownPaths);
            Assert.Contains(afterRestart.Issues, issue => issue.Number == 1);
            await store.RemoveMarkdownAsync(workspace, a, missing);
            Assert.DoesNotContain(missing, (await store.ReadCollectionAsync(workspace, a)).MarkdownPaths);
            Assert.Contains(added, (await store.ReadCollectionAsync(workspace, b)).MarkdownPaths);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Legacy_assign_and_remove_do_not_hide_or_resurrect_collection_items()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode compatibility " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var first = Path.Combine(root, "first.md");
            var second = Path.Combine(root, "second.md");
            await File.WriteAllTextAsync(first, "a");
            await File.WriteAllTextAsync(second, "b");
            var store = new WorktreeReferenceStore(Path.Combine(root, "refs.json"));
            await store.AddMarkdownAsync(root, root, first);
            Assert.Equal(first, (await store.ReadAsync(root, root)).MarkdownPath);
            await store.SaveMarkdownAsync(root, root, second);
            Assert.Contains(first, (await store.ReadCollectionAsync(root, root)).MarkdownPaths);
            await store.RemoveMarkdownAsync(root, root);
            Assert.DoesNotContain(second, (await store.ReadCollectionAsync(root, root)).MarkdownPaths);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Issue_collection_normalizes_identity_and_removes_only_one_reference()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode issues " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorktreeReferenceStore(Path.Combine(root, "refs.json"));
            await store.AddIssueAsync(root, root, GitHubIssueReference.Parse("https://github.com/acme/repo/issues/1"));
            await store.AddIssueAsync(root, root, GitHubIssueReference.Parse("https://github.com/ACME/REPO/issues/1?x=1"));
            await store.AddIssueAsync(root, root, GitHubIssueReference.Parse("https://github.com/acme/repo/issues/2"));
            Assert.Equal(2, (await store.ReadCollectionAsync(root, root)).Issues.Count);
            await store.RemoveIssueAsync(root, root, GitHubIssueReference.Parse("https://github.com/ACME/REPO/issues/1"));
            Assert.Equal(2, Assert.Single((await store.ReadCollectionAsync(root, root)).Issues).Number);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Corrupt_storage_is_never_overwritten_by_any_mutation()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode corrupt removal " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "refs.json");
            await File.WriteAllTextAsync(path, "not json");
            var store = new WorktreeReferenceStore(path);
            await Assert.ThrowsAnyAsync<Exception>(() => store.RemoveMarkdownAsync(root, root, Path.Combine(root, "missing.md")));
            Assert.Equal("not json", await File.ReadAllTextAsync(path));
            await Assert.ThrowsAnyAsync<Exception>(() => store.RemoveWorktreeAsync(root, root));
            Assert.Equal("not json", await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Corrupt_storage_is_not_overwritten_by_new_collection_mutation()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode corrupt " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "refs.json");
            await File.WriteAllTextAsync(path, "not json");
            var markdown = Path.Combine(root, "a.md");
            await File.WriteAllTextAsync(markdown, "a");
            await Assert.ThrowsAnyAsync<Exception>(() => new WorktreeReferenceStore(path).AddMarkdownAsync(root, root, markdown));
            Assert.Equal("not json", await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Concurrent_adds_and_duplicate_normalization_preserve_both_items()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode concurrency " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var a = Path.Combine(root, "a.md");
            var b = Path.Combine(root, "b.md");
            await File.WriteAllTextAsync(a, "a");
            await File.WriteAllTextAsync(b, "b");
            var path = Path.Combine(root, "refs.json");
            var first = new WorktreeReferenceStore(path);
            var second = new WorktreeReferenceStore(path);
            await Task.WhenAll(first.AddMarkdownAsync(root, root, a), second.AddMarkdownAsync(root, root, b));
            await first.AddMarkdownAsync(root, root, Path.Combine(root, ".", "a.md"));
            var result = await second.ReadCollectionAsync(root, root);
            Assert.Equal(2, result.MarkdownPaths.Count);
            Assert.Contains(a, result.MarkdownPaths);
            Assert.Contains(b, result.MarkdownPaths);
        }
        finally { Directory.Delete(root, true); }
    }
}
