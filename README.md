# Mod Configuration Menu (MCM)

Mod Configuration Menu is a script mod for The Sims 3 that adds **Mod Options** to the game's options menu. Players can adjust settings for supported mods and switch between profiles. The active profile applies to both new and existing games.

<img width="2559" height="1439" alt="Screenshot 2026-12-19 045325" src="https://github.com/user-attachments/assets/2808f002-c2dc-4d18-ab27-80a23c826f99" />



## Build Requirements

* Windows
* [Python](https://www.python.org/downloads/) 3.9 or newer
* .NET Framework 3.5 C# compiler, a Roslyn `csc`, or Mono `mcs`
* A local installation of The Sims 3 (Steam 1.67.2)

## User Requirements

* The Sims 3

## Building

Run the following command from the project root.

```bat
build.bat
```

The build locates The Sims 3, extracts the required game assemblies, compiles the source, and creates `build/output/MCM.package`.

If the build cannot find the game, specify the installation folder manually.

```bat
build.bat --game-dir "C:\Path\To\The Sims 3"
```

## Installation

Place `MCM.package` in `Documents/Electronic Arts/The Sims 3/Mods/Packages`.
