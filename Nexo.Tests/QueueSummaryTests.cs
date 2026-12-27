using Xunit;
using Nexo.Core.Contracts.Downloads;
using Nexo.Desktop.ViewModels;

namespace Nexo.Tests;

public sealed class QueueSummaryTests
{
    private static DownloadTaskRow Row(long done, long? size, bool failed = false, bool stage = false) =>
        new(new DownloadTaskProgress(Guid.NewGuid(), "file", "", done, size, 0, false, failed)
            { IsStageProgress = stage });

    [Fact]
    public void QueueBytesExcludeFailedAndNeverMixInstallerStepsWithFileSize()
    {
        var small = Row(1, 1);
        var large = Row(10, 999);
        var failed = Row(0, 555, true);
        var summary = MainWindowViewModel.Overall([small, large, failed]);
        Assert.Equal(1.1, summary.Percent, 6);
        Assert.Equal(0, MainWindowViewModel.Overall([failed]).Percent);
        Assert.Equal(0, MainWindowViewModel.Overall([]).Percent);
        Assert.Equal("—", MainWindowViewModel.Overall([small, Row(0, null)]).Label);
        Assert.Equal("—", MainWindowViewModel.Overall([small, Row(50, 100, stage: true)]).Label);
        Assert.Equal(50, MainWindowViewModel.Overall([Row(50, 100, stage: true)]).Percent);
    }
}
