using DIR.Lib;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Captures of the Chat page with Stop (#1848): a running turn with Stop, stopping, and stopped by you, with a long doing line and long queued
/// lines, day and night, narrow and wide, written to PILOT_JOB_ARTIFACTS for the PR.
/// </summary>
public sealed class ChatStopCaptureTests
{
    private const string Long = "pilot run -- dotnet test Pilot.Gui.Tests -c Release --no-build --filter FullyQualifiedName~ChatStopTests --logger console;verbosity=normal --blame-hang-timeout 5m";

    private static string ArtifactDir()
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } given ? given : System.IO.Path.Combine(AppContext.BaseDirectory, "captures");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData("running", false, 560, 800)]
    [InlineData("running", false, 1500, 900)]
    [InlineData("running", true, 560, 800)]
    [InlineData("running", true, 1500, 900)]
    [InlineData("pressed", false, 560, 800)]
    [InlineData("pressed", false, 1500, 900)]
    [InlineData("pressed", true, 560, 800)]
    [InlineData("pressed", true, 1500, 900)]
    [InlineData("stopping", false, 560, 800)]
    [InlineData("stopping", false, 1500, 900)]
    [InlineData("stopping", true, 560, 800)]
    [InlineData("stopping", true, 1500, 900)]
    [InlineData("stopped", false, 560, 800)]
    [InlineData("stopped", false, 1500, 900)]
    [InlineData("stopped", true, 560, 800)]
    [InlineData("stopped", true, 1500, 900)]
    public async Task TheChatShowsStopStoppingAndStopped(string state, bool night, int width, int height)
    {
        var page = ChatStopTests.Page(working: state != "stopped", stopping: state == "stopping",
            stopped: state == "stopped" ? new ChatStopped { By = "gui", At = Live.At } : null);
        page = page with
        {
            Doing = state == "stopped" ? null : Long,
            Queued = state == "stopped" ? null : [$"first waiting line: {Long}", $"second waiting line: {Long} {Long}"],
            QueuedIds = state == "stopped" ? null : ["s1", "s2"],
            QueuedBehind = state == "stopped" ? null : ["queued behind running pilot run", "queued behind the message before it"],
        };
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        // "pressed": the click is with the node (never answered) while the page still says Working.
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = await ChatStopTests.OpenAsync(renderer, page, state == "pressed" ? () => pending.Task : () => Task.FromResult<string?>(null), night);
        if (state == "pressed")
        {
            chat.Track = (work, _) => work();
            chat.HandleStop(new InputEvent.KeyDown(InputKey.Escape, InputModifier.None));
        }
        chat.Render(new RectF32(0, 0, width, height));
        File.WriteAllBytes(System.IO.Path.Combine(ArtifactDir(), $"chat-stop-{state}-{(night ? "night" : "day")}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        pending.TrySetResult(null);
    }
}
