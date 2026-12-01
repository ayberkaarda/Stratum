using Avalonia.Controls;

namespace Stratum.Studio.Controls;

/// <summary>
/// Shares plot margins between charts stacked over the same time window (and the stall strip between
/// them), so equal timestamps line up. Each member publishes the side widths it needs during arrange;
/// every member then draws with the largest of them. A change re-arranges the other members, so the
/// layout pass settles before anything is rendered.
/// </summary>
internal sealed class ChartAlignment
{
    private readonly Dictionary<Control, (double Left, double Right)> _members = [];

    /// <summary>Gets the shared left margin: the widest value axis of the members.</summary>
    public double Left { get; private set; }

    /// <summary>Gets the shared right margin: the widest end-label area of the members.</summary>
    public double Right { get; private set; }

    /// <summary>Records what <paramref name="member"/> needs and re-arranges the others when the shared margins change.</summary>
    public void Publish(Control member, double left, double right)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (_members.TryGetValue(member, out (double Left, double Right) current) && current == (left, right))
        {
            return;
        }

        _members[member] = (left, right);
        Recompute(member);
    }

    /// <summary>Removes <paramref name="member"/>, for example when it leaves the visual tree.</summary>
    public void Remove(Control member)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (_members.Remove(member))
        {
            Recompute(null);
        }
    }

    private void Recompute(Control? source)
    {
        double left = 0;
        double right = 0;
        foreach ((double memberLeft, double memberRight) in _members.Values)
        {
            left = Math.Max(left, memberLeft);
            right = Math.Max(right, memberRight);
        }

        if (left == Left && right == Right)
        {
            return;
        }

        Left = left;
        Right = right;
        foreach (Control member in _members.Keys)
        {
            if (!ReferenceEquals(member, source))
            {
                member.InvalidateArrange();
            }

            member.InvalidateVisual();
        }
    }
}
