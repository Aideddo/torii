<p align="center">
  <img width="200" alt="Torii" src="assets/torii-512.png">
</p>

<h1 align="center">Torii</h1>

<p align="center">
  A community circle-clicking rhythm game built by players, for players.
</p>

<p align="center">
  <a href="https://github.com/ShikkesoraSIM/torii/releases/latest">
    <img alt="Latest release" src="https://img.shields.io/github/v/release/ShikkesoraSIM/torii?label=release&color=e56b5d">
  </a>
</p>

---

## About

Torii is an independent rhythm game client forked from the MIT-licensed [ppy/osu](https://github.com/ppy/osu) codebase. It is not affiliated with, endorsed by, or connected to ppy Pty Ltd.

- **Custom assets (`Torii.Game.Resources`)**: Torii uses its own visual assets, music, sound effects, and open-source fonts. It does not bundle proprietary upstream media or commercial fonts.
- **Custom audio engine (`torii_audio`)**: Built on **miniaudio**, **stb_vorbis**, and **Signalsmith Stretch** (with **Oboe** on Android), replacing BASS.
- **Separate data directory**: Keeps its own database and settings separate from other circle-clicking game installations, while letting you point to an existing compatible data folder on first launch.

---

## Download

Get the latest installer or portable build from the [Releases page](https://github.com/ShikkesoraSIM/torii/releases).

---

## Building from source

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (`10.0.100` or newer, see `global.json`). Nova builds target **.NET 11**.
- Git
- Visual Studio 2022+, JetBrains Rider, or VS Code with C# Dev Kit

### Setup

Clone `torii` and `torii-framework` as sibling folders:

```text
parent-dir/
├── torii
└── torii-framework   # https://github.com/ShikkesoraSIM/torii-framework
```

```shell
git clone https://github.com/ShikkesoraSIM/torii-framework.git
git clone https://github.com/ShikkesoraSIM/torii.git

cd torii
dotnet run --project osu.Desktop -c Debug
```

`Torii.Game.Resources` is distributed as a NuGet package (the source assets repository is private). All NuGet dependencies restore from `nuget.org` via `nuget.config`.

---

## Licensing

- **Client source code**: Licensed under the [MIT License](LICENCE), with upstream copyright notices preserved.
- **Branding and media**: Torii's name, logo, and custom media assets are separate from upstream trademarks and media.

---

## Credits

- [ppy](https://github.com/ppy) for the open-source MIT rhythm game framework and client base.
- [shigetiro](https://github.com/shigetiro) for earlier fork work.
- [GooGuTeam](https://github.com/GooGuTeam) for the Modern V2 results screen design and server work.
