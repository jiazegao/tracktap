# Third-party notices

TrackTap's own code is under the MIT License (see `LICENSE`). It uses the software below, each under its own license.

## Shipped with TrackTap

### LAME

- **What:** the MP3 encoder, as `libmp3lame.64.dll` (version 3.100), which sits beside `TrackTap.exe`.
- **License:** GNU Library General Public License, version 2 (LGPL).
- **Source:** https://lame.sourceforge.io/
- **How it's used:** TrackTap calls the unmodified DLL at run time. You can replace the file with your own build of LAME.
- **License text:** https://www.gnu.org/licenses/old-licenses/lgpl-2.0.html
- The DLL comes from the NAudio.Lame NuGet package (below). TrackTap uses none of that package's own code.

### TagLibSharp

- **What:** the library that writes the MP3s' ID3v2 tags, version 2.3.0.
- **License:** GNU Lesser General Public License, version 2.1 only (LGPL-2.1-only).
- **Source:** https://github.com/mono/taglib-sharp
- **Copyright:** (c) 2006–2007 Brian Nickel; (c) 2009–2020 other contributors.
- **How it's used:** unmodified. In the published build it is inside the single `TrackTap.exe`. TrackTap's source is public, so you can rebuild the app with a modified TagLibSharp.
- **License text:** https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

### NAudio.Lame

- **What:** the NuGet package that carries LAME's DLL.
- **License:** MIT.
- **Source:** https://github.com/Corey-M/NAudio.Lame
- **Copyright:** (c) 2013–2022 Corey Murtagh.

### .NET and WPF

- **What:** the .NET 10 runtime and Windows Presentation Foundation, which the published build contains.
- **License:** MIT.
- **Source:** https://github.com/dotnet/runtime and https://github.com/dotnet/wpf
- **Copyright:** (c) .NET Foundation and contributors.

### Microsoft's ApplicationLoopback sample

- **What:** the process-loopback capture code is ported from this sample.
- **License:** MIT.
- **Source:** https://github.com/microsoft/Windows-classic-samples (`Samples/ApplicationLoopback`)
- **Copyright:** (c) Microsoft Corporation.

## Used only for development

These aren't part of the app.

| Software | Used for | License |
|---|---|---|
| NAudio (https://github.com/naudio/NAudio) | The console host's test player | MIT |
| xUnit (https://github.com/xunit/xunit) | The unit tests | Apache-2.0 |
| coverlet (https://github.com/coverlet-coverage/coverlet) | Test coverage | MIT |
| Microsoft.NET.Test.Sdk (https://github.com/microsoft/vstest) | Running the tests | MIT |
| FFmpeg (https://ffmpeg.org/), if you install it | Encoding the test album and decoding MP3s in checks | LGPL or GPL, depending on the build |

## The metadata lookup

The optional lookup calls Apple's iTunes Search API (`itunes.apple.com`). No code from Apple is included. The API has its own terms of use, which are Apple's to set; the README says what the lookup sends.
