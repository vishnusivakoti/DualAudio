# DualBT Virtual Speaker — Windows Virtual Audio Driver Plan

**Status:** Phase 1 complete (`LatencyProbe.cs` verified); ready for Phase 2 (toolchain install).  
**Target:** Windows 11 (verified dev laptop: Build `26320`, `73.2 GB` free on `C:`).

---

## 1. Goal

Replace the `Speaker (Realtek(R) Audio)` + `SpeakerSilencer` workaround with a product-grade virtual audio render endpoint (**`DualBT Virtual Speaker`**) based on Microsoft's official open-source **SysVAD** WaveRT driver sample:

1. **Silent hardware sink natively** — no laptop speaker sound, no volume-`0%` hack.
2. **Automatic A/V lip-sync in ALL apps** — Netflix, YouTube, Brave, Chrome, Edge, VLC, and games automatically delay video frames to match Bluetooth A2DP latency.
3. **Exact `48 kHz / 10.00 ms` clock** — matches both earbuds' `DefaultDevicePeriod` (instead of Realtek's `10.67 ms` / `512-frame` period).
4. **Zero C# engine rewrite** — reuses our existing `LoopbackAudioSource.cs` first, then upgrades to optional IOCTL dynamic latency + direct shared-memory PCM later.

---

## 2. Ground-Truth Latency Mechanism (Verified on Build `26320`)

Measured with `dotnet run -- probe` (active 3-second silent stream per endpoint):

| Device | `DefaultDevicePeriod` | `StreamLatency` | `BeyondPad` (avg) | Range |
|---|---:|---:|---:|---:|
| **`Headphones (OnePlus Buds 4)`** | `10.00 ms` | `0.00 ms` | **`165.3 ms`** | `160.4 – 169.4 ms` |
| `Headphones (OPPO Enco Air3 Pro)` | `10.00 ms` | `0.00 ms` | `16.4 ms` | `13.7 – 19.7 ms` |
| `Speaker (Realtek(R) Audio)` | `10.67 ms` | `0.00 ms` | `17.6 ms` | `13.4 – 20.6 ms` |

**Critical implementation finding:**
- `IAudioClient::GetStreamLatency()` returned **`0.00 ms`** even on `OnePlus Buds 4`.
- Windows exposes real Bluetooth A2DP downstream delay through **`IAudioClock::GetPosition()`** — backed in a WaveRT kernel driver by **`KSAUDIO_PRESENTATION_POSITION` (`KSPROPERTY_AUDIO_PRESENTATION_POSITION`)**.
- Therefore, **`DualBT Virtual Speaker`** must offset its reported `u64Position` behind the DMA/write cursor by `L` frames (`L = reportedDelayMs * 48`, starting around `160–180 ms` for Classic BT A2DP), **in addition to** standard WaveRT latency reporting.

> **Important safety rule:** Never blindly trust a low Bluetooth `BeyondPad` value (`< 40 ms`, like `OPPO Enco Air3 Pro` at `16.4 ms`)—that means the earbud does not implement AVDTP Delay Reporting.

---

## 3. Architecture (Two-Step Driver Rollout)

### Step A — Minimal SysVAD Fork (fastest end-to-end lip-sync proof)
```text
Netflix / Brave / YouTube / VLC / Games
              │  renders 48 kHz stereo PCM
              │  reads IAudioClock::GetPosition() (offset by ~165 ms!)
              ▼
  DualBT Virtual Speaker (SysVAD WaveRT .sys)
    • 48 kHz, 32-bit float, 2 ch, 10.00 ms period
    • Silent sink (zero speaker output)
    • Reports configurable static latency (~165 ms initial)
              │
              ▼  WasapiLoopbackCapture (existing LoopbackAudioSource.cs)
  DualBluetoothPOC (C# — unchanged!)
    • PacketEngine → InsertEngine A, B, ...
              ├──► OnePlus Buds 4
              └──► OPPO Enco Air3 Pro
```

### Step B — Production Control Channel (after Step A passes Netflix lip-sync)
- Add a tiny IOCTL interface (`\\.\DualBTDriver`) so C# can dynamically push the target latency (e.g., `165 ms` for Classic A2DP, `35 ms` for future LE Audio earbuds) without reinstalling or rebooting.
- Optionally add a direct shared-memory PCM ring buffer (eliminates even `WasapiLoopbackCapture` overhead and clock skew).

---

## 4. Toolchain Installation (Verified `winget` IDs)

Disk space required: **~15–20 GB** (verified available: **`73.2 GB`** free on `C:`).

Run in **Administrator PowerShell**:

```powershell
# 1. Visual Studio 2022 Community with Desktop C++ + Windows 11 SDK + Spectre libs
winget install --id Microsoft.VisualStudio.2022.Community --exact --override "--wait --passive --add Microsoft.VisualStudio.Workload.NativeDesktop --add Microsoft.VisualStudio.Component.VC.Runtimes.x86.x64.Spectre --add Microsoft.VisualStudio.Component.Windows11SDK.26100 --includeRecommended"

# 2. Matching Windows Driver Kit (10.0.26100)
winget install --id Microsoft.WindowsWDK.10.0.26100 --exact

# 3. Clone Microsoft's official SysVAD reference driver (outside DualBluetoothPOC or in a sibling folder)
cd C:\Users\hp\Projects
git clone --depth 1 https://github.com/microsoft/Windows-driver-samples.git
```

*(Note: After WDK installs, make sure the "Windows Driver Kit" Visual Studio extension is enabled — VS 2022 prompts for this or installs it via the WDK setup wizard.)*

---

## 5. Dev Test Signing Mode (and Rollback)

Unsigned/self-signed drivers require **Test Signing Mode** during development (**Admin PowerShell**):

```powershell
# Enable (requires Secure Boot OFF in BIOS/UEFI on most laptops)
bcdedit /set testsigning on
# Reboot Windows after running this
```

**How to turn it off / clean rollback anytime:**
```powershell
bcdedit /set testsigning off
# Uninstall test driver from Device Manager -> Sound, video and game controllers
# Reboot Windows
```

*(For shipping to end users later, replace Test Signing with an EV/trusted code-signing certificate + Microsoft Partner Center hardware attestation signing / WHQL.)*

---

## 6. Phased Execution & Acceptance Criteria

| Phase | Action | Pass Criterion |
|---|---|---|
| **P1** | Add `LatencyProbe.cs` (`dotnet run -- probe`) | **DONE** — reproduces `OnePlus: ~165 ms`, `OPPO: ~16 ms`, `Speaker: ~18 ms` |
| **P2** | Install VS 2022 + SDK `26100` + WDK `26100` + clone `Windows-driver-samples` | `audio\sysvad` solution opens and builds `.sys/.inf/.cat` with 0 errors |
| **P3** | Rename sample endpoint to `DualBT Virtual Speaker`, install in Test Signing Mode | Appears in Windows Sound settings; zero speaker sound; `dotnet run -- loopback "DualBT Virtual Speaker"` plays both earbuds cleanly |
| **P4** | Offset `KSAUDIO_PRESENTATION_POSITION` by `L` ms (`~165 ms`) | `dotnet run -- probe` reports `BeyondPad ≈ 165 ms` on `DualBT Virtual Speaker`, **and** Netflix/YouTube actors' lips align with both earbuds automatically |
| **P5** | Add IOCTL dynamic latency setter + evaluate direct shared-memory PCM | C# engine updates reported latency live without driver reinstall |
