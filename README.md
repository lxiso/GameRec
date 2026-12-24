# Playreel

Playreel is a free and open source program that automatically records the games you play, marks what happened in them, and has a clip and montage editor to share the best parts. Before its first release it was called GameRec.

It is a modified version of [RePlays](https://github.com/lulzsun/RePlays), by [lulzsun](https://github.com/lulzsun) and [contributors](https://github.com/lulzsun/RePlays/graphs/contributors), developed separately since December 2026. It has its own settings, updates and list of games, and can be installed next to RePlays.

![Preview](/Resources/preview.png)

## Installation

### Windows

The first version has not been released yet, so for now Playreel has to be built from source, see [Development](#development). Once it is, the installer (`PlayreelSetup.exe`) will be on the [releases page](https://github.com/lxiso/Playreel/releases), and an installed Playreel updates itself.

Note: Depending on your Windows version, you may need to manually download and install [Microsoft Edge WebView2 runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download-section) if not prompted to.

### Linux

- Linux support is currently a work-in-progress, but is avaliable for normal use if you can build it yourself. See [here](https://github.com/lulzsun/RePlays/issues/162) for more information.

## Development

The [getting started guide](.github/wiki/Development-Windows.md) of RePlays applies to Playreel too, with this repository in place of the original one. The solution, the namespaces and the executable (`RePlays.exe`) still have the original name.

## Technology Stack

Playreel is powered by C# (.NET 8) and Typescript (React). Typescript is used for the interface (frontend), while C# is the core of the program (backend).

The interface is displayed using Microsoft Edge WebView2 on Windows, and WebKit2GTK on Linux.

Recording functionality is currently powered using libobs, thanks to the [OBS](https://obsproject.com/) Project!

## End Notes

RePlays came together in homage to [Plays.tv](https://en.wikipedia.org/wiki/Plays.tv).

This software is not sponsored by or affiliated with Plays.tv or its affiliates.

Playreel is licensed under the terms of the [GNU General Public License, version 3](LICENSE), the license of RePlays.

The interface uses the [Archivo](https://github.com/Omnibus-Type/Archivo) font, licensed under the SIL Open Font License 1.1. Its text goes with every build, in `ClientApp/build/licenses`.
