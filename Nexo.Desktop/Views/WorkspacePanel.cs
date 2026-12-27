using System.Windows;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexo.Desktop.Views;

/// <summary>A short-lived editor inside the current page. Its caller resumes after the editor leaves the visual tree.</summary>
internal abstract class WorkspacePanel : UserControl
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pending;
    private bool _accepted;
    private bool _opened;
    private bool _released;

    protected WorkspacePanel(string titleKey)
    {
        TitleKey = titleKey;
        Lifetime = _lifetime.Token;
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
    }

    internal string TitleKey { get; private protected set; }
    protected CancellationToken Lifetime { get; }
    protected event EventHandler? Closed;
    internal Task<bool> ResultTask => _result.Task;

    internal Task<bool> OpenAsync(FrameworkElement source)
    {
        if (_opened) return ResultTask;
        _opened = true;
        if (!source.IsVisible || Window.GetWindow(source) is not MainWindow shell || !shell.TryOpenTool(this, source))
            Finish(false);
        return ResultTask;
    }

    internal void Close() => (Window.GetWindow(this) as MainWindow)?.CloseTool(this);
    protected void Complete() => (Window.GetWindow(this) as MainWindow)?.CloseTool(this, true);

    // Let a cancelled copy, save or transaction finish rollback before releasing its files.
    protected IDisposable TrackOperation()
    {
        ++_pending;
        return new Operation(this);
    }

    private sealed class Operation(WorkspacePanel owner) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (--owner._pending == 0 && owner.Lifetime.IsCancellationRequested) owner.Release();
        }
    }

    internal void Finish(bool accepted)
    {
        if (Lifetime.IsCancellationRequested) return;
        _accepted = accepted;
        _lifetime.Cancel();
        if (_pending == 0) Release();
    }

    private void Release()
    {
        if (_released) return;
        _released = true;
        Closed?.Invoke(this, EventArgs.Empty);
        _lifetime.Dispose();
        _result.TrySetResult(_accepted);
    }
}
