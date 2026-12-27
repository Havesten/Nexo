# Third-Party Notices

Nexo uses the following open-source libraries:

- **WPF (.NET 10 Windows Desktop)** (MIT License) — https://github.com/dotnet/wpf
- **CommunityToolkit.Mvvm** (MIT License) — https://github.com/CommunityToolkit/dotnet
- **CmlLib.Core** (MIT License) — https://github.com/CmlLib/CmlLib.Core
- **fNbt** (BSD-3-Clause) — https://github.com/mstefarov/fNbt
- **Microsoft.Extensions.*** (MIT License)
- **Microsoft.Data.Sqlite.Core** (MIT License) — Microsoft Corporation
- **SQLitePCLRaw.core** (Apache-2.0) — Copyright 2014-2025 SourceGear, LLC
- **SQLite3MC.PCLRaw** and **SQLite3 Multiple Ciphers** (MIT License) — Copyright (c) 2023-2026 Ulrich Telle, et al. SQLite is in the public domain.
- **Mesa Loader Windows** (Apache-2.0) — https://github.com/HMCL-dev/mesa-loader-windows

### MIT license for the SQLite dependencies listed above

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

## Launch tips

The bundled Chinese and English game tips are selected from the local community launcher's `Resources/hints` files. Launcher-specific announcements and links are omitted. Copyright 2025 PCL Community. See [Apache License 2.0](APACHE-2.0.txt) for the license terms.

## Version icons

The version selector uses the existing PCLCE block and loader images from this repository.
Minecraft and the respective loader names and artwork belong to their respective owners.

## Game compatibility helper

- **B Launcher agent 1.0.0** (MIT, copyright 2026 cubk), selected classes from [B Launcher](https://github.com/bi-software/b-launcher), including its relocated **ASM 9.11.1** (BSD-3-Clause). The two licenses are in `Nexo.Core/LaunchAssets/game-fix-LICENSE.txt` and the JAR. Nexo replaces the entry point and callback dispatcher. The adapter accepts only the local appearance, old keyboard input and logging protection options. Build instructions and the pinned upstream digest are in `scripts/GameFix/Build.ps1`.

## Unmodified Java launch helpers

The following programs run separately in the game JVM. Their license texts
are in the launcher resources and are extracted alongside each program when used.

- **Java Launch Wrapper 1.4.3**, copyright 2022 00ll00 (MIT), [source](https://github.com/00ll00/java_launch_wrapper/tree/v1.4).
- **LegacyFix 2.0-20260502**, copyright betacraftuk (GPL-3.0), [corresponding source and build files](https://github.com/betacraftuk/legacyfix/tree/a102538b33d9bbcbdeec43cfbab96a70b0fc4a5c), [source archive](https://github.com/betacraftuk/legacyfix/archive/a102538b33d9bbcbdeec43cfbab96a70b0fc4a5c.zip).
- **LWJGL Unsafe Agent**, copyright HMCL-dev (Apache-2.0), [source](https://github.com/HMCL-dev/lwjgl-unsafe-agent).
