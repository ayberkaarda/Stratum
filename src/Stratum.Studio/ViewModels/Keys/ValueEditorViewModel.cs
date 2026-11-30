using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Services.Encoding;
using Stratum.Studio.Services.Formatting;
using Stratum.Studio.Services.Keys;
using Stratum.Studio.Services.Writes;

namespace Stratum.Studio.ViewModels.Keys;

internal enum ValueView { HexDump, Utf8, Json }
internal sealed partial class ValueEditorViewModel : ObservableObject
{
    private readonly IKeyWriter _writer;
    private readonly PendingBatchViewModel _batch;
    private readonly Func<Task> _refresh;
    private readonly Func<long>? _sessionId;
    private byte[] _key = [];
    private byte[] _value = [];
    private ByteEncoding _keyEncoding;
    public const int PreviewByteLimit = 1024 * 1024;
    private long _valueRequest;
    private bool _previewOnly;
    public Task PresentationTask { get; private set; } = Task.CompletedTask;
    [ObservableProperty] public partial bool HasValue { get; private set; }
    [ObservableProperty] public partial bool IsNewKey { get; private set; }
    [ObservableProperty] public partial string KeyText { get; set; } = string.Empty;
    [ObservableProperty] public partial string SizeText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string SequenceText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string SnapshotText { get; private set; } = "current";
    [ObservableProperty] public partial string EncodingText { get; private set; } = string.Empty;
    [ObservableProperty] public partial ValueView View { get; set; }
    [ObservableProperty] public partial IReadOnlyList<HexDumpLine> HexLines { get; private set; } = [];
    [ObservableProperty] public partial string Utf8Text { get; private set; } = string.Empty;
    [ObservableProperty] public partial string? JsonText { get; private set; }
    [ObservableProperty] public partial bool IsEditing { get; private set; }
    [ObservableProperty] public partial ByteEncoding EditEncoding { get; set; }
    [ObservableProperty] public partial string EditText { get; set; } = string.Empty;
    [ObservableProperty] public partial string? EditError { get; private set; }
    [ObservableProperty] public partial bool CanWrite { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    public ValueEditorViewModel(IKeyWriter writer, PendingBatchViewModel batch, Func<Task> refresh, Func<long>? sessionId = null) { _writer = writer; _batch = batch; _refresh = refresh; _sessionId = sessionId; }
    public void SetContext(bool canWrite, string snapshotText, ByteEncoding encoding)
    {
        CanWrite = canWrite; SnapshotText = snapshotText; _keyEncoding = encoding;
        if (!canWrite) { IsEditing = false; }
        NotifyCommands();
    }
    public void Load(ValueRecord? record) => PresentationTask = LoadAsync(record);
    public void InvalidateLoad() => ++_valueRequest;
    public long LoadVersion => _valueRequest;
    public async Task LoadAsync(ValueRecord? record, CancellationToken token = default)
    {
        long request = ++_valueRequest;
        HasValue = false; IsNewKey = false; IsEditing = false;
        _key = []; _value = []; Utf8Text = string.Empty; JsonText = null; HexLines = []; EditText = string.Empty;
        if (record is null) { KeyText = string.Empty; SizeText = string.Empty; SequenceText = string.Empty; NotifyCommands(); return; }
        NotifyCommands();
        await Task.Yield();
        (byte[] Key, byte[] Value, bool Valid, bool Capped, string? Json, string Utf8, IReadOnlyList<HexDumpLine> Hex, string KeyText, string Edit) presentation = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            byte[] key = record.Key.ToArray();
            byte[] value = record.Value[..Math.Min(record.Value.Length, PreviewByteLimit)].ToArray();
            bool valid = ByteText.IsValidUtf8(value);
            bool capped = record.Value.Length > PreviewByteLimit;
            string formatted = string.Empty;
            bool json = !capped && ByteText.TryFormatJson(value, out formatted);
            string utf8 = CapPreview(ByteText.Format(value, ByteEncoding.Utf8)) + (capped ? "\nPreview truncated to 1 MiB." : string.Empty);
            return (Key: key, Value: value, Valid: valid, Capped: capped, Json: json ? CapPreview(formatted) : null,
                Utf8: utf8, Hex: ByteText.HexDump(value), KeyText: ByteText.Format(key, _keyEncoding),
                Edit: valid ? System.Text.Encoding.UTF8.GetString(value) : ByteText.Format(value, ByteEncoding.Hex));
        }, token);
        if (request != _valueRequest || token.IsCancellationRequested) { return; }
        _key = presentation.Key; _value = presentation.Value; _previewOnly = presentation.Capped;
        KeyText = presentation.KeyText; SizeText = DisplayFormat.Bytes(record.Value.Length);
        SequenceText = record is null ? string.Empty : DisplayFormat.Count(record.Sequence);
        HexLines = presentation.Hex; Utf8Text = presentation.Utf8; JsonText = presentation.Json;
        EncodingText = presentation.Capped ? "Preview truncated to 1 MiB; editing unavailable." : presentation.Valid ? presentation.Json is not null ? "UTF-8, JSON" : "UTF-8" : "binary";
        EditEncoding = presentation.Valid ? ByteEncoding.Utf8 : ByteEncoding.Hex;
        EditText = presentation.Edit; EditError = null; HasValue = true; NotifyCommands();
    }
    private static string CapPreview(string text) => text.Length > PreviewByteLimit ? text[..PreviewByteLimit] + "\nPreview truncated to 1 MiB." : text;
    private string EditableText() => EditEncoding == ByteEncoding.Utf8 ? System.Text.Encoding.UTF8.GetString(_value) : ByteText.Format(_value, ByteEncoding.Hex);
    partial void OnEditTextChanged(string value) { if (IsEditing) { ValidateEdit(); } }
    partial void OnKeyTextChanged(string value) { if (IsNewKey) { ValidateEdit(); } }
    partial void OnEditEncodingChanged(ByteEncoding value) { if (IsEditing) { EditText = EditableText(); } ValidateEdit(); }
    private bool ValidateEdit()
    {
        bool valid = ByteText.TryParse(EditText, EditEncoding, out _, out string? error);
        if (IsNewKey && !ByteText.TryParse(KeyText, _keyEncoding, out _, out string? keyError)) { error = keyError; valid = false; }
        EditError = error; NotifyCommands(); return valid;
    }
    private bool CanEdit() => CanWrite && HasValue && !IsBusy && !_previewOnly;
    private bool CanDelete() => CanWrite && HasValue && !IsBusy;
    private bool CanNew() => CanWrite && !IsBusy;
    private bool CanPut() => CanWrite && IsEditing && EditError is null && !IsBusy;
    private void NotifyCommands()
    {
        NewKeyCommand.NotifyCanExecuteChanged(); EditCommand.NotifyCanExecuteChanged(); PutNowCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged(); AddPutToBatchCommand.NotifyCanExecuteChanged(); AddDeleteToBatchCommand.NotifyCanExecuteChanged();
    }
    [RelayCommand(CanExecute = nameof(CanNew))] private void NewKey() { Load(null); IsNewKey = true; IsEditing = true; NotifyCommands(); }
    [RelayCommand(CanExecute = nameof(CanEdit))] private void Edit() { InvalidateLoad(); IsEditing = true; EditText = EditableText(); NotifyCommands(); }
    [RelayCommand] private void CancelEdit() { IsEditing = false; EditText = EditableText(); EditError = null; NotifyCommands(); }
    private BatchOperation? BuildPut()
    {
        if (!ValidateEdit() || !ByteText.TryParse(EditText, EditEncoding, out byte[] value, out _)) { return null; }
        byte[] key = _key;
        if (IsNewKey && !ByteText.TryParse(KeyText, _keyEncoding, out key, out _)) { return null; }
        return new(BatchOperationKind.Put, key, value);
    }
    [RelayCommand(CanExecute = nameof(CanPut))]
    private async Task PutNowAsync(CancellationToken cancellationToken)
    {
        if (BuildPut() is not { } operation) { return; }
        await WriteAsync(() => _writer.PutAsync(operation.Key, operation.Value, cancellationToken: cancellationToken));
    }
    [RelayCommand(CanExecute = nameof(CanPut))] private void AddPutToBatch() { if (BuildPut() is { } operation) { _batch.Add(operation, _keyEncoding); } }
    [RelayCommand(CanExecute = nameof(CanDelete))] private Task DeleteAsync(CancellationToken cancellationToken) => WriteAsync(() => _writer.DeleteAsync(_key, cancellationToken: cancellationToken));
    [RelayCommand(CanExecute = nameof(CanDelete))] private void AddDeleteToBatch() => _batch.Add(new(BatchOperationKind.Delete, _key, ReadOnlyMemory<byte>.Empty), _keyEncoding);
    private async Task WriteAsync(Func<Task<WriteOutcome>> write)
    {
        IsBusy = true; EditError = null; NotifyCommands();
        try
        {
            WriteOutcome outcome = await write();
            if (outcome.SessionChanged || (_sessionId is not null && outcome.SessionId != 0 && outcome.SessionId != _sessionId())) { EditError = outcome.Message ?? (outcome.Succeeded ? "Write committed; the database session changed." : "The database session changed before the write."); if (outcome.Succeeded) { IsEditing = false; } return; }
            if (outcome.Succeeded) { IsEditing = false; await _refresh(); }
            else { EditError = outcome.Message; }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) { EditError = error.Message; }
        finally { IsBusy = false; NotifyCommands(); }
    }
}
