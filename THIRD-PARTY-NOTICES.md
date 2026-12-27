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

## ASM

Nexo's game compatibility agent uses [ASM 9.9.1](https://gitlab.ow2.org/asm/asm) (BSD-3-Clause, copyright 2000–2011 INRIA and France Telecom) to read and write Java class files. The license is in [asm-LICENSE.txt](Nexo.Core/LaunchAssets/asm-LICENSE.txt) and in the JAR. The build script pins the ASM source and relocates its package to avoid conflicts with game mods.

## LegacyFix

**LegacyFix 2.0-20260502**, copyright betacraftuk (GPL-3.0), runs in the JVM for early Minecraft versions. See the [corresponding source and build files](https://github.com/betacraftuk/legacyfix/tree/a102538b33d9bbcbdeec43cfbab96a70b0fc4a5c) or the [source archive](https://github.com/betacraftuk/legacyfix/archive/a102538b33d9bbcbdeec43cfbab96a70b0fc4a5c.zip).
