using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Controls;
using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Writes;
using Stratum.Studio.ViewModels.Shell;

namespace Stratum.Studio.ViewModels.Keys;

internal sealed record PendingOperationViewModel(BatchOperation Model, BadgeViewModel Kind, string KeyText, string SizeText, bool IsDelete);
internal sealed partial class PendingBatchViewModel : ObservableObject
{
    private readonly IKeyWriter _writer;
    private readonly Func<Task> _refresh;
    private readonly Func<long>? _sessionId;
    private bool _canWrite;
    public ObservableCollection<PendingOperationViewModel> Operations { get; } = [];
    public string Summary => $"{Operations.Count} operations \u00b7 {DisplayFormat.Bytes(Operations.Sum(operation => (long)operation.Model.Key.Length + operation.Model.Value.Length))} \u00b7 applied atomically";
    [ObservableProperty] public partial SyncMode? Sync { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    public string SyncText => $"Sync: {Sync?.ToString() ?? "session default"}";
    public PendingBatchViewModel(IKeyWriter writer, Func<Task> refresh, Func<long>? sessionId = null)
    {
        _writer = writer; _refresh = refresh; _sessionId = sessionId;
        Operations.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(Summary)); ApplyCommand.NotifyCanExecuteChanged(); };
    }
    partial void OnSyncChanged(SyncMode? value) => OnPropertyChanged(nameof(SyncText));
    public void SetCanWrite(bool canWrite) { _canWrite = canWrite; ApplyCommand.NotifyCanExecuteChanged(); }
    public void Add(BatchOperation operation, ByteEncoding encoding)
    {
        if (!_canWrite) { return; }
        BatchOperation copy = operation with { Key = operation.Key.ToArray(), Value = operation.Value.ToArray() };
        bool delete = copy.Kind == BatchOperationKind.Delete;
        Operations.Add(new(copy, new(delete ? "Delete" : "Put", delete ? BadgeKind.Tombstone : BadgeKind.Valid), ByteText.Format(copy.Key.Span, encoding), delete ? "\u2014" : DisplayFormat.Bytes(copy.Value.Length), delete));
    }
    private bool CanApply() => _canWrite && Operations.Count > 0 && !IsBusy;
    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync(CancellationToken cancellationToken) => await TryApplyAsync(cancellationToken);
    public async Task<bool> TryApplyAsync(CancellationToken cancellationToken)
    {
        if (!CanApply()) { ErrorMessage = "The pending batch cannot be applied in the current context."; return false; }
        IsBusy = true; ErrorMessage = null; ApplyCommand.NotifyCanExecuteChanged();
        try
        {
            PendingOperationViewModel[] submitted = Operations.ToArray();
            WriteOutcome outcome = await _writer.ApplyBatchAsync(submitted.Select(operation => operation.Model).ToArray(), Sync, cancellationToken);
            bool changed = outcome.SessionChanged || (_sessionId is not null && outcome.SessionId != 0 && outcome.SessionId != _sessionId());
            if (outcome.Succeeded)
            {
                foreach (PendingOperationViewModel operation in submitted) { Operations.Remove(operation); }
                if (changed) { ErrorMessage = outcome.Message ?? "Write committed; the database session changed."; }
                else { await _refresh(); }
                return !changed && Operations.Count == 0;
            }
            else { ErrorMessage = outcome.Message; }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) { ErrorMessage = error.Message; }
        finally { IsBusy = false; ApplyCommand.NotifyCanExecuteChanged(); }
        return false;
    }
    [RelayCommand] private void Clear() => Operations.Clear();
    [RelayCommand] private void Remove(PendingOperationViewModel? operation) { if (operation is not null) { Operations.Remove(operation); } }
}
