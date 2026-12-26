namespace GabCode.Windows.Mcp;

internal static class WindowsStartup
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is [WorktreeMcpServer.Mode]) return WorktreeMcpServer.Run();
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
