namespace Stratum.Studio.Services.Theming;

/// <summary>Application-scoped theme preference. All members are used on the UI thread.</summary>
internal interface IThemeService
{
    /// <summary>Gets the requested theme.</summary>
    ThemeChoice Choice { get; }

    /// <summary>Gets a value indicating whether the dark dictionaries are in effect.</summary>
    bool IsDark { get; }

    /// <summary>Raised after <see cref="Choice"/> or the effective variant changed.</summary>
    event EventHandler? Changed;

    /// <summary>Applies <paramref name="choice"/> to the whole application.</summary>
    void Apply(ThemeChoice choice);
}
