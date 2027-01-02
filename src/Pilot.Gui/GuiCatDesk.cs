using System.Diagnostics;
using System.Runtime.InteropServices;
using Node.Lib.Processes;
using Pilot.Contracts;
using SharpAstro.AppShell;

namespace Pilot.Gui;

/// <summary>
/// The real <see cref="Pilot.Ui.ICatDesk"/>: the cat is running when something holds its InstanceGate channel (the one pilot-buddy claims), asked
/// without claiming it, and it is started from the pilot-buddy beside pilot-gui. It leaves by itself when its settings file says that it is off. One cat per desktop is
/// the cat's own rule: a second start finds the gate held and exits.
/// </summary>
internal sealed partial class GuiCatDesk : Pilot.Ui.ICatDesk
{
    // The cat's program, and the title of its window.
    private const string Cat = "pilot-buddy";

    private static readonly TimeSpan ReadyBudget = TimeSpan.FromSeconds(5);

    // How long a cat is given to follow its file before its window is closed, and how long to be gone. On a busy machine one that is just starting takes seconds to make its window, and hears nothing before that.
    private static readonly TimeSpan FollowBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LeaveBudget = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(200);

    private static string Channel => InstanceGate.ChannelFor("pilot-v2-buddy", string.Empty);

    // Off Windows the answer is null ("cannot tell"): the page says so and offers no Start, rather than a false "Not running".
    // AppShell's IsKnownAbsent is not public in the pinned package (follow-up filed), so this is the same check by hand: Windows publishes the
    // pipe namespace as a filesystem, so the gate's pipe exists exactly while the cat holds it. Elsewhere the gate is a lock file and is not probed here.
    public Task<bool?> IsRunningAsync(CancellationToken cancellationToken) =>
        Task.FromResult<bool?>(OperatingSystem.IsWindows() ? File.Exists(@"\\.\pipe\" + Channel) : null);

    public async Task<string?> StartAsync(CancellationToken cancellationToken)
    {
        var binary = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? Cat + ".exe" : Cat);
        if (!File.Exists(binary))
        {
            return "pilot-buddy is not beside pilot-gui";
        }
        switch (await IsRunningAsync(cancellationToken).ConfigureAwait(false))
        {
            case true:
                return null;
            case null:
                // Nothing was started, so this is no success: the cat's start is probed through its gate's pipe, which only Windows has.
                return "the desktop cat's start is probed on Windows only";
        }
        try
        {
            using var cat = DetachedProcess.Start(binary, [], AppContext.BaseDirectory, new Dictionary<string, string?>());
            StarterNumber.KeepIn(cat.Process);
            // Started is not running: given a moment to take its gate, on a deadline, so the page's next probe has the answer.
            var until = DateTimeOffset.UtcNow + ReadyBudget;
            while (DateTimeOffset.UtcNow < until && !cancellationToken.IsCancellationRequested)
            {
                if (await IsRunningAsync(cancellationToken).ConfigureAwait(false) is not false)
                {
                    return null;
                }
                if (cat.TryGetExitCode(out var exit))
                {
                    return $"pilot-buddy exited with {exit} before it took its place";
                }
                await Task.Delay(Step, cancellationToken).ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ex.Message;
        }
    }

    public async Task<string?> StopAsync(CancellationToken cancellationToken)
    {
        var asked = DateTimeOffset.UtcNow;
        while (await IsRunningAsync(cancellationToken).ConfigureAwait(false) is true)
        {
            var waited = DateTimeOffset.UtcNow - asked;
            if (waited >= LeaveBudget)
            {
                return "it did not leave when asked. It goes when you log out, and does not come back at your next logon";
            }
            if (waited >= FollowBudget)
            {
                // It does not follow its file: it runs on from before an update, when the file had no switch. Any cat goes when its window is closed. Asked again at each look, as the window may only be on its way.
                CloseWindow();
            }
            await Task.Delay(Step, cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    private static void CloseWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        for (var window = FindWindowEx(0, 0, null, Cat); window != 0; window = FindWindowEx(0, window, null, Cat))
        {
            _ = GetWindowThreadProcessId(window, out var owner);
            // Its own only: Explorer's window on a folder of this name has the same title.
            if (IsCat((int)owner))
            {
                _ = PostMessage(window, Close, 0, 0);
            }
        }
    }

    private static bool IsCat(int process)
    {
        try
        {
            using var program = Process.GetProcessById(process);
            return program.ProcessName.Equals(Cat, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Gone meanwhile.
            return false;
        }
    }

    // WM_CLOSE
    private const uint Close = 0x0010;

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint after, string? windowClass, string title);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nuint first, nint second);
}
