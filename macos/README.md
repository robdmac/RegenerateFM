# FM26 on macOS

The FM26 plugin is the same DLL on macOS. What differs is how BepInEx gets into the game, and five problems BepInEx 6 has with FM26 for Mac. This folder holds the fixes, and `make_installer.py` packs them into the installer's `FM26-macOS` folder, in `RegenerateFM-macOS.dmg`.

Checked on FM26 26.3.2 (Steam, universal `fm.app`) on an Apple M2 with macOS 26: the plugin loads and its build check passes, in 12 cold starts in a row; a career loads and stays up; on a player Overview, **Actions** ends with **Generate face** and a greyed-out **Update face**, and clicking the portrait opens the same two items. The plugin reads the player's ID from the header's data binding (2000091776 for the player tested). **Generate face**, and **Squad > Generate faces…**, open the key dialog; Cancel closes it and saves nothing. No key has been saved and no billed face made on macOS yet.

## What's in FM26-macOS

| File | What it is |
|---|---|
| `BepInEx/`, `dotnet/` | [BepInEx 6.0.0-be.789 Unity IL2CPP macOS x64](https://builds.bepinex.dev/projects/bepinex_be), pinned by SHA-256, without its `run_bepinex.sh` |
| `libdoorstop.dylib`, `.doorstop_version` | Doorstop 4.6.0, from BepInEx be.791 (pinned by SHA-256). be.789's Doorstop 4.5.0 can't read FM27's `UnityPlayer`, whose Mach-O uses chained fixups, so BepInEx never starts in FM27 |
| `BepInEx/core/libfunchook.dylib` | funchook 1.1.3 with `patches/funchook-rosetta.patch`, built by `build.py` |
| `BepInEx/core/Il2CppInterop.Runtime.dll`, `Il2CppInterop.Common.dll`, `Il2CppInterop.Generator.dll` | Il2CppInterop 1.5.3 (be.789's version) with `patches/il2cppinterop-macos.patch`, built by `build.py`. The Generator's part of the patch lets it make FM27's interop assemblies |
| `BepInEx/core/LibCpp2IL.dll` | LibCpp2IL from Cpp2IL commit 558ddd98 with `patches/libcpp2il-macho-fixups.patch`, built by `build.py`, so it can read FM27's `GameAssembly.dylib` |
| `BepInEx/core/BepInEx.Preloader.Core.dll` | be.789's, from BepInEx commit 6cea286 with `patches/bepinex-macos-platform.patch`, built by `build.py`, so BepInEx knows it is on macOS 15 and earlier (see below) |
| `BepInEx/config/BepInEx.cfg` | Only `[Detours] DetourProviderType = Funchook`; BepInEx adds the rest |
| `BepInEx/plugins/RegenerateFM/` | The plugin |
| `run_regeneratefm.sh` | The launcher, used as FM26's Steam launch option: `"<game folder>/run_regeneratefm.sh" %command%`. For Epic's FM26 the installer makes it the program Epic starts (Epic has no launch options) |
| `regeneratefm-progress`, `BepInEx/core/RegenerateFM.Start.dll` | FM26's progress window while BepInEx prepares it (first start, and first after an FM26 update), built by `native/fm26progress/build.py`, and the assembly Doorstop starts first, which copies BepInEx's log lines as they happen to `BepInEx/RegenerateFM.progress.log` for the window (BepInEx writes its own log only once it has finished), then starts BepInEx. The launcher starts the window; on an ordinary start it exits without showing anything |
| `clear-exception-ports` | `clear_exception_ports.c`, built by `build.py`. When Epic starts the launcher, FM26 would inherit the Epic Games Launcher's crash handler, and BepInEx's first start then hangs under Rosetta before FM26's window opens (checked 2026-10-29: two of two first starts through Epic hung, two of two with this helper didn't). The launcher starts FM26 through it, for Epic only |

Nothing inside `fm.app` changes, so SEGA's signature and notarisation stay intact. FM26's hardened runtime already allows what's needed: its entitlements include `allow-dyld-environment-variables` and `disable-library-validation`.

## The launcher

`run_regeneratefm.sh` starts the game with doorstop's environment, as BepInEx's own script does, but:

- **Rosetta 2.** BepInEx's macOS CoreCLR, Dobby and Cpp2IL are x86_64 only. BepInEx's script prefers arm64 on Apple Silicon, which starts FM26 natively and CoreCLR then can't load. The launcher runs `arch -x86_64`, and passes `DYLD_INSERT_LIBRARIES` and `DYLD_LIBRARY_PATH` with `-e` because `arch` is SIP-protected and drops `DYLD_*` variables.
- **Paths.** BepInEx looks for the game's data in `<game folder>/Data` and for `GameAssembly.dylib` in the game folder. The launcher makes a `Data` symlink to `fm.app/Contents/Resources/Data` and sets `BEPINEX_GAME_ASSEMBLY_PATH` to `fm.app/Contents/Frameworks/GameAssembly.dylib`. That must be the loaded file itself, not a copy: BepInEx resolves every Il2CppInterop `[DllImport("GameAssembly")]` to that path, and a second copy is an uninitialised il2cpp that crashes the game. Cpp2IL reads the universal binary directly.
- **Quarantine.** A ZIP downloaded with a browser leaves every file quarantined, and macOS won't load a quarantined dylib that isn't notarised: it shows "libdoorstop.dylib Not Opened" and FM26 waits behind the dialog. The launcher clears the quarantine flag from `libdoorstop.dylib`, `dotnet` and `BepInEx` (never `fm.app`) before starting the game.
- **Crash log.** `BEPINEX_PRELOADER_LOG` puts BepInEx's start-up crash log in `BepInEx/preloader-error.log`; by default it goes beside the executable inside `fm.app`, which macOS doesn't allow.

## Telling macOS from Linux

On .NET, `Environment.OSVersion.Platform` is `Unix` on macOS, and BepInEx's `PlatformUtils.SetPlatform` takes `Unix` for Linux. The next check, meant for iOS, turns Linux into iOS (which includes macOS's flags) when `/System/Library/AccessibilityBundles` exists. macOS 26 has that folder, so BepInEx worked there by accident. macOS 15 doesn't: BepInEx stays on Linux, looks for the game's data beside the executable (`fm.app/Contents/MacOS`) rather than in the game folder, and stops before loading anything with `ArgumentNullException: Value cannot be null. (Parameter 'gameDataPath')` in `BepInEx/preloader-error.log` (DirectorFM issue 7; upstream, BepInEx issue 1441). `patches/bepinex-macos-platform.patch` asks the runtime (`RuntimeInformation.IsOSPlatform(OSPlatform.OSX)`) and, on macOS, skips the iOS check, so every macOS version gets plain macOS. Checked on macOS 26 (FM27 27.2.1): BepInEx reports macOS and both plugins load.

## Hooking under Rosetta: funchook instead of Dobby

BepInEx hooks `il2cpp_runtime_invoke` to start the chainloader. With Dobby, BepInEx's default, the hook is written to memory but never runs, and a second Dobby hook on the same page kills the game with SIGBUS. Dobby swaps a patched copy of the page into place rather than writing through `mprotect`, and Rosetta doesn't retranslate the code. A plain `mprotect` → write → `mprotect` patch works, on the original signed app too. funchook patches that way, and BepInEx already supports it through `DetourProviderType = Funchook`, but its macOS ZIP has no funchook library. `patches/funchook-rosetta.patch` adds three things, each behind a compile flag that `build.py` sets:

- **`FUNCHOOK_RESERVE_PAGES=256`.** BepInEx makes one funchook per hook, and each needs a trampoline page within ±2 GB of its target. By the time plugins load, nothing within 2 GB of `GameAssembly.dylib` is free, so later hooks (the plugin's Harmony patches, sometimes Il2CppInterop's own) failed with "Failed to allocate memory in unused regions" and the game aborted. The first allocation now reserves 256 pages near the game's code, and later hooks use them.
- **`FUNCHOOK_ATOMIC_PATCH`.** The 5-byte jump at a hooked function's start is written as one aligned 8-byte atomic store, so a thread running the function, or Rosetta translating it, never sees half a jump.
- **`FUNCHOOK_KEEP_PAGES_ON_DESTROY`.** BepInEx removes its `il2cpp_runtime_invoke` hook from inside that hook while other threads may still be in the trampoline, so trampoline pages are never unmapped.

## Il2CppInterop on macOS

`patches/il2cppinterop-macos.patch`, against Il2CppInterop 1.5.3 (`dbda1cb`):

- **Finding GameAssembly.** .NET 6's `Process.Modules` lists only the main executable on macOS, with a zero base address, so class injection (`ClassInjector`, which the plugin and BepInEx's Unity log hook use) failed with "Sequence contains no matching element". `GameAssemblyModule` asks dyld for `GameAssembly.dylib` and scans only its `__TEXT` segment for signatures; elsewhere it uses `Process.Modules` as before. `XrefScanMethodDb` uses it too.
- **`MetadataCache::GetTypeInfoFromTypeDefinitionIndex`.** Il2CppInterop finds this function by following calls from `il2cpp_image_get_class`. FM26's clang build pads functions with `nop`s, not `int3`, so the xref scanner ran past `Image::GetType`'s tail call into the next function, picked `MetadataCache::GetAssemblyTypeHandle` and hooked it with the wrong signature: the game crashed as soon as start-up finished. On macOS it now follows the tail calls (`Image::GetType` → `MetadataCache::GetTypeInfoFromHandle` → `GlobalMetadata::GetTypeInfoFromHandle` → `GetTypeInfoFromTypeDefinitionIndex`), with `XrefScannerLowLevel.TailCallTarget` and `FollowTailCalls`. In 26.3.2 that is offset `0x5ea0d0` of the x86_64 slice, which the disassembly confirms (the `index == -1` check and `s_TypeInfoTable[index]` lookup).

- **`Class::GetFieldDefaultValue`.** Il2CppInterop takes the last of `Field::StaticGetValueInternal`'s three calls. In this build that is `BlobReader::GetConstantValueFromBlob`, which the literal-field branch calls after `GetFieldDefaultValue(field, &type)`, so the hook took the wrong arguments and FM26 crashed as soon as a career's home screen opened, with or without RegenerateFM. On macOS it now takes the call made right after `lea rsi, [rbp-…]`, the out parameter (`XrefScannerLowLevel.CallWithStackAddressArgument`), and follows its thunk to the function (offset `0x5e9760`).

The other hooks found their targets: `GenericMethod::GetMethod`, `Class::FromIl2CppType` and `Class::FromName`. `Class::Init` uses the `mono_class_instance_size` substitute, with a warning in the log. Upstream Il2CppInterop already matches `GameAssembly.dylib` by name, but that doesn't help with .NET 6's module list.

## Building

On a Mac with git, CMake, Xcode's command-line tools and the .NET 8 SDK (Il2CppInterop's `global.json` asks for it):

```sh
python3 macos/build.py
```

It clones funchook, Il2CppInterop, Cpp2IL and BepInEx at their pinned commits, applies the patches and writes `libfunchook.dylib`, the Il2CppInterop DLLs, `LibCpp2IL.dll` and `BepInEx.Preloader.Core.dll` to `macos/build/`. `make_installer.py` then builds the `FM26-macOS` folder into the installer. The plugin itself builds as in [src/RegenerateFM.FM26/README.md](../src/RegenerateFM.FM26/README.md), with the .NET 10 SDK that the repository's `global.json` pins.

The patched libraries stay under their own licences: funchook is GPL-2.0-or-later with a linking exception, Il2CppInterop is LGPL-3.0. The patches and this build script are their modified source, and the release's `source` folder includes them.

## The installer

`installer/RegenerateFMInstaller.swift` is RegenerateFM Installer.app, which the release ships as `RegenerateFM-macOS.dmg`. For FM24 it carries the companion built for the Mac and runs its setup (see [src/RegenerateFM.Desktop/FM24/README.md](../src/RegenerateFM.Desktop/FM24/README.md#macos-apple-silicon)). For FM26 it carries the FM26-macOS folder in `Contents/Resources`, copies it beside `fm.app` (clearing quarantine from what it copies) and sets the Steam launch option the way the desktop program's `SteamLaunch` does, while Steam is closed. Uninstall takes the launch option out and removes the files; if other BepInEx plugins are installed it removes only RegenerateFM's. `tests/tools/test_macos_installer.py` runs it with `--cli` against a stand-in Steam folder and checks its launch options against the desktop program's `launch-option` command.

Build it, after the plugin, `build.py`, `native/fm24/build_macos.py` and `dotnet publish src/RegenerateFM.Desktop -c Release -r osx-arm64 -o dist/publish/osx-arm64`:

```sh
python3 macos/make_installer.py                          # signed with the Developer ID certificate
python3 macos/make_installer.py --notarize regeneratefm  # and notarised
python3 macos/make_installer.py --identity -             # ad hoc, for a local test
```

It signs every Mach-O file in the payload and the app with the hardened runtime and a timestamp, makes `dist/RegenerateFM-macOS.dmg` and signs it. `--notarize` needs a notarytool keychain profile, made once with `xcrun notarytool store-credentials regeneratefm --apple-id <email> --team-id <team>` and an app-specific password; it then submits the DMG, waits and staples the ticket. FM26's entitlements disable library validation, so the libraries load with RegenerateFM's signature in place of BepInEx's ad hoc ones.

## Graphics reload on macOS

FM26's `ResourcesSubsystem.EnumerateLocalAssetsComplete` takes an `AsyncOperationHandle` struct. Il2CppInterop's Harmony hook passes it with the Windows x64 calling convention, so on macOS (x64 System V, under Rosetta 2) a hook on it hands the game a broken handle: FM26 logs "Attempting to use an invalid operation handle" and never finishes the reload, and the new face appeared only after a restart. On macOS the plugin therefore doesn't hook it. FM26 calls `RegisterResourceLocator`, whose arguments are objects, for each file in the folder as the enumeration completes; when those calls have stopped for 250 ms, the plugin refreshes the panels. Windows and Proton keep the original hook.

Checked on 2026-10-18 through Steam's launch option, with a local stand-in for the image API (`ApiBaseUrl`, nothing billed): Generate new face and then Update face on a player, both shown in the game, with the reload taking 0.6 and 1.0 s.

## Not done yet

- The squad batch on macOS.
- The plugin DLL in a release is built once for both systems. The one tested here was built against be.789's macOS interop assemblies; the Windows release has been built against be.760's.
- Intel Macs (the launcher should work, since x86_64 is native there), other macOS versions and other FM26 builds.

The **FM26 Demo** for Mac (Steam app 3551360, 26.3.2 with its own binaries) works the same way: the installer sets it up, or copy the installer's `FM26-macOS` folder (in **RegenerateFM Installer.app > Show Package Contents > Contents/Resources**) into `Football Manager 26 Demo` and set its launch option (the path of its `run_regeneratefm.sh`, in quotes, then `%command%`). The launcher starts whichever executable `fm.app` names, and the plugin pins the Demo's hashes and saves faces in its user-data folder, `Football Manager 26 Demo`. Checked on 2026-10-21 with the image stand-in: BepInEx's first start, a 21-face First Team batch, and Generate and Update for a staff member. On another build the plugin turns its buttons off, but BepInEx and the hooks still load.
