using Avalonia;
using Avalonia.Styling;

namespace Stratum.Studio.Services.Theming;

/// <summary><see cref="IThemeService"/> that drives <see cref="Application.RequestedThemeVariant"/>.</summary>
internal sealed class ThemeService : IThemeService, IDisposable
{
    private readonly Application _application;

    /// <summary>Creates the service for <paramref name="application"/>.</summary>
    public ThemeService(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        _application = application;
        Choice = FromVariant(application.RequestedThemeVariant);
        _application.ActualThemeVariantChanged += OnActualThemeVariantChanged;
    }

    /// <inheritdoc />
    public ThemeChoice Choice { get; private set; }

    /// <inheritdoc />
    public bool IsDark => _application.ActualThemeVariant == ThemeVariant.Dark;

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public void Apply(ThemeChoice choice)
    {
        Choice = choice;
        ThemeVariant variant = choice switch
        {
            ThemeChoice.Light => ThemeVariant.Light,
            ThemeChoice.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        if (_application.RequestedThemeVariant == variant)
        {
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        _application.RequestedThemeVariant = variant;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs args) => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Releases the application theme subscription.</summary>
    public void Dispose() => _application.ActualThemeVariantChanged -= OnActualThemeVariantChanged;

    private static ThemeChoice FromVariant(ThemeVariant? variant)
    {
        if (variant == ThemeVariant.Light)
        {
            return ThemeChoice.Light;
        }

        return variant == ThemeVariant.Dark ? ThemeChoice.Dark : ThemeChoice.System;
    }
}
