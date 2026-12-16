# PredatorSense features PredatorHelper didn't have

This maps the five PredatorSense features PredatorHelper lacked up to version 2.2.0: TrueHarmony, the In-Game Overlay, Quick
Cleanup, Live Update and Boot Logo Customization. For each one it covers how PredatorSense 5.0.1463 does it on a
PHN16-71 (BIOS V1.20), whether PredatorHelper can do the same safely, and roughly how much work that is.

The research ran on 2026-12-15 and 2026-12-16 using only reads: PredatorSense's unpacked Electron code, strings and
disassembly of Acer's services, Acer's own logs, read-only WMI queries and read-only DTS RPC calls. The one exception
is the TrueHarmony test, which changed the DTS preset and then restored it, with the user's OK. Nothing was written to
the firmware.

## Status

| Feature | Status |
|---|---|
| TrueHarmony | Done: a *Sound mode (DTS:X Ultra)* choice per scenario, applied when the scenario switches and read back afterwards. |
| In-Game Overlay | Done, with the FPS counter: Ctrl + Predator key, the tray menu or the Monitor window. Settings: corner, opacity, FPS on/off and the hotkey. |
| Quick Cleanup | Done: a card in the Monitor window. |
| Live Update | The read-only subset is done: model, BIOS version and date, and links to Acer's support site and Windows Update's optional updates. Nothing is installed. |
| Boot Logo | Skipped, for the reasons in [section 5](#5-boot-logo-customization). |

The sections below are the research as it was done, before the work.

## Summary

| Feature | What PredatorSense uses | Can PredatorHelper do it? | Size | Recommendation |
|---|---|---|---|---|
| TrueHarmony | DTS APO service over local RPC, through Xperi's `DtsApoAppWin32DLL.dll` | Yes. Setting, reading back and restoring a preset worked on the laptop without admin rights. | Small (1-2 days) | Implement |
| In-Game Overlay | A separate Chromium window (`SenseOverlay.exe`) fed by Acer's agent, plus an ETW FPS counter in Acer Service | Yes, natively: key, window and telemetry are mostly there already | Medium (window 1-2 days, FPS 2-3 days) | Implement in two steps (overlay first, FPS second) |
| Quick Cleanup | `AcerCCAgent.exe` deletes browser caches, `%LOCALAPPDATA%\Temp` and the Recycle Bin | Yes, it's plain file deletion | Small (about 1 day) | Implement, low priority, with care around junctions |
| Live Update | Acer Service asks Acer's private cloud API for a driver list and installs packages, including BIOS capsules | Only by impersonating Acer Service against a private API | Large, and risky | Skip installing. At most, link to Acer's support page. |
| Boot Logo | Copies a JPG/GIF to `\EFI\OEM\` on the EFI system partition; the firmware decodes it at boot | Technically easy, but the firmware parses the file before Windows starts | Small to build, can't be tested without reboots | Skip for now (needs a hardware test first) |

## How PredatorSense is wired

PredatorSense's UI is an Electron app in the Store package. It doesn't touch hardware itself. It talks to several
local Acer services:

- `AcerAgentService` on `127.0.0.1:46933`. Each request is `"ACER"` + a `uint32` request type + JSON, sometimes
  encrypted (`sendRequest` in `main/main.js`). The agent forwards hardware calls to `AcerHardwareService` over a named
  pipe. Both live in `DriverStore\FileRepository\predatorservice.inf_amd64_*`, and the `AASSvc` service
  (`AcerCentralService.exe`) starts both of them.
- `AcerService.exe` (service `AcerServiceSvc`) on `https://localhost:15152`, with JWT-authenticated
  `POST /<category>/<function>` calls (class `JTe` in `widgets/main/main.*.js`). It's a Node.js app packed with `pkg`
  and compiled to V8 bytecode. Only identifiers and log strings can be read; the module list is under
  `C:\snapshot\XSense-Service\dist\production\services\apis\` (`driver.js`, `etw.js`, `admin.js`, `info.js`, `util.js`).
- `AcerCCAgent.exe`, `AcerQAAgent.exe` and `AcerDIAgent.exe`, with AES-encrypted JSON packets.
- PredatorSense's own local server on `https://localhost:15150` (pages plus MQTT over `wss://localhost:15150/mqtt`),
  used by the overlay.

This doc doesn't copy any keys, certificates or JWT secrets that ship inside these binaries.

## 1. TrueHarmony (Scenario > Advanced)

### How PredatorSense does it

TrueHarmony is DTS:X processing. The presets are DTS "operating modes":

- PredatorSense's enum `DTS_SOUND_MODE` (`main/main.js`) is `MUSIC=0`, `MOVIE=1`, `VOICE=2`, `STRATEGY=3`, `RPG=4`,
  `SHOOTER=5`, `CUSTOM_AUDIO=6` and `AUTOMATIC=10`. The UI labels are Music, Movies, Voice, Strategy, RPG, Shooter,
  Custom Audio and Automatic.
- The UI shows the feature because `C:\ProgramData\OEM\PredatorSense\Models\Predator PHN16-71\Settings.json` has
  `"TrueHarmony": true`.
- Setting a preset sends `SOUND_MODE` as `{mode, function: "DTS"}` (`__packReq`) to AcerAgentService
  (`PSSocket::Set_Sound_Mode`). The agent forwards it over the pipe to AcerHardwareService (`kSvcCmdSetDTSSoundMode`,
  logged as `Input change sound mode: N`).
- AcerHardwareService loads `DtsApoAppWin32DLL.dll` from its own driver folder with `LoadLibraryEx` and calls
  `create_DtsApoInterface` (class `DtsApoAppLib::DTSAudioInterface`).
- The DLL is signed through Microsoft's hardware-compatibility program, reports Xperi as its company, and is 41 KB.
  It exports `create_DtsApoInterface` plus the `DtsRpcInterface` methods `InitializeConnection`, `GetOperatingMode`,
  `SetOperatingMode`, `GetApoExistsOnDefaultRenderEndpoint`, `TerminateConnection` and `Destroy`. It talks to
  `DtsApo4Service` (`C:\Windows\System32\DTS\PC\APO4x\DtsApo4Service.exe`) over RPC at
  `ncalrpc:DtsApoControllerRpcEndpoint`. The service names third-party clients itself
  (`RpcServer::RemoteEpOpen::3rd party RPC Connection`).
- Disassembly of the DLL exports shows the values pass straight through:
  - `SetOperatingMode(10)` turns on DTS's automatic content mode.
  - Any other value first turns automatic mode off, then sets that mode.
  - `GetOperatingMode` returns 10 while automatic mode is on, and 9 if the RPC call fails.
- `DtsApo4Service` keeps the state per audio endpoint under `HKLM\SOFTWARE\DTS\APO\{endpoint}`
  (`DtsApoCurrOpMode`, `ApoOpMode:APO4-<Music|Movie|Voice|Game1|Game2|Game3|Custom Audio|Off>/<speaker type>`). So
  the preset survives reboots without PredatorSense.
- By order, Strategy/RPG/Shooter are presumably DTS's Game1/Game2/Game3. DTS also has an "Off" mode, but
  PredatorSense never offers it, and its enum value wasn't confirmed.
- Scenarios also set a preset when TrueHarmony is on: `apvss.getTrueHarmony && audioMode.setDataWithoutScenario(...)`.
  The built-in Gaming profile uses Shooter and new profiles use Music.
- The UI warns that TrueHarmony only applies to the internal speakers and 3.5 mm outputs
  (`MUI_Reminder_DTS_Limitation`).

Measured on this laptop:

- **Read.** A call through the DLL from a non-elevated PowerShell returned `init=True mode=6 apoOnDefaultEndpoint=1`.
  That's Custom Audio, the same value Acer's hardware-service log shows for `kSvcCmdGetDTSSoundMode`.
- **Write.** On 2026-12-16, also non-elevated and with the user's OK:
  - `SetOperatingMode(0)` read back 0, `SetOperatingMode(10)` read back 10, and both held for 6 s.
  - Restoring 6 read back 6.
  - While Music was set, `DtsApoCurrOpMode` changed on two of the ten endpoint keys. The byte at offset 8 is the
    length of the stored mode name: 0x11 for "APO4-Custom Audio", 0x0A for "APO4-Music". Both keys went back to 0x11
    after the restore.
  - So the RPC endpoint accepts writes from a normal user, and the service writes each change to the registry itself.
  - Whether the sound audibly changed wasn't checked.

### Can PredatorHelper do it safely?

Yes. This is a user-level audio setting that the DTS:X Ultra app also changes. It doesn't touch firmware or Acer's
services, and it keeps working with AcerAgentService and AcerHardwareService stopped, as long as `DtsApo4Service`
runs.

There are two ways to reach the service:

1. **Load the same DLL** from `%SystemRoot%\System32\DriverStore\FileRepository\predatorservice.inf_amd64_*\` with a
   full path. Check its Authenticode signature, then call the exports with `NativeLibrary.GetExport`. The methods are
   `thiscall` on x64 (`this` in RCX, which the DLL barely uses). This is about 60 lines.
2. **Write our own RPC client.** This avoids loading third-party code, but needs the interface UUID and procedure
   numbers dug out of the DLL's MIDL stubs. Not worth it unless option 1 breaks.

Caveats:

- PredatorHelper lists `DtsApo4Service` under `OptionalThirdPartyServices`. If the user stops it, presets can't be
  changed, so the UI should grey the control out and say why.
- If Acer's `predatorservice` driver package is ever removed, the DLL goes with it. In that case, hide the feature.
- PredatorSense, the DTS:X Ultra app and PredatorHelper all write the same setting, so the last writer wins.
  PredatorHelper should read the value back after every write, as it does for the firmware switches.

### Work

- Core: an `IDtsAudioPresetController` (`TryGetMode`, `TrySetMode`, `IsAvailable`), a real implementation using the
  DLL, and a fake for tests.
- Config: a nullable `AudioPreset` per scenario (null means "don't touch") and an optional global default.
- ScenarioEngine: apply the preset on scenario switch, the same way PredatorSense does.
- UI: a "TrueHarmony" ComboBox in the scenario editor, with the speakers/3.5 mm note.
- Tests: config round-trip, engine applies and skips, and mapping of 9/10.

### Recommendation

**Implement.** The hardware test (set, read back, restore, for Music and Automatic) passed on 2026-12-16. Its script
and log are `dts-set-test.ps1` and `dts-set-test.log` in `C:\projects\predator-research\scripts`.

## 2. In-Game Overlay (Ctrl + Predator key)

### How PredatorSense does it

**The key.** `AcerHardwareService` has its own Raw Input window (`WindowsMessageLoop::WindowsInput`). For make code
0x75 (`Keyboard PredatorSense Key`, the same code PredatorHelper uses), `WindowsMessageLoop::SenseKeyPressed` (around
0x140017b80 in `AcerHardwareService.exe`) works like this:

- It reads `GetAsyncKeyState` for VK 0xA0-0xA5 (both Shifts, both Ctrls, both Alts) and logs
  `ctrl:%d shift:%d alt:%d keys:%d`.
- If Ctrl is held and it's the only one of those six keys down, it runs
  `C:\Program Files\PredatorSense\Prerequisites\PredatorSenseLauncher.exe /widget`.
- Otherwise it runs the launcher without arguments, which opens PredatorSense.
- The launcher (.NET) maps `/widget` to `C:\Program Files\PredatorSense\SenseOverlay\SenseOverlay.exe`.

**The window.** `SenseOverlay.exe` (namespace `OSDWidget`) is a .NET Framework 4.8 WPF app hosting CefSharp
(Chromium 113):

- It loads `https://localhost:15150/gamebar-widget` from PredatorSense's own local server, and `gamebar-settings` for
  its preferences window.
- It talks MQTT over `wss://localhost:15150/mqtt`.
- Its P/Invokes are `FindWindow`, `GetForegroundWindow`, `SetForegroundWindow`, `GetWindowText`, `SetWindowLong` and
  `DwmSetWindowAttribute`.
- `InputHookHelper.dll` installs low-level mouse and keyboard hooks (`SetWindowsHookEx`) for auto-hide and dragging.
- The position is kept in `user.config` (`Left`/`Top`).
- On suspend it writes a `ReLaunchWidget` flag under `Software\Acer\XSense` and exits, and PredatorSense restarts it
  on unlock.

There's no graphics hook or DLL injection. It's an ordinary topmost window, so it can't appear over exclusive-
fullscreen games.

**What it shows.** The default `gamebarSetting` is the scenario/mode, GPU, CPU, FPS, system RAM and fan speeds (with
a fan-control dial). Color, opacity and collapse can be configured.

**Where the numbers come from:**

- PredatorSense's main process polls AcerAgentService `getMonitorData` every `MonitorDataPeriod` seconds
  (`runPumpMonitorDataForOverlay`). That returns CPU clock, usage and temperature, GPU clock, usage and temperature,
  RAM, fan RPM and network up/down. It broadcasts the result as `UPDATE_OVERLAY_MONITOR_DATA`.
- FPS comes from Acer Service: the widget calls `etw.getFps(foregroundHwnd)` (`publishToOverlayFPSData`).
- Acer Service's native addon (`service_native.node`, extracted to `C:\Windows\Temp\pkg\<hash>\`) runs an ETW
  real-time session named `ULIC Monitor FPS`. It contains the provider GUIDs for Microsoft-Windows-DXGI and
  Microsoft-Windows-D3D9 (and no others checked: DxgKrnl, Win32k and DWM are absent). `getFps` is given the
  foreground window, so it reports that process's present rate. D3D9-12 games are covered, and Vulkan/OpenGL games
  most likely show no FPS.

In short, PredatorSense needs its UI process, its local web server, AcerAgentService, Acer Service and a Chromium
instance just to draw this window.

### Can PredatorHelper do it safely?

Yes. It's all user-mode and needs no firmware, and PredatorHelper already has most of the pieces:

- **Key.** `AppRuntimeHost.OnRawInputReceived` already matches the Predator key (`PredatorKeyMakeCode` 0x75). Add the
  same modifier rule as Acer: when Ctrl is the only modifier down, raise an overlay toggle instead of
  `PopupToggleRequested`. While AcerHardwareService runs it will also launch Acer's overlay, if PredatorSense is
  installed. Follow the Mode key rule: act only when Acer's handler isn't running, or document the double overlay.
- **Window.** Use a WPF window that is topmost, transparent, has no border and isn't activated on show, with
  `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`. Add `WS_EX_TRANSPARENT` when it's locked, so clicks pass through to the
  game. Re-assert topmost when the foreground window changes, because games often take it. Remember the position. As
  with Acer's overlay, it won't show over exclusive fullscreen.
- **Data.** Reuse the monitoring telemetry: mode, CPU/GPU temperature, usage and clock, RAM, fan RPM. Poll only while
  the overlay is visible. The idle-cost rule still applies: NVAPI wakes the dGPU, which is fine during a game but not
  when idle.
- **FPS.** Run an ETW real-time session from the elevated process:
  - Use P/Invoke `StartTrace`/`EnableTraceEx2`/`OpenTrace`/`ProcessTrace`, or the TraceEvent NuGet package.
  - Count Present events for the foreground window's PID per second.
  - Using Microsoft-Windows-DxgKrnl present events (as PresentMon does) would also cover Vulkan and OpenGL.
  - Give the session a fixed name, stop it on exit, and stop any leftover session with that name at startup. A
    crashed process leaves the session running, and Windows has a limited number of sessions.

### Work

- Hotkey rule and overlay window with existing telemetry: 1-2 days. Settings for which items show, opacity and
  position: another half day.
- ETW FPS counter: 2-3 days, plus testing with a DX11/DX12 game and a Vulkan game.
- Tests: the modifier rule (pure function over key states), the overlay view model, and the FPS counter's per-PID
  bucketing with synthetic events.

### Recommendation

**Implement**, in two steps: the overlay without FPS first, then FPS. There's no hardware risk. The test is just
running a game in borderless mode.

## 3. Quick Cleanup (Checkup tab)

### How PredatorSense does it

The UI sends `{Command: "QuickCleanup", Action: "Clean", BrowserCache, TemporaryFiles, RecycleBin}` (three booleans)
as an encrypted packet to the "CareCenter" websocket, which is `AcerCCAgent.exe` (service `AcerCCAgentSvis`),
through `sendQuickCleanup`. `QuickCleanup_Get` returns the sizes first. The settings dialog stores which boxes are
ticked (`QuickCleanupList`).

`AcerCCAgent.exe` does the work itself in `i3d::CleanJunkFilesExManager`, judging by the strings around 0x4ca000-0x4cd400:

- **Browser cache.** It only cleans browsers that are installed (it checks `DisplayName`/`Publisher` under the
  Uninstall keys).
  - Edge: `%LOCALAPPDATA%\Microsoft\Edge\User Data\Default\Cache`, or the `CachePath` policy under
    `Software\Microsoft\Edge`.
  - Chrome: `...\Google\Chrome\User Data\Default\Cache` and `\Media Cache`, or the `-disk-cache-dir=` from the
    `ChromeHTML\shell\open\command` handler.
  - Firefox: each profile's `cache2`, or `browser.cache.disk.parent_directory` from `prefs.js`.
  - The legacy `INetCache` folder (the `Cache` value under `User Shell Folders`).
  - Only the `Default` Chrome/Edge profile appears in the strings.
- **Temporary files.** `%LOCALAPPDATA%\Temp`, skipping files accessed within the last N days
  (`CheckAccessData: ... less then %d days`; N isn't in the strings).
- **Recycle Bin.** Sized and emptied with the shell functions (`Fail to query Recycle Bin size` /
  `Fail to clean Recycle Bin`).
- `taskkill.exe` also appears in the binary. Whether it closes browsers before cleaning wasn't traced.

"Advanced Cleanup" is a separate command:

- `CleanDisk` / `Search` takes `{Directories, SearchConditions: {FileSizeMB, LastAccessedDay}}`.
- `CleanDisk` / `Delete` takes `{SearchSession, FileIndex, ForceDelete}`.
- It skips `System Volume Information`, `MSOCache`, `Config.Msi` and `Recovery`.

### Can PredatorHelper do it safely?

Yes. It's ordinary file deletion, but PredatorHelper runs elevated, and that needs care:

- Only touch the logged-on user's own folders. The ONLOGON task runs as the same user, so the profile paths match.
- Never follow reparse points (junctions or symlinks) while recursing. An elevated process that deletes inside
  user-writable `%TEMP%` and follows a planted junction can delete anything.
- Skip a browser's cache while that browser runs. Skip files that are in use.
- Empty the Recycle Bin with `SHEmptyRecycleBin`, after a confirmation in PredatorHelper's own dialog.
- Show the sizes before deleting, as PredatorSense does.

### Work

- About 1 day: a `JunkCleaner` service (size and clean for each of the three groups, with a cancellation token), a
  "Quick Cleanup" section with three checkboxes and sizes, and tests against a temp directory tree that includes a
  junction.
- Advanced Cleanup (a large/old-file finder) is extra. It's better left to Windows Storage Sense.

### Recommendation

**Implement, low priority.** It isn't hardware-specific, and Windows Storage Sense already covers Temp and the
Recycle Bin. It's worth doing only for parity.

## 4. Live Update

### How PredatorSense does it

The Live Update page calls Acer Service's `driver` API (`getUpdateList`, `downloadItem`, `beginInstall`,
`installItem`, `endInstall`, `setCancelStatus`; `driver.service` in `widgets/main/main.*.js`). From the strings in
`driver.js` and Acer Service's own logs in `C:\ProgramData\OEM\AcerService\*.log`:

1. **Query.** `_getCloudDriverList` asks Acer's cloud API for the driver list for this model, authenticating as Acer
   Service, and gives up after 10 seconds.
2. **Filter.** Each item has `FILE_DESCRIPTION`, `FILE_VERSION`, `GPS_FILE_CATEGORY` (driver/BIOS), `GPS_FILE_TYPE`,
   `GPS_FILE_NAME`, `GPS_OS`, `CRITICAL_FLAG`, `UNIQUE_KEY` and `TOTAL_URL`. `driverParser` compares them with the
   installed drivers by hardware ID and version (`pnputil`). The DTS items (`XPERI DTS Utility`) are compared with the
   Store packages `DTSInc.DTSXUltra_t5j2fzbtdg37r` and `DTSInc.DTSSoundUnbound_t5j2fzbtdg37r`.
   - BIOS items are first downloaded to check their install type. They're shown only if the package is an `.inf`
     (a UEFI capsule). EXE-based BIOS flashers are hidden.
3. **Download.** It fetches `TOTAL_URL` (a zip) into `C:\ProgramData\OEM\AcerService\downloads`, extracts it and
   reads `Prepackage.xml` (`ModuleInfo`, `OptionVersion`, `HWIDs`, install command).
4. **Install, by type.** It runs `Install.cmd` elevated (`admin.elevatedRun`), installs UWP packages with
   PowerShell `Add-AppxPackage` (`.appxbundle`, `.msixbundle` or `.appx`), or for BIOS runs
   `pnputil /add-driver <inf> /install` (3010 means a reboot is needed; the firmware flashes the capsule on the next
   boot). Then it runs `pnputil /scan-devices`.

On this laptop, every check logged from December 2025 to December 2026 ended with an empty list, either because
nothing was newer or because the 10 s request timed out (December 2026). The items it compared were Audio, DPTF,
ISST, LAN (E3100G), ME, VGA (RTX 4050/4060/4070, UMA) and XPERI DTS.

The current BIOS is itself an INF capsule: `Acer Inc. System Firmware 1.20` from Insyde Software (`oem139.inf`).
Where it was installed from isn't recorded.

### Can PredatorHelper do it safely?

Not really:

- The list comes from a private, undocumented Acer API, and calling it means impersonating Acer Service.
- The install side runs vendor scripts elevated and stages BIOS capsules. A wrong or interrupted package can leave the
  machine unbootable, and this can't be tested without reboots.
- Windows Update can deliver firmware capsules and OEM drivers into the same driver store, without any of this.

### Work

Large if done fully: an API client, an HWID/version matcher, download and extraction, installers per type, cancel and
resume, and BIOS handling. A safe subset is small:

- Show the BIOS version and the date of the installed capsule (PredatorHelper already reads the BIOS identity).
- Add a "Check for driver updates" button that opens Acer's support page for the model, or Windows Update's
  optional-updates page.

### Recommendation

**Skip** the download/install part. If parity on the page matters, add the small read-only subset above.

## 5. Boot Logo Customization

### How PredatorSense does it

No firmware variable or flash write is involved. It's a file on the EFI system partition (ESP) that the firmware
reads during POST:

1. The UI only allows a JPG or GIF of at most 40 % of the screen's width and height (`limitSize = 0.4 × screen`).
   It also requires "System boot animation & sound" to be on (`MUI_BootLogoDisable`), which is
   `GetGamingMiscSetting(0x06)` in [firmware-switches.md](firmware-switches.md).
2. It sends `CUSTOM_BOOT_LOGO` with `imageSource` to AcerAgentService (`PSSocket::Set_Custom_BIOS_Logo`). The agent
   copies the image to `C:\ProgramData\oem\AcerAgentService\BIOSLogo\AcerLogo.jpg|gif`, and with `cmd /c copy` to
   `C:\Recovery\OEM\BiosAnimation\AcerLogo.jpg|gif`, which presumably lets a factory reset keep it.
3. AcerHardwareService `kSvcCmdApplyBIOSLogo` (logged as `Image format (gif = 0, jpg = 1)`) runs `copy_bios_logo`:
   - `GetLogoVolume` finds the ESP with `SELECT * FROM Win32_Volume Where Label='ESP'`.
   - It copies the file to `<ESP>\EFI\OEM\AcerLogo.jpg|gif` and deletes the other format.
   - Restore (`kSvcCmdRestoreBIOSLogo`, `del_bios_logo`) deletes both files.
4. If the result code is `"0"`, PredatorSense restarts the PC (`util.restartComputer()`).

On this laptop:

- The 200 MB FAT32 system volume has an empty label in `Win32_Volume`, not `ESP`.
- Acer's service logs `Customize POST Dir no exist` from `check_BIOS_Logo_Folder_exist` on every start.
- `get_bios_logo` returns error code 1.
- So Acer's own flow probably can't find the volume on this install. That wasn't tried.
- It's also unknown whether BIOS V1.20 actually reads `\EFI\OEM\AcerLogo.*`.

### Can PredatorHelper do it safely?

Writing the file is easy: open the ESP by its volume GUID path and copy one file. The risk is what happens next. The
firmware decodes the image before Windows starts.

The 2023 "LogoFAIL" research showed that the UEFI image parsers from the main firmware vendors, Insyde included, could
be crashed or exploited through exactly this kind of ESP logo file. This laptop's firmware capsule comes from Insyde.
Whether V1.20 has those fixes isn't known.

A bad file could hang POST. Recovering would mean deleting it from the ESP from WinRE or another boot medium. Testing
also means rebooting, and PredatorHelper's tests must never restart the machine.

### Work

Small to write (about 1 day): re-encode any input to a baseline JPEG within the size limit inside PredatorHelper,
copy it to the ESP, and add a restore button. Proving it works needs reboots the user does by hand.

### Recommendation

**Skip for now (needs a hardware test first).** If it's ever built:

- Only write images PredatorHelper has re-encoded itself.
- Keep a one-click restore.
- Test first with a manual copy, a reboot and a delete, done by the user, before any code ships.

## Tools used

The read-only helpers written for this are in `C:\projects\predator-research\scripts` (outside the repo):

- `dts-read.ps1` reads the DTS mode through `DtsApoAppWin32DLL.dll`. It changes nothing.
- `dts-set-test.ps1` sets Music, then Automatic, and restores the original mode in a `finally` block. It's the
  TrueHarmony hardware test; its output is `dts-set-test.log`.
- `mddump.ps1` dumps .NET types, P/Invokes and user strings with `System.Reflection.Metadata`. It was used on
  `SenseOverlay.exe`, `InputHookHelper.dll` and `PredatorSenseLauncher.exe`.
- `ctx.py` prints the context around a regex match in the large minified bundles.

The existing `strs.py`, `wref.py` and mingw `objdump` covered the native services.
