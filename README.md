<p align="center">
  <img src="images/logo.png" alt="dnSpyCE logo" width="160">
</p>

<h1 align="center">dnSpyCE</h1>

<p align="center">
  English | <a href="README.zh-CN.md">简体中文</a>
</p>

<p align="center">
  <a href="https://github.com/dnSpyCE/dnSpyCE/releases"><img src="https://img.shields.io/github/v/release/dnSpyCE/dnSpyCE?label=release&amp;color=blue" alt="Latest release"></a>
  <a href="dnSpy/dnSpy/LicenseInfo/GPLv3.txt"><img src="https://img.shields.io/badge/license-GPLv3-blue.svg" alt="License: GPLv3"></a>
  <img src="https://img.shields.io/badge/platform-Windows-lightgrey.svg" alt="Platform: Windows">
  <img src="https://img.shields.io/badge/.NET-Framework%20%7C%20.NET-512BD4.svg" alt=".NET Framework and .NET">
  <a href="https://github.com/dnSpyCE/dnSpyCE/actions"><img src="https://github.com/dnSpyCE/dnSpyCE/workflows/GitHub%20CI/badge.svg" alt="Build status"></a>
  <a href="https://github.com/dnSpyCE/dnSpyCE/stargazers"><img src="https://img.shields.io/github/stars/dnSpyCE/dnSpyCE?style=social" alt="GitHub stars"></a>
</p>

**dnSpyCE (dnSpy Community Edition)** is a community-driven continuation of the well-known [dnSpy](https://github.com/dnSpy/dnSpy) project, which is a debugger and .NET assembly editor. You can use it to edit and debug assemblies even if you don't have any source code available.

It is forked from [dnSpyEx](https://github.com/dnSpyEx/dnSpy), carrying forward the legacy and spirit of both dnSpy and dnSpyEx.

*Made with love from dnSpy and dnSpyEx.* ❤️

> The version numbers of dnSpyCE Community Edition do not necessarily
> correspond to those of [dnSpy](https://github.com/dnSpy/dnSpy) or
> [dnSpyEx](https://github.com/dnSpyEx/dnSpy).
>
> Please do not report issues related to dnSpyCE to the
> [dnSpy](https://github.com/dnSpy/dnSpy) or
> [dnSpyEx](https://github.com/dnSpyEx/dnSpy) repositories. All issues
> related to dnSpyCE should be reported to this repository instead.

Main features:

- Debug .NET and Unity assemblies
- Edit .NET and Unity assemblies
- Light and dark themes

See below for more features.

![debug-animated](images/debug-animated.gif)

![edit-code-animated](images/edit-code-animated.gif)

## Binaries

Latest stable release: https://github.com/dnSpyCE/dnSpyCE/releases

If you like living on the edge you can use the latest "beta" builds from:

[![GitHub CI](https://github.com/dnSpyCE/dnSpyCE/workflows/GitHub%20CI/badge.svg)](https://github.com/dnSpyCE/dnSpyCE/actions)

## Building

```PS
git clone --recursive https://github.com/dnSpyCE/dnSpyCE.git
cd dnSpyCE
# or dotnet build
./build.ps1 -NoMsbuild
```

To debug Unity games, you need this repo too: https://github.com/dnSpyEx/dnSpy-Unity-mono

# Debugger

- Debug .NET Framework, .NET and Unity game assemblies, no source code required
- Set breakpoints and step into any assembly
- Locals, watch, autos windows
- Variables windows support saving variables (eg. decrypted byte arrays) to disk or view them in the hex editor (memory window)
- Object IDs
- Multiple processes can be debugged at the same time
- Break on module load
- Tracepoints and conditional breakpoints
- Export/import breakpoints and tracepoints
- Optional Just My Code (JMC) stepping filters for system libraries
- Call stack, threads, modules, processes windows
- Break on thrown exceptions (1st chance)
- Variables windows support evaluating C# / Visual Basic expressions
- Dynamic modules can be debugged (but not dynamic methods due to CLR limitations)
- Output window logs various debugging events, and it shows timestamps by default :)
- Assemblies that decrypt themselves at runtime can be debugged, dnSpyCE will use the in-memory image. You can also force dnSpyCE to always use in-memory images instead of disk files.
- Bypasses for common debugger detection techniques
- Public API, you can write an extension or use the C# Interactive window to control the debugger

# Assembly Editor

- All metadata can be edited
- Edit methods and classes in C# or Visual Basic with IntelliSense, no source code required
- Add new methods, classes or members in C# or Visual Basic
- IL editor for low-level IL method body editing
- Low-level metadata tables can be edited. This uses the hex editor internally.

# Hex Editor

- Click on an address in the decompiled code to go to its IL code in the hex editor
- The reverse of the above, press F12 in an IL body in the hex editor to go to the decompiled code or other high-level representation of the bits. It's great to find out which statement a patch modified.
- Highlights .NET metadata structures and PE structures
- Tooltips show more info about the selected .NET metadata / PE field
- Go to position, file, RVA
- Go to .NET metadata token, method body, #Blob / #Strings / #US heap offset or #GUID heap index
- Follow references (Ctrl+F12)

# Other

- BAML decompiler and disassembler
- Blue, light and dark themes (and a dark high contrast theme)
- Bookmarks
- C# Interactive window can be used to script dnSpyCE
- Search assemblies for classes, methods, strings, etc
- Analyze class and method usage, find callers, etc
- Multiple tabs and tab groups
- References are highlighted, use Tab / Shift+Tab to move to the next reference
- Go to the entry point and module initializer commands
- Go to metadata token or metadata row commands
- Code tooltips (C# and Visual Basic)
- Export to project

# List of other open source libraries used by dnSpyCE

- [ILSpy decompiler engine](https://github.com/icsharpcode/ILSpy) (C# and Visual Basic decompilers)
- [Roslyn](https://github.com/dotnet/roslyn) (C# and Visual Basic compilers)
- [dnlib](https://github.com/0xd4d/dnlib) (.NET metadata reader/writer which can also read obfuscated assemblies)
- [VS MEF](https://github.com/microsoft/vs-mef) (Faster MEF equals faster startup)
- [ClrMD](https://github.com/microsoft/clrmd) (Access to lower level debugging info not provided by the CorDebug API)
- [Iced](https://github.com/icedland/iced) (x86/x64 disassembler)
- [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) (JSON serializer & deserializer)
- [NuGet.Configuration](https://github.com/NuGet/NuGet.Client) (NuGet configuration file reader)

# Translating dnSpyCE

README translations: [English](README.md), [简体中文](README.zh-CN.md)

The dnSpyCE application UI has no translation plans at this time.

# Wiki

See the [Wiki](https://github.com/dnSpyCE/dnSpyCE/wiki) for build instructions and other documentation.

# License

Based on [dnSpy](https://github.com/dnSpy/dnSpy) and [dnSpyEx](https://github.com/dnSpyEx/dnSpy).

**dnSpy**  
Copyright (C) 2014-2020 [de4dot@gmail.com](mailto:de4dot@gmail.com)

**dnSpyEx modifications**  
Copyright (C) [elektrokilldev@protonmail.com](mailto:elektrokilldev@protonmail.com)

**dnSpyCE modifications**  
Copyright (C) 2026 [Anym0r2@iCloud.com](mailto:Anym0r2@iCloud.com)

Licensed under [GPLv3](https://www.gnu.org/licenses/gpl-3.0.html).

# [dnSpyCredits](dnSpy/dnSpy/LicenseInfo/CREDITS.txt)
