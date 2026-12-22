# NovaSense v2.0

A standalone, clean-room Windows wireless **DualSense** & **DualSense Edge** virtual-USB bridge and control center written in **C# / .NET 8** using the `usbip-win2` and `HidHide` kernel drivers.

Windows and games see real **High-Speed (480 Mbps) wired USB DualSense** controllers over Bluetooth — unlocking full 48 kHz 4-channel HD haptics, adaptive triggers, and built-in controller speakers wirelessly.

---

## Key Features

- **Up to 5 Simultaneous Wireless DualSense Controllers (`054C:0CE6` / `054C:0DF2`)**
  - Independent USB/IP slots (`1-1` through `1-5`, unique USB serials from each pad's Bluetooth MAC) and per-slot `HidHide` cloaking.
  - **Smart Multi-Pad Bluetooth Bandwidth Manager**: Automatically switches 3–5 concurrent pads to compact **206-byte `0x33` HD haptics packets** (62% less Bluetooth airtime vs. `0x39`) with staggered 4 ms phase scheduling and live kbps monitoring so up to 5 pads stay responsive on a single Bluetooth adapter.
- **Live Battery `%` System Tray Icon & ETA**
  - Dynamic 32×32 tray badge showing exact battery digits, color-coded bar, charging indicator, low-battery alert, and estimated remaining runtime.
- **Lightbar & Player-LED Studio**
  - **Solid RGB** + curated swatches, **Battery Gradient**, **Breathing**, **Rainbow Wave**, **Audio / Haptics Reactive**, **Player Slot Colors (P1–P5)**, firmware-safe symmetrical **Player LED Battery Bar** (`1–5` LEDs compatible with DualSense firmware `0282+`), and **Yield to Game / Mod Lightbar**.
- **Adaptive Trigger Studio & Stick Calibration**
  - Hardware `L2 / R2` force-feedback presets (*Off*, *Hair Trigger*, *Rigid Resistance*, *Weapon Breakpoint*, *Machine Gun Pulse*, *Bow Tension*, *Vibration*) with **Yield to Native Game Triggers** and live **Test Triggers** pulse.
  - Per-stick **Deadzone**, **Anti-Deadzone**, and **Response Curves** (*Linear*, *Precision*, *Dynamic*).
- **Laptop Touchpad-to-Mouse & 6-Axis Gyro Aiming**
  - 1-finger cursor acceleration, tap-to-click, double-tap-and-hold drag, 2-finger tap right-click, 2-finger smooth vertical/horizontal scrolling, physical right-zone right-click, and **`Mute + Touchpad Click`** toggle chord.
  - Smooth sub-pixel **Gyro-to-Mouse** aiming activated via *Hold L2*, *Touch Touchpad*, *Hold Mute*, or *Always On*.
- **Shortcuts, Idle Auto-Sleep & Windows Mic Sync**
  - **Bluetooth Idle Auto-Sleep** (`5–60 min`) and **`PS + Options` (hold 1.5s)** instant Bluetooth power-off (`IOCTL_BTH_DISCONNECT_DEVICE`).
  - **Windows Default Microphone Sync** wired directly to the DualSense Mute button and orange Mute LED (*Solid* or *Pulsing*).
  - **Couch Media Shortcuts**: `PS + D-Pad Up/Down` (Volume), `PS + D-Pad Left/Right` (Prev/Next Track), `PS + Cross` (Play/Pause), `PS + Create` (Screenshot).
- **Per-App Auto-Profiles & Live Diagnostics**
  - Automatic foreground `.exe` profile switching (e.g., auto-enable Trackpad Mouse in browsers, yield lightbar/triggers in games).
  - Real-time stick/deadzone, trigger, 2-finger touchpad XY, IMU gyro, stereo speaker & haptics VU visualizer, and built-in **Driver Health** checker.

---

## Quick Setup (New PC)

NovaSense itself is portable — no app installer is required. On a brand-new Windows 10/11 (x64) PC, run the included driver setup script once (fetches official signed installers directly from upstream GitHub/Microsoft releases):

```powershell
powershell -ExecutionPolicy Bypass -File .\setup-drivers.ps1
```

Then:
1. **Restart Windows once** so `usbip-win2` and `HidHide` finish loading.
2. Pair your DualSense controller(s) in **Windows Settings → Bluetooth & devices**.
3. Run `NovaSense.exe` (and optionally toggle **Start Automatically with Windows** in the Overview or tray menu).
4. Keep your regular speakers/headphones as Windows default audio — **leave `Speakers (DualSense Wireless Controller)` enabled and unmuted** so games can send HD haptic audio to it.

---

## Build from Source

```powershell
.\build.ps1
.\dist\NovaSense\NovaSense.exe
```

For a self-contained folder that includes the .NET 8 runtime:
```powershell
.\build.ps1 -SelfContained
```

Run unit tests only:
```powershell
dotnet test .\NovaSense.sln -c Release
```

## Settings & Logs
- Settings: `%APPDATA%\NovaSense\settings.json`
- Logs: `%LOCALAPPDATA%\NovaSense\novasense.log`
