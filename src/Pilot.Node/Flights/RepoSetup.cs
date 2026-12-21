using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The once-per-repo step that makes sure what the node reads from people exists: the org's Priority issue field (made only when the
/// org has none, never renamed or added to), the labels it reads (<see cref="PilotMarks.ReadFromPeople"/>; <c>pilot: priority</c> only
/// where there is no field), and, where the field exists, the end of the <c>pilot: priority</c> label once no open issue carries it.
/// A refusal is a Handled card and never loses the flight; the repo is set up again at the next create. One Handled card per repo per run
/// says what was made and what was there.
/// </summary>
/// <remarks>
/// The work itself is <see cref="RunAsync"/>, one outcome per item; <see cref="EnsureAsync"/> (a flight's create) adds its once-per-run
/// memory and its cards to it, and <c>setup-repo</c> (<see cref="RepoSetupCommand"/>) calls it afresh each time, so the label code is one.
/// </remarks>
public sealed class RepoSetup(NodeState state)
{
    internal const string ReportKind = "repo-setup";

    /// <summary>The item name of the Priority field in an outcome.</summary>
    internal static string FieldItem => $"{GhCli.PriorityFieldName} field";

    /// <summary>The item name of a label in an outcome.</summary>
    internal static string LabelItem(string label) => $"label {label}";

    /// <summary>What a step of <see cref="RunAsync"/> is about.</summary>
    internal enum StepKind
    {
        Field,
        Label,
        RetireLabel,
    }

    /// <summary>One item of the run: its outcome, what it is about, and the words a Handled card says of it (<see cref="Words"/> null when the card says nothing).</summary>
    internal sealed record Step(StepKind Kind, string Label, RepoSetupOutcome Outcome, string? Words, string? Refusal = null);

    private readonly ConcurrentDictionary<string, bool> _done = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One setup per repo at a time: a second caller waits for the first and then sees <c>_done</c> (the label write runs off the create's reply, so creates no longer serialise it).</summary>
    public async Task EnsureAsync(ITracker tracker, string repoPath, string code, CancellationToken cancellationToken)
    {
        if (_done.ContainsKey(repoPath))
        {
            return;
        }
        var gate = _gates.GetOrAdd(repoPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (_done.ContainsKey(repoPath))
            {
                return;
            }
            await EnsureCoreAsync(tracker, repoPath, code, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task EnsureCoreAsync(ITracker tracker, string repoPath, string code, CancellationToken cancellationToken)
    {
        List<string> made = [];
        List<string> had = [];
        var clean = true;

        foreach (var step in await RunAsync(tracker, repoPath, stopAtRefusedLabel: true, cancellationToken))
        {
            switch (step.Outcome.Status)
            {
                case RepoSetupStatus.Made when step.Words is { } words:
                    made.Add(words);
                    break;
                case RepoSetupStatus.Present when step.Words is { } words:
                    had.Add(words);
                    break;
                case RepoSetupStatus.Failed:
                    clean = false;
                    var (title, detail) = step.Kind switch
                    {
                        StepKind.Field => ($"The {GhCli.PriorityFieldName} field could not be made for the repo of {code}", $"The {PilotMarks.Priority} label stands in: {step.Refusal}"),
                        StepKind.Label => ($"The label {step.Label} could not be made in the repo of {code}", step.Refusal ?? ""),
                        _ => ($"The label {PilotMarks.Priority} could not be deleted in the repo of {code}", step.Refusal ?? ""),
                    };
                    state.RaiseCard(CardBin.Handled, "node-label-refused", $"flight/{code}", title, detail);
                    break;
            }
        }

        // A clean run is the repo's for good; one that was refused is tried again at the next create.
        if (clean)
        {
            _done[repoPath] = true;
        }
        if (made.Count > 0 || had.Count > 0)
        {
            var title = $"Repo setup for {code}: made {(made.Count > 0 ? string.Join(", ", made) : "nothing")}; already there {(had.Count > 0 ? string.Join(", ", had) : "nothing")}";
            state.RaiseCard(CardBin.Handled, ReportKind, $"flight/{code}", title, title);
        }
    }

    /// <summary>
    /// Looks at the Priority field and the labels of the repo afresh and makes what is missing, one <see cref="Step"/> per item; a refusal is
    /// a failed step and never an exception. With <paramref name="stopAtRefusedLabel"/> the labels after a refused one are not tried (a
    /// flight's create, which tries again at the next one); without it each label is its own item and one refusal stops none of the rest.
    /// </summary>
    internal static async Task<List<Step>> RunAsync(ITracker tracker, string repoPath, bool stopAtRefusedLabel, CancellationToken cancellationToken)
    {
        List<Step> steps = [];
        var field = FieldItem;

        var hasField = false;
        try
        {
            switch (await tracker.EnsurePriorityFieldAsync(repoPath, cancellationToken))
            {
                case true:
                    hasField = true;
                    steps.Add(new Step(StepKind.Field, "", new RepoSetupOutcome { Item = field, Status = RepoSetupStatus.Made, Detail = "the org had none, so it was made (Urgent, High, Medium, Low)" }, $"the {GhCli.PriorityFieldName} field"));
                    break;
                case false:
                    hasField = true;
                    steps.Add(new Step(StepKind.Field, "", new RepoSetupOutcome { Item = field, Status = RepoSetupStatus.Present, Detail = "the org has it" }, $"the {GhCli.PriorityFieldName} field"));
                    break;
                default:
                    steps.Add(new Step(StepKind.Field, "", new RepoSetupOutcome { Item = field, Status = RepoSetupStatus.Skipped, Detail = $"this repo's tracker has no issue fields, so the {PilotMarks.Priority} label stands in" }, null));
                    break;
            }
        }
        catch (FlightException ex)
        {
            steps.Add(new Step(StepKind.Field, "", new RepoSetupOutcome { Item = field, Status = RepoSetupStatus.Failed, Detail = $"{ex.Message}; the {PilotMarks.Priority} label stands in" }, null, ex.Message));
        }

        var existing = await tracker.RepoLabelsAsync(repoPath, cancellationToken);
        var labelsFailed = false;
        foreach (var label in PilotMarks.ReadFromPeople.Where(l => !(hasField && l == PilotMarks.Priority)))
        {
            var item = LabelItem(label);
            if (existing.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                steps.Add(new Step(StepKind.Label, label, new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Present, Detail = "the repo has it" }, $"the label {label}"));
                continue;
            }
            try
            {
                await tracker.EnsureLabelAsync(repoPath, label, cancellationToken);
                steps.Add(new Step(StepKind.Label, label, new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Made, Detail = "made in the repo" }, $"the label {label}"));
            }
            catch (FlightException ex)
            {
                labelsFailed = true;
                steps.Add(new Step(StepKind.Label, label, new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Failed, Detail = ex.Message }, null, ex.Message));
                if (stopAtRefusedLabel)
                {
                    break;
                }
            }
        }

        if (hasField && !labelsFailed && existing.Contains(PilotMarks.Priority, StringComparer.OrdinalIgnoreCase))
        {
            var item = LabelItem(PilotMarks.Priority);
            try
            {
                var open = await tracker.OpenWithLabelAsync(repoPath, PilotMarks.Priority, cancellationToken);
                if (open == 0)
                {
                    await tracker.DeleteRepoLabelAsync(repoPath, PilotMarks.Priority, cancellationToken);
                    steps.Add(new Step(StepKind.RetireLabel, PilotMarks.Priority, new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Made, Detail = "deleted: the field replaces it and no open issue carries it" }, $"the label {PilotMarks.Priority} deleted (the field replaces it)"));
                }
                else
                {
                    steps.Add(new Step(StepKind.RetireLabel, PilotMarks.Priority, new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Present, Detail = $"kept while {open} open issue(s) carry it" }, $"the label {PilotMarks.Priority}, kept while {open} open issue(s) carry it"));
                }
            }
            catch (FlightException ex)
            {
                steps.Add(new Step(StepKind.RetireLabel, PilotMarks.Priority, new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Failed, Detail = ex.Message }, null, ex.Message));
            }
        }
        return steps;
    }
}
