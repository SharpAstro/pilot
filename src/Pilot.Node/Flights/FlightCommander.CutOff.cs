using Pilot.Contracts;
using Microsoft.Extensions.Hosting;

namespace Pilot.Node.Flights;

public sealed partial class FlightCommander
{
    /// <summary>The For-you card of a create that was cut off: what was removed or kept, and the create again (#2126).</summary>
    public const string CutOffCreateKind = "create-cut-off";

    /// <summary>The notes of the creates being made (<see cref="CreateNotes"/>); null keeps none (a test's commander that cuts none off).</summary>
    public CreateNotes? CutOffNotes { get; set; }

    private Task _cutOffsCleared = Task.CompletedTask;

    /// <summary>Completes when the clearing <see cref="ClearCutOffCreates"/> started has finished.</summary>
    public Task WhenCutOffsClearedAsync() => _cutOffsCleared;

    /// <summary>
    /// Clears what the creates cut off before this start left, in the background so the start is not slowed. The create lock is taken
    /// before this returns, so a create sent early waits its turn.
    /// </summary>
    public void ClearCutOffCreates(CancellationToken stopping)
    {
        if (CutOffNotes is not { } notes || notes.All() is not { Count: > 0 } left)
        {
            return;
        }
        var turn = _creating.WaitAsync(stopping);
        _cutOffsCleared = ProcessGate.Run(async () =>
        {
            try
            {
                await turn;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                foreach (var note in left)
                {
                    await ClearCutOffAsync(note, card: true, stopping);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            finally
            {
                _creating.Release();
            }
        });
    }

    /// <summary>
    /// Clears what the create of <paramref name="note"/> left, and drops the note unless a part is still held. A note whose flight is
    /// there is only dropped: its create was cut off after it was done. Called under the create lock.
    /// </summary>
    private async Task ClearCutOffAsync(CreateNote note, bool card, CancellationToken cancellationToken)
    {
        if (CutOffNotes is not { } notes)
        {
            return;
        }
        if (state.Flights().Any(f => string.Equals(f.Code, note.Code, StringComparison.OrdinalIgnoreCase)))
        {
            notes.Remove(note.Code, note.RepoPath);
            return;
        }
        CutOffClearing cleared;
        try
        {
            cleared = await planes.ClearCutOffAsync(note, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cleared = new CutOffClearing([], [$"it could not be cleared: {LegCommander.OneLine(ex.Message)}"], false);
        }
        if (cleared.Done)
        {
            notes.Remove(note.Code, note.RepoPath);
        }
        Error.WriteLine($"create-flight {note.Code} was cut off: removed {Listed(cleared.Removed)}; kept {Listed(cleared.Kept)}");
        if (card)
        {
            RaiseCutOff(note, cleared);
        }

        static string Listed(IReadOnlyList<string> parts) => parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }

    private void RaiseCutOff(CreateNote note, CutOffClearing cleared)
    {
        var item = new WorkItem(note.Tracker, note.Issue);
        var title = cleared.Kept.Count == 0
            ? $"{note.Code}'s create on {item.Display} was cut off, and what it left is removed"
            : $"{note.Code}'s create on {item.Display} was cut off, and part of what it left is kept";
        var detail = $"{note.Who} asked for a flight on {item.Noun} of {note.Repo} at {note.At:u}; the node stopped before the flight was made.\n"
            + (cleared.Removed.Count == 0 ? "Removed: nothing.\n" : $"Removed: {string.Join("; ", cleared.Removed)}.\n")
            + (cleared.Kept.Count == 0 ? "" : $"Kept: {string.Join("; ", cleared.Kept)}.\n")
            + (cleared.Done ? "" : "What is still held is tried again at the node's next start and before the next create of this code.\n");
        IReadOnlyList<CardChoice> choices = [new CardChoice { Label = $"Create {note.Code} again", Verb = Verbs.CreateFlight, Target = note.Target, Args = note.Args, Why = note.Why }];
        var card = state.RaiseCard(CardBin.ForYou, CutOffCreateKind, Verbs.FlightTarget(note.Code), title, detail, choices,
            cause: $"{CutOffKey(note.Repo, item)}{note.At:O}");
        // A held part tried again changes what the open card says.
        if (card.State == CardState.Open && card.Detail != detail)
        {
            state.UpdateCard(card.Id, title, detail, choices, card.Link);
        }
    }

    private static string CutOffKey(string repo, WorkItem item) => $"{repo}|{item.Tracker}|{item.Id}|".ToLowerInvariant();

    /// <summary>A create that made a flight on an item answers the cut-off card of that item, whoever sent it.</summary>
    private void CloseCutOffCards(string repo, WorkItem item, string made)
    {
        var key = CutOffKey(repo, item);
        foreach (var card in state.Cards().Where(c => c.Kind == CutOffCreateKind && c.State == CardState.Open && c.Cause?.StartsWith(key, StringComparison.OrdinalIgnoreCase) == true).ToList())
        {
            state.CloseCard(card.Id, $"{made} was made", "node");
        }
    }
}

/// <summary>Has the flight commander clear the creates that were cut off before this start, before any command is served.</summary>
public sealed class CutOffCreateStart(FlightCommander flights, IHostApplicationLifetime lifetime) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        flights.ClearCutOffCreates(lifetime.ApplicationStopping);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
