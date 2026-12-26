using System.Windows;
using System.Windows.Automation;
using Microsoft.Terminal.Wpf;
using GabCode.Windows.Terminal.Conpty;
using GabCode.Windows.Terminal.Profiles;
using GabCode.Windows.Terminal.Settings;

namespace GabCode.Windows.Terminal.Hosting;

internal sealed class TerminalHostedSession : IAsyncDisposable
{
    private readonly ConptyTerminalConnection connection;
    private readonly ITerminalMultilinePasteConfirmationService pasteConfirmation = new TerminalMultilinePasteConfirmationService();
    private readonly TerminalSafePasteController safePaste;
    private readonly TerminalHyperlinkActivationService hyperlinkActivation;
    private TerminalNativePasteInterceptor? nativePasteInterceptor;
    private Task? startTask;
    private Task? closeTask;
    private bool controlConnected;
    private readonly TerminalFontSelection fontSelection;

    internal TerminalHostedSession(
        TerminalSessionKind kind,
        string workingDirectory,
        TerminalProfileResolution profile,
        TerminalFontSelection? fontSelection = null,
        string? workspacePath = null)
    {
        Kind = kind;
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.fontSelection = fontSelection ?? TerminalFontSelection.Default;
        Control = new TerminalControl
        {
            AutoResize = true,
            Focusable = true,
        };
        AutomationProperties.SetName(Control, $"{kind.GetDisplayName()} content");
        connection = new ConptyTerminalConnection(new TerminalProcessOptions(
            profile.ExecutablePath,
            profile.Arguments,
            workingDirectory,
            TimeSpan.FromSeconds(2),
            profile.EnvironmentOverrides,
            workspacePath));
        connection.StateChanged += Connection_StateChanged;
        safePaste = new TerminalSafePasteController(pasteConfirmation);
        hyperlinkActivation = new TerminalHyperlinkActivationService(workingDirectory);
        Control.HyperlinkActivated += Control_HyperlinkActivated;
    }

    internal event EventHandler<TerminalSessionState>? StateChanged;

    internal TerminalSessionKind Kind { get; }

    internal TerminalProfileResolution Profile { get; }

    internal TerminalControl Control { get; }

    internal ConptyTerminalConnection Connection => connection;

    internal TerminalSessionState State => connection.State;

    internal int? ProcessId => connection.ProcessId;

    internal Exception? Failure => connection.Failure;

    internal TerminalFontSelection? AppliedFontSelection { get; private set; }

    internal bool IsActive => State is TerminalSessionState.Starting or TerminalSessionState.Running or TerminalSessionState.Closing;

    internal Task StartAsync() => startTask ??= StartCoreAsync();

    internal Task CloseAsync() => closeTask ??= CloseCoreAsync();

    internal ValueTask WriteInputAsync(string data, CancellationToken cancellationToken = default) =>
        connection.WriteInputAsync(data, cancellationToken);

    internal Task<int> WaitForExitAsync() => connection.WaitForExitAsync();

    internal Task ResizeAsync(uint rows, uint columns, CancellationToken cancellationToken = default) =>
        Control.ResizeAsync(rows, columns, cancellationToken);

    internal void ApplyFont(TerminalFontSelection selection)
    {
        Control.SetTheme(TerminalThemeFactory.CreateDefault(), selection.FaceId!, checked((short)Math.Round(selection.PointSize)));
        AppliedFontSelection = selection;
    }

    internal void RefreshLayout()
    {
        Control.UpdateLayout();
        Control.AutoResize = false;
        Control.AutoResize = true;
    }

    internal string GetSelectedText() => Control.GetSelectedText();

    internal bool HasNativeFocus => nativePasteInterceptor is { TerminalWindow: not 0 } interceptor && NativeFocusHandle() == interceptor.TerminalWindow;

    internal bool Focus()
    {
        var terminalWindow = nativePasteInterceptor?.TerminalWindow ?? IntPtr.Zero;
        if (terminalWindow == IntPtr.Zero || Window.GetWindow(Control) is not { IsActive: true } owner ||
            System.Windows.PresentationSource.FromVisual(owner) is not System.Windows.Interop.HwndSource source ||
            NativeForegroundWindow() != source.Handle) return false;
        _ = Control.Focus();
        if (HasNativeFocus) return true;
        _ = NativeSetFocus(terminalWindow);
        return HasNativeFocus;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetFocus")]
    private static extern IntPtr NativeFocusHandle();

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetFocus")]
    private static extern IntPtr NativeSetFocus(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr NativeForegroundWindow();

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
    }

    private async Task StartCoreAsync()
    {
        await WaitUntilLoadedAsync(Control);
        ApplyFont(fontSelection);
        QueueMeasuredGeometryForInitialConnection();
        Control.Connection = connection;
        controlConnected = true;
        nativePasteInterceptor = new TerminalNativePasteInterceptor(
            Control,
            PasteClipboardSnapshot,
            ShowClipboardReadFailure,
            Control.GetSelectedText);
        nativePasteInterceptor.Attach();
        await connection.StartAsync();
    }

    private async Task CloseCoreAsync()
    {
        nativePasteInterceptor?.Dispose();
        nativePasteInterceptor = null;
        if (controlConnected)
        {
            Control.Connection = null!;
            controlConnected = false;
        }
        Control.HyperlinkActivated -= Control_HyperlinkActivated;

        await connection.CloseAsync();
        connection.StateChanged -= Connection_StateChanged;
    }

    private void QueueMeasuredGeometryForInitialConnection()
    {
        if (Control.Rows <= 0 || Control.Columns <= 0)
        {
            return;
        }

        connection.Resize(checked((uint)Control.Rows), checked((uint)Control.Columns));
    }

    private void PasteClipboardSnapshot(string clipboardSnapshot)
    {
        var owner = Window.GetWindow(Control);
        if (connection.State != TerminalSessionState.Running)
        {
            pasteConfirmation.ShowTerminalUnavailable(owner);
            return;
        }

        try
        {
            safePaste.Paste(owner, clipboardSnapshot, connection.WriteInput);
        }
        catch (InvalidOperationException)
        {
            pasteConfirmation.ShowTerminalUnavailable(owner);
        }
    }

    private void ShowClipboardReadFailure() => pasteConfirmation.ShowClipboardReadFailure(Window.GetWindow(Control));

    private void Control_HyperlinkActivated(object? sender, string target) =>
        hyperlinkActivation.TryActivate(target);

    private void Connection_StateChanged(object? sender, TerminalSessionState state) =>
        StateChanged?.Invoke(this, state);

    private static Task WaitUntilLoadedAsync(FrameworkElement element)
    {
        if (element.IsLoaded)
        {
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler? loaded = null;
        loaded = (_, _) =>
        {
            element.Loaded -= loaded;
            completion.TrySetResult();
        };
        element.Loaded += loaded;
        return completion.Task;
    }
}
