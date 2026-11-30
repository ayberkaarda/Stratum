using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Stratum.Studio.Controls;

/// <summary>
/// Keyboard focus for in-window modal overlays. When an element with <c>IsModal="True"</c> becomes
/// visible, the element focused before is remembered and focus moves into the overlay (to the
/// descendant marked <c>IsInitialFocus</c>, else to the first focusable descendant, else to the
/// overlay itself); when the overlay hides, focus returns to the remembered element. Tab stays inside
/// when the overlay also sets <c>KeyboardNavigation.TabNavigation="Cycle"</c> and the content behind
/// it is disabled.
/// </summary>
internal static class OverlayFocus
{
    /// <summary>Marks an overlay whose visibility moves and restores keyboard focus.</summary>
    public static readonly AttachedProperty<bool> IsModalProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsModal", typeof(OverlayFocus));

    /// <summary>Marks the descendant that receives focus when the overlay opens.</summary>
    public static readonly AttachedProperty<bool> IsInitialFocusProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsInitialFocus", typeof(OverlayFocus));

    private static readonly AttachedProperty<IInputElement?> RestoreTargetProperty =
        AvaloniaProperty.RegisterAttached<Control, IInputElement?>("RestoreTarget", typeof(OverlayFocus));

    // The last element focused outside any open overlay, per top level. Opening an overlay disables
    // the content behind it, which can clear focus before the overlay sees it, so it is tracked here.
    private static readonly ConditionalWeakTable<TopLevel, WeakReference<IInputElement>> LastFocus = new();

    static OverlayFocus()
    {
        Visual.IsVisibleProperty.Changed.AddClassHandler<Control>(OnVisibilityChanged);
        IsModalProperty.Changed.AddClassHandler<Control>(OnVisibilityChanged);
        InputElement.GotFocusEvent.AddClassHandler<InputElement>(OnGotFocus);
    }

    /// <summary>Gets whether <paramref name="element"/> is a modal overlay.</summary>
    public static bool GetIsModal(Control element) => element.GetValue(IsModalProperty);

    /// <summary>Sets whether <paramref name="element"/> is a modal overlay.</summary>
    public static void SetIsModal(Control element, bool value) => element.SetValue(IsModalProperty, value);

    /// <summary>Gets whether <paramref name="element"/> receives focus when its overlay opens.</summary>
    public static bool GetIsInitialFocus(Control element) => element.GetValue(IsInitialFocusProperty);

    /// <summary>Sets whether <paramref name="element"/> receives focus when its overlay opens.</summary>
    public static void SetIsInitialFocus(Control element, bool value) => element.SetValue(IsInitialFocusProperty, value);

    private static void OnGotFocus(InputElement element, FocusChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, element) || TopLevel.GetTopLevel(element) is not { } topLevel)
        {
            return;
        }

        foreach (Visual ancestor in element.GetSelfAndVisualAncestors())
        {
            if (ancestor is Control control && GetIsModal(control))
            {
                return;
            }
        }

        LastFocus.AddOrUpdate(topLevel, new WeakReference<IInputElement>(element));
    }

    private static void OnVisibilityChanged(Control overlay, AvaloniaPropertyChangedEventArgs change)
    {
        if (!GetIsModal(overlay) || TopLevel.GetTopLevel(overlay) is not { FocusManager: { } focus })
        {
            return;
        }

        if (overlay.IsVisible)
        {
            IInputElement? current = focus.GetFocusedElement();
            if (current is TopLevel || (current is Visual visual && overlay.IsVisualAncestorOf(visual)))
            {
                current = null;
            }

            if (current is null && TopLevel.GetTopLevel(overlay) is { } topLevel
                && LastFocus.TryGetValue(topLevel, out WeakReference<IInputElement>? last)
                && last.TryGetTarget(out IInputElement? remembered))
            {
                current = remembered;
            }

            overlay.SetValue(RestoreTargetProperty, current);

            // Post so bindings that disable the content behind the overlay have been applied.
            Dispatcher.UIThread.Post(() => FocusInside(overlay), DispatcherPriority.Input);
        }
        else
        {
            IInputElement? target = overlay.GetValue(RestoreTargetProperty);
            overlay.ClearValue(RestoreTargetProperty);
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (target is InputElement element && element.IsAttachedToVisualTree() && element.IsEffectivelyEnabled && element.IsEffectivelyVisible)
                    {
                        element.Focus(NavigationMethod.Tab);
                    }
                },
                DispatcherPriority.Input);
        }
    }

    private static void FocusInside(Control overlay)
    {
        if (!overlay.IsEffectivelyVisible)
        {
            return;
        }

        List<InputElement> candidates = [.. overlay.GetVisualDescendants().OfType<InputElement>()
            .Where(static e => e.Focusable && e.IsEffectivelyEnabled && e.IsEffectivelyVisible)];
        InputElement? target = candidates.FirstOrDefault(static e => e is Control c && GetIsInitialFocus(c))
            ?? candidates.FirstOrDefault();
        if (target is not null)
        {
            target.Focus(NavigationMethod.Tab);
        }
        else
        {
            overlay.Focusable = true;
            overlay.Focus(NavigationMethod.Tab);
        }
    }
}
