# Lightspeed

A Windows productivity suite for screen-reader users: a launcher shell hosting a set of programs - file browsing, text editing, media playback, reference lookup - in one window, under one focus model and one speech stream.

It is built on [SRUI](https://github.com/CalmComputers/SRUI), which provides the accessible widget tree, focus, dialogs, shortcuts, speech, and audio. This repository is almost entirely product code; the platform layer lives there.

## 1. What you need

* Windows on x64, or macOS on Apple silicon or Intel (section 5).
* The .NET 10 SDK.
* A screen reader. Speech goes to whichever is running, or to Windows' own voices.
* To build SRUI's native libraries: Visual Studio 2022 Build Tools with the C++ tools and clang-cl, a Windows 10 or 11 SDK, and cmake and ninja. The script looks for cmake and ninja in an MSYS2 clang64 installation (`C:\msys64\clang64\bin`); the comment at the top of `native/build-native.ps1` lists the environment variables that point it elsewhere.

## 2. Building

SRUI must be in a folder named `srui` beside this one:

```
git clone https://github.com/CalmComputers/SRUI srui
git clone https://github.com/CalmComputers/lscs lscs
cd srui
.\native\build-native.ps1
cd ..\lscs
```

The native libraries need building once, and again when SRUI's native sources change.

## 3. Your signing key

Every program besides the shell's own screens is a signed package, and a shell installs one by itself only if it trusts the key that signed it. Out of the box it trusts CalmComputers' keys alone, and a Debug shell passes over anything else without saying so. So before your first build, make a key of your own:

```
dotnet run --project Tools\Pack -- keygen
```

It prints a line of base64. Add that line to `CalmComputersKeys` in `Core/PackageSigning.cs` in your checkout. The private half stays in Windows key storage on your machine.

## 4. Running

```
dotnet build Lightspeed.slnx
dotnet run --project Lightspeed
```

Build the solution first: building the `Lightspeed` project alone fails on a fresh clone, as the programs' packages have not been restored. After that, a running shell picks up each program you rebuild.

`dotnet test Lightspeed.slnx` runs the tests, which need no window and no native libraries. `dotnet publish Lightspeed` makes a self-contained `Lightspeed.exe` and a signed package of each program.

## 5. On macOS

Everything above holds, with these differences:

* SRUI's native libraries are built with `./native/build-native.sh` (Xcode's command line tools, cmake, ninja). The build picks `osx-arm64` or `osx-x64` for the machine it runs on.
* `keygen` writes the private key to `~/Library/Application Support/CalmComputers/Lightspeed/signing/<name>.pem`, readable by you alone, rather than to key storage: macOS asks before any program but the one that made a Keychain item reads it, and a build cannot answer.
* `Tools/make-mac-app.sh --install` builds Lightspeed.app and puts it in /Applications.
* VoiceOver speaks. Keys follow the Mac: a binding written Ctrl+S is Command+S, and the Terminal's Control letters are the Control key. The system-wide keys are Shift+Command+Option rather than Windows+Alt, since Control+Option is VoiceOver's; Quit Lightspeed is Command+Option+Q.
* The Terminal runs your login shell through `script(1)`, the Start menu search lists the Applications folders, and files open through Launch Services. The Windows menus and folder-handler settings are not offered.

## 6. Writing a program

`dotnet new install ./templates/lightspeed-program`, then `dotnet new lightspeed-program -n Timer --description "Countdowns and alarms"`. The project guide, `CLAUDE.md`, is the full description of the shell and the program contract; section 2 covers building and publishing.

## 7. Licence and contributing

GPL-3.0-only; see `LICENSE`. A program runs in the shell's process, so every Lightspeed program is GPL-3.0-only too. Issues are welcome and pull requests are not accepted; see `CONTRIBUTING.md`.
