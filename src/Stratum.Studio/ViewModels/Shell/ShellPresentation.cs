using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stratum.Studio.Controls;

namespace Stratum.Studio.ViewModels.Shell;

/// <summary>A labelled state badge.</summary>
internal sealed record BadgeViewModel(string Text, BadgeKind Kind);

/// <summary>
/// One status bar item: a label, an emphasised value and a trailing suffix, rendered as
/// <c>label <b>value</b>suffix</c>. Either part may be empty.
/// </summary>
internal sealed record StatusSegment(string Label, string Value, string Suffix);

/// <summary>An entry of the database selector menu.</summary>
internal sealed class DatabaseMenuEntry(string title, string detail, IAsyncRelayCommand command) : ObservableObject
{
    private string _title = title;
    public string Title { get => _title; set => SetProperty(ref _title, value); }
    public string Detail { get; } = detail;
    public IAsyncRelayCommand Command { get; } = command;
}
