using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Services.Sessions;

namespace Stratum.Studio.ViewModels.Connection;

internal sealed record OptionGroupViewModel(string Title, IReadOnlyList<OptionFieldViewModel> Fields);
internal sealed partial class OptionsEditorViewModel : ObservableObject
{
    private static readonly string[] GroupTitles = ["Open mode", "Durability", "Identity (persisted)", "Write path", "Stall thresholds", "Tables", "Caches"];
    private readonly IDatabaseSession _session;
    private readonly List<OptionFieldViewModel> _fields = [];
    private bool _updating;
    public IReadOnlyList<OptionGroupViewModel> Groups { get; }
    public int ChangedCount => _fields.Count(option => option.IsChanged && !option.IsReadOnly);
    public int InvalidCount => _fields.Count(option => option.HasErrors);
    public string Summary => $"{ChangedCount} changed from defaults · {InvalidCount} invalid";
    public event EventHandler? Changed;

    public OptionsEditorViewModel(IDatabaseSession session)
    {
        _session = session;
        DatabaseOptionsModel defaults = DatabaseOptionsModel.Default;
        Add("ReadOnly", OptionFieldKind.Toggle, defaults.ReadOnly);
        Add("ParanoidChecks", OptionFieldKind.Toggle, defaults.ParanoidChecks);
        Add("SyncMode", OptionFieldKind.Choice, defaults.SyncMode, Enum.GetNames<SyncMode>());
        Add("SyncInterval", OptionFieldKind.Duration, defaults.SyncInterval);
        Add("MemTableBytes", OptionFieldKind.Bytes, defaults.MemTableBytes);
        Add("WriteQueueCapacity", OptionFieldKind.Integer, defaults.WriteQueueCapacity);
        Add("WriteQueueBytes", OptionFieldKind.Bytes, defaults.WriteQueueBytes);
        Add("GroupCommitBytes", OptionFieldKind.Bytes, defaults.GroupCommitBytes);
        Add("MaxBatchBytes", OptionFieldKind.Bytes, defaults.MaxBatchBytes);
        Add("MaxBatchOperations", OptionFieldKind.Integer, defaults.MaxBatchOperations);
        Add("MaxImmutableMemTables", OptionFieldKind.Integer, defaults.MaxImmutableMemTables);
        Add("L0CompactionTrigger", OptionFieldKind.Integer, defaults.L0CompactionTrigger);
        Add("L0SlowdownTrigger", OptionFieldKind.Integer, defaults.L0SlowdownTrigger);
        Add("L0StopTrigger", OptionFieldKind.Integer, defaults.L0StopTrigger);
        Add("WriteSlowdown", OptionFieldKind.Duration, defaults.WriteSlowdown);
        Add("TargetFileBytes", OptionFieldKind.Bytes, defaults.TargetFileBytes);
        Add("Level1Bytes", OptionFieldKind.Bytes, defaults.Level1Bytes);
        Add("LevelSizeMultiplier", OptionFieldKind.Integer, defaults.LevelSizeMultiplier);
        Add("DataBlockBytes", OptionFieldKind.Bytes, defaults.DataBlockBytes);
        Add("BloomBitsPerKey", OptionFieldKind.Integer, defaults.BloomBitsPerKey);
        Add("PrefixBloomBitsPerKey", OptionFieldKind.Integer, defaults.PrefixBloomBitsPerKey);
        Add("Compression", OptionFieldKind.Choice, defaults.Compression, Enum.GetNames<BlockCompression>());
        Add("ZstdLevel", OptionFieldKind.Integer, defaults.ZstdLevel);
        Add("BlockCacheBytes", OptionFieldKind.Bytes, defaults.BlockCacheBytes);
        Add("BlockCacheShards", OptionFieldKind.Integer, defaults.BlockCacheShards);
        Add("TableCacheCapacity", OptionFieldKind.Integer, defaults.TableCacheCapacity);
        Add("EventQueueCapacity", OptionFieldKind.Integer, defaults.EventQueueCapacity);
        Add("MetricsLabel", OptionFieldKind.Text, defaults.MetricsLabel);
        OptionFieldViewModel[] identity = [new("Comparer", OptionFieldKind.ReadOnlyText, "stratum.bytewise"), new("PrefixExtractor", OptionFieldKind.ReadOnlyText, "none")];
        OptionFieldViewModel[] mode = [new("CreateIfMissing", OptionFieldKind.Toggle, false, isReadOnly: true), new("ErrorIfExists", OptionFieldKind.Toggle, false, isReadOnly: true)];
        string Group(OptionFieldViewModel option) => option.Name switch
        {
            "ReadOnly" or "ParanoidChecks" => "Open mode",
            "SyncMode" or "SyncInterval" => "Durability",
            "L0CompactionTrigger" or "L0SlowdownTrigger" or "L0StopTrigger" or "WriteSlowdown" => "Stall thresholds",
            "TargetFileBytes" or "Level1Bytes" or "LevelSizeMultiplier" or "DataBlockBytes" or "BloomBitsPerKey" or "PrefixBloomBitsPerKey" or "Compression" or "ZstdLevel" => "Tables",
            "BlockCacheBytes" or "BlockCacheShards" or "TableCacheCapacity" => "Caches",
            _ => "Write path",
        };
        Groups = GroupTitles
            .Select(title => new OptionGroupViewModel(title, title == "Identity (persisted)" ? identity : title == "Open mode" ? _fields.Where(option => Group(option) == title).Concat(mode).ToArray() : _fields.Where(option => Group(option) == title).ToArray())).ToArray();
        Validate();
    }

    private void Add(string name, OptionFieldKind kind, object value, IReadOnlyList<string>? choices = null)
    {
        OptionFieldViewModel option = new(name, kind, value, choices);
        option.PropertyChanged += FieldChanged;
        _fields.Add(option);
    }
    private void FieldChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_updating && args.PropertyName is nameof(OptionFieldViewModel.Text) or nameof(OptionFieldViewModel.IsOn) or nameof(OptionFieldViewModel.SelectedChoice) or nameof(OptionFieldViewModel.IsChanged)) { Validate(); Changed?.Invoke(this, EventArgs.Empty); }
    }
    public void SetContext(OpenMode mode, string? prefix)
    {
        foreach (OptionFieldViewModel option in Groups[0].Fields.Where(option => option.IsReadOnly)) { option.IsOn = mode == OpenMode.CreateNew; }
        Groups[2].Fields[1].Text = string.IsNullOrEmpty(prefix) ? "none" : prefix;
    }
    public void Load(DatabaseOptionsModel model)
    {
        _updating = true;
        try
        {
            foreach (OptionFieldViewModel option in _fields)
            {
                option.SetValue(option.Name switch
                {
                    "ReadOnly" => (object)model.ReadOnly,
                    "ParanoidChecks" => (object)model.ParanoidChecks,
                    "SyncMode" => (object)model.SyncMode,
                    "SyncInterval" => (object)model.SyncInterval,
                    "MemTableBytes" => (object)model.MemTableBytes,
                    "WriteQueueCapacity" => (object)model.WriteQueueCapacity,
                    "WriteQueueBytes" => (object)model.WriteQueueBytes,
                    "GroupCommitBytes" => (object)model.GroupCommitBytes,
                    "MaxBatchBytes" => (object)model.MaxBatchBytes,
                    "MaxBatchOperations" => (object)model.MaxBatchOperations,
                    "MaxImmutableMemTables" => (object)model.MaxImmutableMemTables,
                    "L0CompactionTrigger" => (object)model.L0CompactionTrigger,
                    "L0SlowdownTrigger" => (object)model.L0SlowdownTrigger,
                    "L0StopTrigger" => (object)model.L0StopTrigger,
                    "WriteSlowdown" => (object)model.WriteSlowdown,
                    "TargetFileBytes" => (object)model.TargetFileBytes,
                    "Level1Bytes" => (object)model.Level1Bytes,
                    "LevelSizeMultiplier" => (object)model.LevelSizeMultiplier,
                    "DataBlockBytes" => (object)model.DataBlockBytes,
                    "BloomBitsPerKey" => (object)model.BloomBitsPerKey,
                    "PrefixBloomBitsPerKey" => (object)model.PrefixBloomBitsPerKey,
                    "Compression" => (object)model.Compression,
                    "ZstdLevel" => (object)model.ZstdLevel,
                    "BlockCacheBytes" => (object)model.BlockCacheBytes,
                    "BlockCacheShards" => (object)model.BlockCacheShards,
                    "TableCacheCapacity" => (object)model.TableCacheCapacity,
                    "EventQueueCapacity" => (object)model.EventQueueCapacity,
                    "MetricsLabel" => (object)model.MetricsLabel,
                    _ => throw new InvalidOperationException("Unrecognized option field."),
                });
            }
        }
        finally { _updating = false; }
        Validate();
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public DatabaseOptionsModel? TryBuild() => Validate();
    private DatabaseOptionsModel? Validate()
    {
        _updating = true;
        try
        {
            DatabaseOptionsModel model = DatabaseOptionsModel.Default;
            foreach (OptionFieldViewModel option in _fields)
            {
                if (!option.TryRead(out object? value)) { option.SetError("Invalid value"); continue; }
                option.SetError(null);
                model = option.Name switch
                {
                    "ReadOnly" => model with { ReadOnly = (bool)value! },
                    "ParanoidChecks" => model with { ParanoidChecks = (bool)value! },
                    "SyncMode" => model with { SyncMode = (SyncMode)value! },
                    "SyncInterval" => model with { SyncInterval = (TimeSpan)value! },
                    "MemTableBytes" => model with { MemTableBytes = (long)value! },
                    "WriteQueueCapacity" => model with { WriteQueueCapacity = (int)value! },
                    "WriteQueueBytes" => model with { WriteQueueBytes = (long)value! },
                    "GroupCommitBytes" => model with { GroupCommitBytes = (int)value! },
                    "MaxBatchBytes" => model with { MaxBatchBytes = (int)value! },
                    "MaxBatchOperations" => model with { MaxBatchOperations = (int)value! },
                    "MaxImmutableMemTables" => model with { MaxImmutableMemTables = (int)value! },
                    "L0CompactionTrigger" => model with { L0CompactionTrigger = (int)value! },
                    "L0SlowdownTrigger" => model with { L0SlowdownTrigger = (int)value! },
                    "L0StopTrigger" => model with { L0StopTrigger = (int)value! },
                    "WriteSlowdown" => model with { WriteSlowdown = (TimeSpan)value! },
                    "TargetFileBytes" => model with { TargetFileBytes = (long)value! },
                    "Level1Bytes" => model with { Level1Bytes = (long)value! },
                    "LevelSizeMultiplier" => model with { LevelSizeMultiplier = (int)value! },
                    "DataBlockBytes" => model with { DataBlockBytes = (int)value! },
                    "BloomBitsPerKey" => model with { BloomBitsPerKey = (int)value! },
                    "PrefixBloomBitsPerKey" => model with { PrefixBloomBitsPerKey = (int)value! },
                    "Compression" => model with { Compression = (BlockCompression)value! },
                    "ZstdLevel" => model with { ZstdLevel = (int)value! },
                    "BlockCacheBytes" => model with { BlockCacheBytes = (long)value! },
                    "BlockCacheShards" => model with { BlockCacheShards = (int)value! },
                    "TableCacheCapacity" => model with { TableCacheCapacity = (int)value! },
                    "EventQueueCapacity" => model with { EventQueueCapacity = (int)value! },
                    "MetricsLabel" => model with { MetricsLabel = (string)value! },
                    _ => model,
                };
            }
            foreach (OptionIssue issue in _session.Validate(model)) { _fields.First(option => option.Name == issue.OptionName).SetError(issue.Message); }
            OnPropertyChanged(nameof(ChangedCount));
            OnPropertyChanged(nameof(InvalidCount));
            OnPropertyChanged(nameof(Summary));
            return InvalidCount == 0 ? model : null;
        }
        finally { _updating = false; }
    }
    [RelayCommand]
    private void Reset()
    {
        _updating = true;
        foreach (OptionFieldViewModel option in _fields) { option.Reset(); }
        _updating = false;
        Validate(); Changed?.Invoke(this, EventArgs.Empty);
    }
}
