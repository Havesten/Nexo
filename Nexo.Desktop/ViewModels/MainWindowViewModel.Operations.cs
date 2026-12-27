using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowOperationDetails))]
    private string _operationContext = "";
    [ObservableProperty] private string _operationSpeed = "";
    public bool ShowOperationDetails => !IsLaunchPromptOpen && OperationContext.Length > 0;

    private static string LaunchContext(string name, GameAccount account)
    {
        var method = UiText.Get("微软正版");
        return $"{name}（{method} {account.Username}）";
    }

    internal static double LaunchPercent(double previous, OperationProgress progress, bool java = false)
    {
        // Java may be requested after the first launch preflight. It has its own
        // full 0-100 progress, but remains part of preparation for this launch.
        var target = java ? 15 + 12 * (progress.Ratio ?? 0)
            : progress.Ratio is { } ratio ? ratio * 100
            : progress.Stage switch
            {
                nameof(GameProcessState.Preparing) => 15,
                nameof(GameProcessState.CheckingFiles) => 30,
                nameof(GameProcessState.Downloading) => 78,
                nameof(GameProcessState.Starting) => 92,
                _ => previous
            };
        return Math.Max(previous, Math.Clamp(target, 2, 99));
    }

    internal sealed class GameOperationProgress : Progress<OperationProgress>, ITransferProgress, IDisposable
    {
        private readonly MainWindowViewModel _owner;
        private readonly CancellationTokenSource _request;
        private readonly DispatcherTimer _timer;
        private long _lastSample = Environment.TickCount64;
        private long _received;

        internal GameOperationProgress(MainWindowViewModel owner, CancellationTokenSource request, string context,
            Action<OperationProgress> report) : base(p =>
            {
                if (ReferenceEquals(owner._operationCts, request) && !request.IsCancellationRequested && !owner.IsLaunchPromptOpen)
                    report(p);
            })
        {
            _owner = owner;
            _request = request;
            owner.OperationContext = context;
            owner.OperationSpeed = "";
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
            _timer.Tick += Sample;
            _timer.Start();
        }

        internal ITransferProgress JavaPreparation() => new JavaPhase(this);

        private sealed class JavaPhase(ITransferProgress parent) : ITransferProgress
        {
            public void Received(long count) => parent.Received(count);

            public void Report(OperationProgress value) =>
                parent.Report(value with { Completed = (long)Math.Round(LaunchPercent(0, value, java: true) * 1000), Total = 100000 });
        }

        public void Received(long count)
        {
            if (count > 0) Interlocked.Add(ref _received, count);
        }

        private void Sample(object? sender, EventArgs e)
        {
            if (!ReferenceEquals(_owner._operationCts, _request) || _request.IsCancellationRequested)
            {
                Dispose();
                return;
            }
            var now = Environment.TickCount64;
            var bytes = Interlocked.Exchange(ref _received, 0);
            var rate = bytes * 1000d / Math.Max(1L, now - _lastSample);
            _lastSample = now;
            _owner.OperationSpeed = rate switch
            {
                >= 1048576 => $"{rate / 1048576d:0.0} MB/s",
                >= 1024 => $"{rate / 1024d:0.0} KB/s",
                > 0 => $"{rate:0} B/s",
                _ => ""
            };
        }

        public void Dispose()
        {
            _timer.Stop();
            _timer.Tick -= Sample;
            if (ReferenceEquals(_owner._operationCts, _request))
                _owner.OperationContext = _owner.OperationSpeed = "";
        }
    }
}
