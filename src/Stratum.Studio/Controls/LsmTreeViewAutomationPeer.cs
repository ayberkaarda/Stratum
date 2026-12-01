using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;

namespace Stratum.Studio.Controls;

/// <summary>
/// Automation peer of <see cref="LsmTreeView"/>: the selected file is the peer's read-only value, so a
/// screen reader announces each file the arrow keys move to before Enter opens it.
/// </summary>
internal sealed class LsmTreeViewAutomationPeer : ControlAutomationPeer, IValueProvider
{
    private readonly LsmTreeView _owner;

    /// <summary>Creates the peer of <paramref name="owner"/>.</summary>
    public LsmTreeViewAutomationPeer(LsmTreeView owner)
        : base(owner) => _owner = owner;

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public string? Value => _owner.SelectionDescription;

    /// <inheritdoc />
    public void SetValue(string? value) =>
        throw new InvalidOperationException("The selected file changes with the arrow keys or the pointer.");

    /// <inheritdoc />
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tree;

    /// <inheritdoc />
    protected override bool IsContentElementCore() => true;

    /// <inheritdoc />
    protected override bool IsControlElementCore() => true;
}
