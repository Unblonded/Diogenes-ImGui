# Diogenes ImGui

A diagnosis program for Mercedes-Benz cars on Mac and Windows, for J2534 adapters like the Tactrix OpenPort 2.0. It is an ImGui front end for [CaesarSuite](https://github.com/jglim/CaesarSuite)'s Diogenes II.

Press **Start diagnosis** and it finds every control unit in the car, reads their faults and opens them. Everything is shown in plain English.

## Download

Get the latest build from the [Releases](../../releases/latest) page. No .NET install is needed.

### Mac

1. Download `DiogenesImGui-osx-arm64.zip` for an M-chip Mac (M1/M2/M3/M4), or `DiogenesImGui-osx-x64.zip` for an Intel Mac.
2. Unzip it and move `Diogenes.app` to Applications.
3. The app isn't notarized, so the first time right-click it and choose **Open**, then **Open** again. If macOS says it is damaged, run `xattr -dr com.apple.quarantine /Applications/Diogenes.app` in Terminal.
4. Install the driver for your adapter (see [Adapters on a Mac](#adapters-on-a-mac)). For a Tactrix OpenPort 2.0:
   ```
   brew install bisak/tap/openport-j2534
   ```
5. Take any microSD card out of the OpenPort, plug it into the Mac and the car, and switch the ignition on.
6. In Diogenes: pick **Tactrix OpenPort 2.0** at the top and press **Start diagnosis**.

### Windows

Download `DiogenesImGui-win-x86.zip`, unzip it, and run `DiogenesImGui.exe`. Keep `glfw3.dll` and `cimgui.dll` next to the exe.

### New releases

Every push to this branch is built by GitHub Actions and published as a release (`v1.3.<build number>`). To publish a specific version instead, push a tag: `git tag v2.0.0 && git push origin v2.0.0`.

## What it does

| Page | What it is for |
| --- | --- |
| **Quick test** | One click: finds all control units, reads their numbers and faults, and saves a report as a web page |
| **Faults** | All stored faults of the car, erasing them |
| **Live data** | Gauges and graphs of temperatures, pressures, speeds and more, can be recorded as CSV |
| **Activations** | Switch parts on with one button: open or close the trunk, lower or raise each air strut, lights, horn, washers, locks, gauge test, radiator fan, fuel pump |
| **Service** | When the next service is due, resetting it (with the oil used), undoing that, the service history, and teaching parts in after repairs |
| **7G-Tronic** | The 722.9 gearbox: fluid temperature and level check, gears, pressures, adaptation |
| **Control unit** | One control unit with its identification, faults, actual values, activations, procedures, coding and commands |
| **AMG menu** (Mac) | Pick a config for the AMG display in the IC204 instrument cluster and open [amg-menu](https://github.com/Unblonded/amg-menu), a separate app that writes it to the car |
| **Unit coding** | Read and change what a control unit is set up for. The old coding is saved first and can be put back |
| **Commands, Memory, Flash** | The tools of Diogenes II |

### With and without CBF files

No CBF file is needed to find the control units, read and erase faults, and see engine and gearbox readings (OBD-II and the 722.9's fluid temperature are built in).

Activations, service reset, coding, gearbox pressures and most values are only described in Mercedes' CBF files. Add the folder with yours in the settings: the right file for each control unit is then picked by itself, by its address and version. CBF and CFF files are Mercedes-Benz data and are not included.

### Activations

- Everything goes off again by itself, with **Stop**, or with the Esc key. It also goes off when the connection ends, because the control units take back control.
- They don't start when the engine reports that the car is moving.
- Anything that can trap someone (trunk, air suspension, seats, windows) asks every time and stops after 20 seconds at the latest (30 for teaching in the trunk lid). Never lower the suspension with someone under the car, or with the car on a jack or lift arms.
- Functions that change the odometer, the VIN or the immobilizer are not offered as buttons.

### What it can't do

Guided tests, wiring diagrams and repair instructions are Mercedes' own content. SCN coding and key functions need Mercedes' servers. Coding of the engine and the gearbox is read-only.

### Translation

German names are translated automatically: with the CBF's own English texts if it has them, otherwise offline with a built-in automotive dictionary, and refined with Google Translate in the background (can be turned off in the settings).

## Adapters on a Mac

J2534 drivers are Windows DLLs, so a Mac needs a native driver built for its CPU (arm64 on M chips):

- **Tactrix OpenPort 2.0** (recommended): the open source [openport-j2534](https://github.com/bisak/openport-j2534) driver supports Apple silicon and Intel Macs and needs no kernel extension.
  ```
  brew install bisak/tap/openport-j2534
  ```
  Plug the cable in, then choose **Look again** in the adapter list at the top. Diogenes finds it in `/opt/homebrew/lib` (or `/usr/local/lib`). Take any microSD card out of the cable first.
- **Macchina M2 / A0**: [Macchina-J2534](https://github.com/rnd-ash/Macchina-J2534) installs into `~/.passthru/`, which Diogenes reads.
- **Any other J2534 driver library**: choose **Add a driver file...** in the adapter list and pick its `.dylib`.

Drivers listed in `~/.passthru/*.json` (`NAME`, `FUNCTION_LIB`) are assumed to use 32-bit integers, as the Macchina driver does. Add `"LONG_SIZE": 8` to the JSON for a driver built with the C `unsigned long` (64-bit on a Mac). Drivers found in the Homebrew folder or added by hand use the C size.

Settings are kept in `~/Library/Application Support/DiogenesImGui`.

## Layout

| Folder | What |
| --- | --- |
| `DiogenesImGui/` | The new ImGui application |
| `Diogenes/` | The original WinForms Diogenes II, unchanged |
| `Caesar/`, `CaesarConnection/`, `Interpreter/`, `J2534-Sharp/` | Libraries from CaesarSuite (`v2` branch) |

## Building

Requires the .NET 8 SDK. The Windows app is 32-bit because J2534 adapter drivers on Windows usually are.

```
dotnet publish DiogenesImGui -c Release -r win-x86 --self-contained true -p:PublishSingleFile=true -o publish
```

Run `publish/DiogenesImGui.exe` and keep `glfw3.dll` and `cimgui.dll` next to it. `DiogenesImGui.exe --simulate` starts with a simulated car to try everything without a cable, `--demo` also opens a small made-up control unit to try coding.

On a Mac, `mac/build-app.sh` builds `publish-mac/Diogenes.app` for Apple silicon (`mac/build-app.sh osx-x64` for Intel), and `dotnet run --project DiogenesImGui -- --demo` runs it straight from the source.

## Status

Not yet tested with a real cable and car. Tested so far:

- all pages with the simulated car, using CBF files of nine control units
- scanning, the quick test, live reading, activations and the service reset through the J2534 code on an M-chip Mac, against a stand-in driver built with the openport-j2534 header, and earlier against the openport-j2534 driver with its cable simulator

Start with reading (quick test, live data) before you switch or change anything. Flashing is experimental, as in the original.

## License

MIT. Based on [CaesarSuite](https://github.com/jglim/CaesarSuite) by JinGen Lim, see `LICENSE`.
