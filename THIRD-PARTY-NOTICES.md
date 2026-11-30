# Third-party notices

Stratum is licensed under the MIT license (see `LICENSE`). Stratum Studio redistributes the
third-party components listed below. Package dependencies resolved from NuGet carry their own
license metadata; this file covers the assets that ship inside the Studio binaries.

## Fonts

### Inter

- Use: user interface typeface of Stratum Studio (`Font.Family.Ui`).
- Source: the `Avalonia.Fonts.Inter` package (MIT), which embeds the Inter font files
  (Regular, Medium, SemiBold and other weights).
- Copyright (c) 2016 The Inter Project Authors (https://github.com/rsms/inter).
- License: SIL Open Font License, Version 1.1. The full text is in
  `src/Stratum.Studio/App/Theme/Fonts/Inter-OFL.txt`.

### JetBrains Mono

- Use: monospaced typeface for keys, hex dumps, offsets and numbers (`Font.Family.Mono`).
- Source: JetBrains Mono 2.304 release; the files `JetBrainsMono-Regular.ttf`,
  `JetBrainsMono-Medium.ttf` and `JetBrainsMono-SemiBold.ttf` are bundled unmodified in
  `src/Stratum.Studio/App/Theme/Fonts/` as Avalonia resources.
- Copyright 2020 The JetBrains Mono Project Authors (https://github.com/JetBrains/JetBrainsMono).
- License: SIL Open Font License, Version 1.1. The full text is in
  `src/Stratum.Studio/App/Theme/Fonts/JetBrainsMono-OFL.txt`.

The Open Font License permits bundling and redistributing the fonts with software, provided the
copyright notice and license accompany them and the fonts are not sold by themselves. Neither font
is modified, and no Reserved Font Name is used for a derived font.

## Libraries used by Stratum Studio

| Package | License |
|---|---|
| Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent, Avalonia.Fonts.Inter, Avalonia.Skia | MIT |
| CommunityToolkit.Mvvm | MIT |
| Microsoft.Extensions.DependencyInjection | MIT |
| SkiaSharp and HarfBuzzSharp (through Avalonia.Skia) | MIT |
