using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Xunit;

[assembly: AssemblyFixture(typeof(Pilot.Node.Tests.NodeWarmup))]

namespace Pilot.Node.Tests;

/// <summary>
/// Pays the test process's one cold start of a node (JIT, type loads and first page-ins of ASP.NET Core and Pilot.Node) before any
/// test runs, so no test's <see cref="TestTimeLimitAttribute"/> window holds it (pilot #2010).
/// <para>
/// #2010: CI run 50454727779, attempt 1, windows-latest. The first 25 s of the test process were slow (the first 100 tests took 47 s
/// against 6 to 11 s in 17 other windows runs); the process's first <c>NodeApp.Build</c> took 13.0 s against under 1 s, with no pool
/// lag or GC, so the test that happened to build a node first, MergeFixtureCardTests, crossed the 15 s limit. The cost is the process's,
/// not the test's, so it is paid here once, outside every test, and printed as one <c>node warm-up:</c> line on stderr.
/// </para>
/// <para>
/// Order: xunit.v3 builds an assembly fixture once, before the first test of the assembly that is about to run, and not at the first
/// test that asks for it. So it has finished before any test's own window opens, whichever class that test is in (NodeWarmupTests
/// gets it as a constructor argument and so also sees its result). A test proves the order for its own window (NodeWarmupTests).
/// The warm-up starts no real process: one harness node, whose fakes answer everything, one command over its socket, one PR look.
/// </para>
/// A failure is written to stderr and swallowed: the tests then run as before and pay the cold start themselves.
/// </summary>
public sealed class NodeWarmup : IAsyncLifetime
{
    /// <summary>The line the warm-up wrote, set when it finished (also after a failure, then with the failure's text); null before.</summary>
    public string? Result { get; private set; }

    /// <summary>True when the warm-up ran through without throwing.</summary>
    public bool Succeeded { get; private set; }

    public async ValueTask InitializeAsync()
    {
        var phases = new List<(string Name, TimeSpan Took)>();
        var start = ProcessStall.Shared.Take();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = cts.Token;
            var phase = Stopwatch.StartNew();
            void Mark(string name)
            {
                phases.Add((name, phase.Elapsed));
                phase.Restart();
            }

            var node = await NodeHarness.StartAsync(ct);
            Mark("start");
            try
            {
                var set = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Who = "gui", Args = ["no-auto-merge-repos", "tianwen"] }, ct);
                Mark("command");
                if (!(set.Success && set.Response is { Ok: true }))
                {
                    // A refused command would leave the command path cold; say so as a failure instead of a quiet success.
                    throw new InvalidOperationException($"the warm-up command was refused: {set.Response?.Error ?? set.Error}");
                }

                await node.App.Services.GetRequiredService<PrChecks>().LookAsync(ct);
                Mark("PR look");
            }
            finally
            {
                await node.DisposeAsync();
                Mark("stop");
            }

            Succeeded = true;
            Result = Line(phases, Readings(start, ProcessStall.Shared.Take()));
            System.Console.Error.WriteLine(Result);
        }
        catch (Exception ex)
        {
            Result = $"node warm-up: failed ({ex.GetType().Name}: {ex.Message}); the tests pay the cold start themselves";
            try
            {
                System.Console.Error.WriteLine(Result);
                System.Console.Error.WriteLine(ex.ToString());
            }
            catch (IOException)
            {
                // stderr gone: nothing left to tell.
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>A warm-up longer than this is itself a finding: it says so on its line, so a slow runner shows in the log and not only in a test's window.</summary>
    public static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(10);

    /// <summary>The process's work between two readings, as leg 1's slow-test message gives it.</summary>
    internal static WarmupReadings Readings(StallSample start, StallSample end) => new(
        end.At - start.At,
        ProcessStall.Positive(end.Cpu - start.Cpu),
        Math.Max(0, end.JitMethods - start.JitMethods),
        ProcessStall.Positive(end.JitTime - start.JitTime),
        Math.Max(0, end.Assemblies - start.Assemblies));

    /// <summary>The one stderr line, e.g. <c>node warm-up: 4.1 s (start 3.2 s, command 0.5 s, ...); process CPU 3.9 s (0.95 cores), JIT 9,100 methods in 2.5 s, 88 assemblies loaded</c>. Pure.</summary>
    internal static string Line(IReadOnlyList<(string Name, TimeSpan Took)> phases, WarmupReadings r)
    {
        var inv = CultureInfo.InvariantCulture;
        var parts = string.Join(", ", phases.Select(p => $"{p.Name} {p.Took.TotalSeconds.ToString("F1", inv)} s"));
        var cores = r.Window > TimeSpan.Zero ? r.Cpu.TotalSeconds / r.Window.TotalSeconds : 0;
        var slow = r.Window > SlowAfter ? $" SLOW (over {SlowAfter.TotalSeconds.ToString("F0", inv)} s, the runner or the node start is slower than usual)" : "";
        return $"node warm-up: {r.Window.TotalSeconds.ToString("F1", inv)} s{slow} ({parts}); process CPU {r.Cpu.TotalSeconds.ToString("F1", inv)} s ({cores.ToString("F2", inv)} cores), "
            + $"JIT {r.JitMethods.ToString("N0", inv)} methods in {r.JitTime.TotalSeconds.ToString("F1", inv)} s, {r.Assemblies.ToString("N0", inv)} assemblies loaded";
    }
}

/// <summary>What the process did over the warm-up's window.</summary>
internal readonly record struct WarmupReadings(TimeSpan Window, TimeSpan Cpu, long JitMethods, TimeSpan JitTime, int Assemblies);
