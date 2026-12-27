using Nexo.Core.Contracts.Instances;
using Nexo.Desktop.ViewModels;
using Xunit;

namespace Nexo.Tests;

public sealed class GameLogBufferTests
{
    [Theory]
    [InlineData(-1, 50)]
    [InlineData(0, 50)]
    [InlineData(5, 100)]
    [InlineData(6, 150)]
    [InlineData(13, 500)]
    [InlineData(14, 600)]
    [InlineData(28, 2000)]
    [InlineData(29, int.MaxValue)]
    public void SliderMatchesGameLogLineCounts(int tick, int expected) =>
        Assert.Equal(expected, GameLogBuffer.Limit(tick));

    [Fact]
    public void UnlimitedHistoryCanBeReducedWithoutKeepingOldFilterEntries()
    {
        var log = new GameLogBuffer(new GameLogSession(Guid.NewGuid(), Guid.NewGuid(), "Test", 1, DateTimeOffset.UtcNow, false));
        for (var index = 0; index < 10000; ++index)
            log.Append((index % 5) switch
            {
                0 => "INFO " + index, 1 => "WARN " + index, 2 => "DEBUG " + index,
                3 => "FATAL " + index, _ => "ERROR " + index
            });
        log.Trim(GameLogBuffer.Limit(29));
        Assert.Equal(10000, log.View("all").Count);
        log.Trim(GameLogBuffer.Limit(0));
        Assert.Equal(50, log.View("all").Count);
        Assert.Equal(30, log.View("warn").Count);
        Assert.Equal(20, log.View("error").Count);
        Assert.Equal("WARN 9951", log.View("warn")[0]);
        Assert.Equal("ERROR 9999", log.View("error")[^1]);
        Assert.Equal("FATAL 10   ERROR 10   WARN 10   INFO 10   DEBUG 10", log.Counters);
        log.Trim(0);
        Assert.Empty(log.View("all"));
        Assert.Empty(log.View("warn"));
        Assert.Empty(log.View("error"));
    }
}
