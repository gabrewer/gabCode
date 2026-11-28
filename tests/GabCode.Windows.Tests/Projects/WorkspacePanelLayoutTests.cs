using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

public sealed class WorkspacePanelLayoutTests
{
    [Fact]
    public void Shared_fixture_inventory_is_explicit_and_unknown_ids_fail()
    {
        var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "fixtures", "dockable-panels", "cases.json"));
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        string[] expected = ["move-navigation-right", "move-review-left", "dock-bottom", "cancel-drag", "float-and-redock", "float-close-redocks", "owner-close-persists-floating", "side-edge-sharing", "bottom-edge-sharing", "independent-collapse-reveal", "keyboard-reveal-focus-dismiss", "pin-revealed-panel", "resize", "two-windows-last-close", "unavailable-monitor", "invalid-preferences", "reset-layout", "narrow-window", "review-refresh-in-flight"];
        var actual = document.RootElement.GetProperty("cases").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray();
        Assert.Equal(expected.OrderBy(x => x), actual.OrderBy(x => x));
        // Model-only projections: event sequencing, focus, review/terminal continuity, geometry,
        // and native window lifetimes require WIN-3/WIN-4 evidence and are not proven here.
        foreach (var id in actual)
        {
            var layout = WorkspacePanelLayout.Default();
            switch (id)
            {
                case "move-navigation-right": layout.Move("navigation", PanelEdge.Right); Assert.Equal(PanelEdge.Right, layout.Navigation.Edge); break;
                case "move-review-left": layout.Move("review", PanelEdge.Left); Assert.Equal(PanelEdge.Left, layout.Review.Edge); break;
                case "dock-bottom": layout.Move("review", PanelEdge.Bottom); Assert.Equal(PanelEdge.Bottom, layout.Review.Edge); break;
                case "cancel-drag": Assert.Equal(PanelEdge.Left, layout.Navigation.Edge); break;
                case "float-and-redock": layout.Float("review"); Assert.True(layout.Review.IsFloating); layout.Move("review", PanelEdge.Left); Assert.False(layout.Review.IsFloating); break;
                case "float-close-redocks": layout.Float("review"); layout.Redock("review"); Assert.Equal(PanelEdge.Right, layout.Review.Edge); break;
                case "owner-close-persists-floating": layout.Float("review"); Assert.True(layout.Review.IsFloating); break;
                case "side-edge-sharing": layout.Move("review", PanelEdge.Left); Assert.Equal(layout.Navigation.Edge, layout.Review.Edge); break;
                case "bottom-edge-sharing": layout.Move("navigation", PanelEdge.Bottom); layout.Move("review", PanelEdge.Bottom); Assert.Equal(layout.Navigation.Edge, layout.Review.Edge); break;
                case "independent-collapse-reveal": layout.SetPinned("navigation", false); layout.SetPinned("review", false); layout.SetPinned("navigation", true); Assert.False(layout.Review.IsPinned); break;
                case "keyboard-reveal-focus-dismiss": layout.SetPinned("navigation", false); Assert.False(layout.Navigation.IsPinned); break;
                case "pin-revealed-panel": layout.SetPinned("review", false); layout.SetPinned("review", true); Assert.True(layout.Review.IsPinned); break;
                case "resize": layout.Navigation.Size = 330; Assert.Equal(330, layout.Navigation.Size); break;
                case "two-windows-last-close": Assert.NotSame(layout.Navigation, WorkspacePanelLayout.Default().Navigation); break;
                case "unavailable-monitor": layout.Float("review"); layout.Review.Left = 90000; layout.RecoverFloating(0, 0, 1920, 1080); Assert.InRange(layout.Review.Left, 0, 1620); break;
                case "invalid-preferences": Assert.True(layout.IsValid()); break;
                case "reset-layout": layout.Float("navigation"); layout.Reset(); Assert.False(layout.Navigation.IsFloating); break;
                case "narrow-window": layout.RecoverFloating(0, 0, 1050, 640); Assert.True(layout.IsValid()); break;
                case "review-refresh-in-flight": Assert.True(layout.IsValid()); break;
                default: throw new InvalidOperationException($"Unhandled fixture {id}");
            }
        }
    }

    [Fact]
    public void Saved_layout_rejects_unknown_workspace_descriptor_and_root_path()
    {
        var store = new WorkspacePanelLayoutStore(Path.GetTempPath());
        Assert.Throws<ArgumentException>(() => store.Read(Path.GetPathRoot(Path.GetTempPath())!));
        Assert.Throws<ArgumentException>(() => store.Read(Path.Combine(Path.GetTempPath(), "not-a-workspace.txt")));
    }

    [Fact]
    public void Floating_twice_does_not_lose_last_dock_and_pin_is_independent()
    {
        var layout = WorkspacePanelLayout.Default();
        layout.Move("navigation", PanelEdge.Right);
        layout.Float("navigation");
        layout.Float("navigation");
        layout.SetPinned("review", false);
        Assert.True(layout.Navigation.IsPinned);
        Assert.False(layout.Review.IsPinned);
        layout.Redock("navigation");
        Assert.Equal(PanelEdge.Right, layout.Navigation.Edge);
    }

    [Fact]
    public void Dock_float_and_redock_preserve_last_dock_and_other_panel()
    {
        var layout = WorkspacePanelLayout.Default();
        layout.Move("review", PanelEdge.Bottom);
        layout.Float("review");
        Assert.True(layout.Review.IsFloating);
        Assert.Equal(PanelEdge.Bottom, layout.Review.LastDock);
        Assert.Equal(PanelEdge.Left, layout.Navigation.Edge);
        layout.Redock("review");
        Assert.False(layout.Review.IsFloating);
        Assert.Equal(PanelEdge.Bottom, layout.Review.Edge);
        Assert.Throws<ArgumentException>(() => layout.Float("unknown"));
    }

    [Fact]
    public void Defaults_are_independent_and_reset_restores_both_panels()
    {
        var layout = WorkspacePanelLayout.Default();
        Assert.Equal(PanelEdge.Left, layout.Navigation.Edge);
        Assert.Equal(PanelEdge.Right, layout.Review.Edge);
        Assert.True(layout.Navigation.IsPinned);
        Assert.True(layout.Review.IsPinned);
        layout.Navigation.Edge = PanelEdge.Bottom;
        layout.Review.IsPinned = false;
        layout.Reset();
        Assert.Equal(PanelEdge.Left, layout.Navigation.Edge);
        Assert.Equal(PanelEdge.Right, layout.Review.Edge);
        Assert.True(layout.Review.IsPinned);
    }

    [Fact]
    public void Store_is_per_workspace_and_last_write_wins()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabcode layout Ω", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var workspace = Path.Combine(root, "a.gabcode-workspace");
            var other = Path.Combine(root, "b.gabcode-workspace");
            var first = WorkspacePanelLayout.Default();
            var second = WorkspacePanelLayout.Default();
            first.Navigation.Edge = PanelEdge.Right;
            second.Review.Edge = PanelEdge.Left;
            store.Write(workspace, first);
            store.Write(workspace, second);
            Assert.Equal(PanelEdge.Left, store.Read(workspace).Review.Edge);
            Assert.Equal(PanelEdge.Right, store.Read(other).Review.Edge);
            Assert.False(File.Exists(workspace));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void File_key_matching_is_case_insensitive_on_windows()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var path = Path.Combine(root, "test.gabcode-workspace");
            var layout = WorkspacePanelLayout.Default();
            layout.Move("review", PanelEdge.Bottom);
            store.Write(path, layout);
            Assert.Equal(PanelEdge.Bottom, store.Read(path.ToUpperInvariant()).Review.Edge);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Duplicate_panel_fields_are_rejected()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var path = Path.Combine(root, "test.gabcode-workspace");
            var layout = WorkspacePanelLayout.Default();
            layout.Navigation.Edge = PanelEdge.Bottom;
            store.Write(path, layout);
            var file = Assert.Single(Directory.GetFiles(root, "*.json"));
            var json = File.ReadAllText(file).Replace("\"Edge\":2", "\"Edge\":0,\"Edge\":2");
            File.WriteAllText(file, json);
            Assert.Equal(PanelEdge.Left, store.Read(path).Navigation.Edge);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Malformed_and_unknown_fields_never_override_known_panels()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var workspace = Path.Combine(root, "workspace.gabcode-workspace");
            store.Write(workspace, WorkspacePanelLayout.Default());
            var path = Assert.Single(Directory.GetFiles(root, "*.json"));
            File.WriteAllText(path, "{\"Navigation\":{\"Edge\":99},\"Review\":{\"Edge\":1},\"intruder\":{}}");
            var recovered = store.Read(workspace);
            Assert.Equal(PanelEdge.Left, recovered.Navigation.Edge);
            Assert.Equal(PanelEdge.Right, recovered.Review.Edge);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Partial_preferences_are_rejected_instead_of_silently_defaulting_fields()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var path = Path.Combine(root, "test.gabcode-workspace");
            store.Write(path, WorkspacePanelLayout.Default());
            File.WriteAllText(Assert.Single(Directory.GetFiles(root, "*.json")), "{\"Navigation\":{\"Edge\":2}}");
            Assert.Equal(PanelEdge.Left, store.Read(path).Navigation.Edge);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void File_write_to_a_foreign_workspace_path_does_not_modify_existing_descriptor()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "workspace.gabcode-workspace");
            File.WriteAllText(path, "original descriptor");
            var store = new WorkspacePanelLayoutStore(Path.Combine(root, "preferences"));
            store.Write(path, WorkspacePanelLayout.Default());
            Assert.Equal("original descriptor", File.ReadAllText(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Two_live_layouts_are_independent_even_when_read_from_the_same_workspace()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var path = Path.Combine(root, "test.gabcode-workspace");
            store.Write(path, WorkspacePanelLayout.Default());
            var windowA = store.Read(path);
            var windowB = store.Read(path);
            windowA.Navigation.Edge = PanelEdge.Bottom;
            Assert.Equal(PanelEdge.Left, windowB.Navigation.Edge);
            windowB.Review.IsFloating = true;
            store.Write(path, windowA);
            store.Write(path, windowB);
            var restored = store.Read(path);
            Assert.Equal(PanelEdge.Left, restored.Navigation.Edge);
            Assert.True(restored.Review.IsFloating);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Writes_from_multiple_windows_never_tear_the_layout_file()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "workspace.gabcode-workspace");
            var a = new WorkspacePanelLayoutStore(root);
            var b = new WorkspacePanelLayoutStore(root);
            var left = WorkspacePanelLayout.Default();
            var right = WorkspacePanelLayout.Default();
            right.Move("navigation", PanelEdge.Bottom);
            System.Threading.Tasks.Parallel.For(0, 50, i => { if (i % 2 == 0) a.Write(path, left); else b.Write(path, right); });
            var restored = a.Read(path);
            Assert.Contains(restored.Navigation.Edge, new[] { PanelEdge.Left, PanelEdge.Bottom });
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Recover_floating_rejects_display_bounds_with_overflow()
    {
        var layout = WorkspacePanelLayout.Default();
        layout.Review.IsFloating = true;
        Assert.Throws<ArgumentException>(() => layout.RecoverFloating([(double.MaxValue, 0d, double.MaxValue, 1080d)]));
    }

    [Fact]
    public void Partly_clipped_float_stays_on_the_display_it_intersects()
    {
        var layout = WorkspacePanelLayout.Default();
        layout.Float("review");
        layout.Review.Left = 3800;
        layout.Review.Top = 30;
        layout.RecoverFloating([(0d, 0d, 1920d, 1080d), (1920d, 0d, 1920d, 1080d)]);
        Assert.Equal(3540, layout.Review.Left);
    }

    [Fact]
    public void Recover_floating_keeps_valid_second_monitor_position()
    {
        var layout = WorkspacePanelLayout.Default();
        layout.Review.IsFloating = true;
        layout.Review.Left = 2200;
        layout.Review.Top = 100;
        layout.RecoverFloating([(0d, 0d, 1920d, 1080d), (1920d, 0d, 1920d, 1080d)]);
        Assert.Equal(2200, layout.Review.Left);
        Assert.Equal(100, layout.Review.Top);
    }

    [Fact]
    public void Saved_offscreen_float_recovers_to_visible_work_area()
    {
        var layout = WorkspacePanelLayout.Default();
        layout.Review.IsFloating = true;
        layout.Review.Left = 90000;
        layout.Review.Top = 90000;
        layout.RecoverFloating(0, 0, 1920, 1080);
        Assert.InRange(layout.Review.Left, 0, 1620);
        Assert.InRange(layout.Review.Top, 0, 580);
    }

    [Fact]
    public void Corrupt_preferences_recover_and_workspace_path_requires_absolute_identity()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var workspace = Path.Combine(root, "workspace.gabcode-workspace");
            store.Write(workspace, WorkspacePanelLayout.Default());
            var path = Assert.Single(Directory.GetFiles(root, "*.json"));
            File.WriteAllText(path, "{bad");
            Assert.Equal(PanelEdge.Left, store.Read(workspace).Navigation.Edge);
            Assert.Throws<ArgumentException>(() => store.Read("relative.gabcode-workspace"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Stacked_split_round_trips_and_old_preferences_default_to_half()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var path = Path.Combine(root, "layout.gabcode-workspace");
            var layout = WorkspacePanelLayout.Default();
            layout.LeftStackRatio = 0.3;
            layout.RightStackRatio = 0.7;
            store.Write(path, layout);
            var file = Assert.Single(Directory.GetFiles(root, "*.json"));
            var saved = File.ReadAllText(file);
            Assert.Equal(0.3, store.Read(path).LeftStackRatio, 3);
            Assert.Equal(0.7, store.Read(path).RightStackRatio, 3);
            using var doc = JsonDocument.Parse(saved);
            var old = JsonSerializer.Serialize(new { Navigation = doc.RootElement.GetProperty("Navigation"), Review = doc.RootElement.GetProperty("Review") });
            File.WriteAllText(file, old);
            Assert.Equal(0.5, store.Read(path).LeftStackRatio, 3);
            Assert.Equal(0.5, store.Read(path).RightStackRatio, 3);
            layout.LeftStackRatio = double.NaN;
            Assert.Throws<ArgumentException>(() => store.Write(path, layout));
            layout.LeftStackRatio = 1.1;
            Assert.Throws<ArgumentException>(() => store.Write(path, layout));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Preferences_round_trip_zero_and_large_docked_widths()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var path = Path.Combine(root, "layout.gabcode-workspace");
            var layout = WorkspacePanelLayout.Default();
            layout.Navigation.Size = 0;
            layout.Review.Size = 6000;
            store.Write(path, layout);
            var restored = store.Read(path);
            Assert.Equal(0, restored.Navigation.Size);
            Assert.Equal(6000, restored.Review.Size);
            restored.Review.Size = -1;
            Assert.Throws<ArgumentException>(() => store.Write(path, restored));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Invalid_size_is_rejected_and_defaults_remain_available()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new WorkspacePanelLayoutStore(root);
            var workspace = Path.Combine(root, "a.gabcode-workspace");
            var layout = WorkspacePanelLayout.Default();
            layout.Navigation.Size = double.NaN;
            Assert.Throws<ArgumentException>(() => store.Write(workspace, layout));
            Assert.Equal(PanelEdge.Left, store.Read(workspace).Navigation.Edge);
        }
        finally { Directory.Delete(root, true); }
    }
}
