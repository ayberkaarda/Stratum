using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Stratum.Studio.Services.Sessions;

internal sealed partial class PendingWorkInteraction : ObservableObject
{
    private static readonly ConditionalWeakTable<IDatabaseSession, PendingWorkInteraction> Instances = new();
    private sealed record Source(Func<CancellationToken, Task<bool>> Apply, Action Discard, Func<string?> Error);
    private readonly Dictionary<Func<bool>, Source?> _sources = [];
    private TaskCompletionSource<bool>? _answer;
    private CancellationToken _token;
    public static PendingWorkInteraction For(IDatabaseSession session) => Instances.GetValue(session, _ => new());
    public void Register(Func<bool> source) => _sources.TryAdd(source, null);
    public void Register(Func<bool> source, Func<CancellationToken, Task<bool>> apply, Action discard, Func<string?> error) => _sources[source] = new(apply, discard, error);
    public void Unregister(Func<bool> source) => _sources.Remove(source);
    [ObservableProperty] public partial bool ConfirmationPending { get; private set; }
    [ObservableProperty] public partial bool IsApplying { get; private set; }
    [ObservableProperty] public partial string Message { get; private set; } = "Apply or discard the pending batch before continuing?";

    /// <summary>Gets the error of the last failed apply; the confirmation stays open so the user can retry, discard or keep.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApplyLabel))]
    public partial string? ApplyError { get; private set; }

    /// <summary>Gets the caption of the apply action: a retry after a failed apply.</summary>
    public string ApplyLabel => ApplyError is null ? "Apply batch" : "Retry apply";
    public async Task<bool> ConfirmAsync(CancellationToken token)
    {
        if (_answer is not null || IsApplying) { return false; }
        if (!_sources.Keys.Any(source => source())) { return true; }
        _token = token;
        Message = "Apply or discard the pending batch before continuing?";
        ApplyError = null;
        _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfirmationPending = true; NotifyCommands();
        try { return await _answer.Task.WaitAsync(token); }
        finally { ConfirmationPending = false; _answer = null; ApplyError = null; NotifyCommands(); }
    }
    private bool CanAnswer() => ConfirmationPending && !IsApplying;
    private void NotifyCommands() { ApplyCommand.NotifyCanExecuteChanged(); DiscardCommand.NotifyCanExecuteChanged(); KeepCommand.NotifyCanExecuteChanged(); }
    [RelayCommand(CanExecute = nameof(CanAnswer))]
    private async Task ApplyAsync()
    {
        if (!CanAnswer()) { return; }
        TaskCompletionSource<bool>? answer = _answer;
        CancellationToken token = _token;
        IsApplying = true; ApplyError = null; NotifyCommands();
        bool succeeded = false;
        bool canceled = false;
        try
        {
            foreach ((Func<bool> pending, Source? source) in _sources.ToArray())
            {
                token.ThrowIfCancellationRequested();
                if (!pending()) { continue; }
                if (source is null || !await source.Apply(token) || pending())
                {
                    ApplyError = source?.Error() ?? "The pending batch could not be applied.";
                    return;
                }
            }
            succeeded = !token.IsCancellationRequested;
            canceled = token.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { canceled = true; }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or ArgumentException) { ApplyError = error.Message; }
        finally
        {
            IsApplying = false; NotifyCommands();

            // A failed apply keeps the confirmation open with its error (retry, discard or keep);
            // success continues the action and cancellation abandons it.
            if (succeeded || canceled) { answer?.TrySetResult(succeeded); }
        }
    }
    [RelayCommand(CanExecute = nameof(CanAnswer))]
    private void Discard()
    {
        if (!CanAnswer()) { return; }
        foreach ((Func<bool> pending, Source? source) in _sources.ToArray())
        {
            if (pending()) { source?.Discard(); }
        }
        _answer?.TrySetResult(!_sources.Keys.Any(source => source()));
    }
    [RelayCommand(CanExecute = nameof(CanAnswer))] private void Keep() { if (CanAnswer()) { _answer?.TrySetResult(false); } }
}
