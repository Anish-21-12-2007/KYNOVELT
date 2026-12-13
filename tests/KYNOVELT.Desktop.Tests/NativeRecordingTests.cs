using System.IO;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop.Tests;

public sealed class NativeRecordingTests
{
    [Fact]
    public async Task SyntheticFramesRoundTripThroughRecordingToolsAndWindowsMp4Reader()
    {
        var folder = Directory.CreateTempSubdirectory("KYNOVELT-video-");
        var recorder = new ScreenRecorder { DirectoryPath = folder.FullName };
        try
        {
            using var dpi = new ThreadDpiScope();
            var bounds = DesktopDisplayGeometry.ReadActiveMonitor().Bounds;
            var start = new RecordingTool("test", recorder, true, () => true, _ => false)
            {
                FixtureFrames = _ => new byte[320 * 240 * 4]
            };
            var stop = new RecordingTool("test", recorder, false, () => true, _ => false);
            Assert.Throws<RejectedRequest>(() => start.Validate("""{"width":10}"""));
            Assert.Throws<RejectedRequest>(() => stop.Validate("{}"));
            var context = new ActionExecutionContext(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1), default);
            string args = $$"""{"x":{{bounds.Left}},"y":{{bounds.Top}},"width":320,"height":240}""";
            var began = await start.ExecuteAsync(start.Validate(args), context);
            Assert.True(began.Status == ExecutionStatus.Verified, began.Message);
            Assert.True(recorder.Active);
            await Task.Delay(300);
            var result = await stop.ExecuteAsync(stop.Validate("{}"), context);
            Assert.True(result.Status == ExecutionStatus.Verified, result.Message);
            Assert.False(recorder.Active);
            Assert.True(Assert.Single(folder.GetFiles("KYNOVELT-Rec-*.mp4")).Length > 100);
        }
        finally
        {
            if (recorder.Active) await recorder.StopAsync();
            folder.Delete(true);
        }
    }
}
