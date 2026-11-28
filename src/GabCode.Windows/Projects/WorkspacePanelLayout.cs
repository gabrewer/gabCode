using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GabCode.Windows.Projects;

internal enum PanelEdge { Left, Right, Bottom }

internal sealed class PanelLayout
{
    public PanelEdge Edge { get; set; }
    public PanelEdge LastDock { get; set; }
    public bool IsFloating { get; set; }
    public bool IsPinned { get; set; } = true;
    public double Size { get; set; } = 230;
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; } = 300;
    public double Height { get; set; } = 500;
    internal bool IsValid() => Enum.IsDefined(Edge) && Enum.IsDefined(LastDock) && double.IsFinite(Size) && Size >= 0 && double.IsFinite(Left) && double.IsFinite(Top) && Math.Abs(Left) <= 100000 && Math.Abs(Top) <= 100000 && double.IsFinite(Width) && double.IsFinite(Height) && Width >= 100 && Height >= 100 && Width <= 10000 && Height <= 10000;
}

internal sealed class WorkspacePanelLayout
{
    public PanelLayout Navigation { get; set; } = new() { Edge = PanelEdge.Left, LastDock = PanelEdge.Left };
    public PanelLayout Review { get; set; } = new() { Edge = PanelEdge.Right, LastDock = PanelEdge.Right, Size = 290 };
    // Optional for preference files written before stacked panels were resizable.
    public double LeftStackRatio { get; set; } = 0.5;
    public double RightStackRatio { get; set; } = 0.5;

    internal static WorkspacePanelLayout Default() => new();
    private PanelLayout Panel(string id) => id switch { "navigation" => Navigation, "review" => Review, _ => throw new ArgumentException("Unknown panel ID.", nameof(id)) };
    internal void Move(string id, PanelEdge edge)
    {
        if (!Enum.IsDefined(edge)) throw new ArgumentOutOfRangeException(nameof(edge));
        var panel = Panel(id);
        panel.Edge = panel.LastDock = edge;
        panel.IsFloating = false;
    }
    internal void Float(string id) { var panel = Panel(id); if (!panel.IsFloating) panel.LastDock = panel.Edge; panel.IsFloating = true; }
    internal void SetPinned(string id, bool pinned) => Panel(id).IsPinned = pinned;
    internal void Redock(string id) { var panel = Panel(id); panel.Edge = panel.LastDock; panel.IsFloating = false; }
    internal void Reset()
    {
        var defaults = Default();
        Navigation = defaults.Navigation;
        Review = defaults.Review;
        LeftStackRatio = defaults.LeftStackRatio;
        RightStackRatio = defaults.RightStackRatio;
    }
    internal bool IsValid() => Navigation is not null && Review is not null && Navigation.IsValid() && Review.IsValid() &&
        LeftStackRatio is >= 0 and <= 1 && RightStackRatio is >= 0 and <= 1;
    internal void RecoverFloating(IReadOnlyList<(double Left, double Top, double Width, double Height)> displays)
    {
        ArgumentNullException.ThrowIfNull(displays);
        if (displays.Count == 0 || displays.Any(d => !double.IsFinite(d.Left) || !double.IsFinite(d.Top) || !double.IsFinite(d.Width) || !double.IsFinite(d.Height) || !double.IsFinite(d.Left + d.Width) || !double.IsFinite(d.Top + d.Height) || d.Width < 100 || d.Height < 100)) throw new ArgumentException("Invalid display bounds.", nameof(displays));
        foreach (var panel in new[] { Navigation, Review })
        {
            if (!panel.IsFloating) continue;
            if (displays.Any(d => panel.Left >= d.Left && panel.Top >= d.Top && panel.Left + panel.Width <= d.Left + d.Width && panel.Top + panel.Height <= d.Top + d.Height)) continue;
            // Prefer the display that already contains the most of this float. A completely
            // disconnected/off-screen rectangle falls back to the primary (first) work area.
            var best = displays[0];
            var bestArea = 0d;
            foreach (var d in displays)
            {
                var overlap = Math.Max(0, Math.Min(panel.Left + panel.Width, d.Left + d.Width) - Math.Max(panel.Left, d.Left)) *
                    Math.Max(0, Math.Min(panel.Top + panel.Height, d.Top + d.Height) - Math.Max(panel.Top, d.Top));
                if (overlap > bestArea) { bestArea = overlap; best = d; }
            }
            panel.Width = Math.Min(panel.Width, best.Width);
            panel.Height = Math.Min(panel.Height, best.Height);
            panel.Left = Math.Clamp(panel.Left, best.Left, best.Left + best.Width - panel.Width);
            panel.Top = Math.Clamp(panel.Top, best.Top, best.Top + best.Height - panel.Height);
        }
    }
    internal void RecoverFloating(double left, double top, double width, double height) => RecoverFloating([(left, top, width, height)]);
}

internal sealed class WorkspacePanelLayoutStore
{
    private readonly string root;
    internal WorkspacePanelLayoutStore(string? root = null) => this.root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "gabCode", "panel-layouts");
    private string FilePath(string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Path.IsPathFullyQualified(workspace)) throw new ArgumentException("Workspace path must be absolute.", nameof(workspace));
        var fullPath = Path.GetFullPath(workspace);
        if (!string.Equals(Path.GetExtension(fullPath), ".gabcode-workspace", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Workspace path must name a gabcode descriptor.", nameof(workspace));
        var key = fullPath.ToUpperInvariant();
        return Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }
    internal WorkspacePanelLayout Read(string workspace)
    {
        var file = FilePath(workspace);
        try
        {
            if (new FileInfo(file).Length > 16384) return WorkspacePanelLayout.Default();
            var json = File.ReadAllText(file);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || HasDuplicateFields(document.RootElement) || !document.RootElement.TryGetProperty("Navigation", out var navigation) || !document.RootElement.TryGetProperty("Review", out var review) || !HasRequiredFields(navigation) || !HasRequiredFields(review)) return WorkspacePanelLayout.Default();
            var options = new JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
            var layout = JsonSerializer.Deserialize<WorkspacePanelLayout>(json, options);
            return layout is not null && layout.IsValid() ? layout : WorkspacePanelLayout.Default();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return WorkspacePanelLayout.Default(); }
    }
    private static bool HasDuplicateFields(JsonElement element) => element.ValueKind == JsonValueKind.Object && (element.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() > 1) || element.EnumerateObject().Any(p => HasDuplicateFields(p.Value)));
    private static bool HasRequiredFields(JsonElement panel) => panel.ValueKind == JsonValueKind.Object && new[] { "Edge", "LastDock", "IsFloating", "IsPinned", "Size", "Left", "Top", "Width", "Height" }.All(name => panel.TryGetProperty(name, out _));
    internal void Write(string workspace, WorkspacePanelLayout layout)
    {
        var file = FilePath(workspace);
        if (layout is null || !layout.IsValid()) throw new ArgumentException("Invalid layout.", nameof(layout));
        Directory.CreateDirectory(root);
        var temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        using var mutex = new System.Threading.Mutex(false, @"Local\gabCode.PanelLayout." + Path.GetFileNameWithoutExtension(file));
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (System.Threading.AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("Timed out waiting to save panel layout.");
            File.WriteAllText(temp, JsonSerializer.Serialize(layout));
            File.Move(temp, file, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            finally { if (acquired) mutex.ReleaseMutex(); }
        }
    }
}
