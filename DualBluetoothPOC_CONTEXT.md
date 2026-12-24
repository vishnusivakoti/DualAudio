# Dual Bluetooth Audio Sharing — Project Context & Engineering Handoff

**Last updated:** 25 December 2026 (01:30 IST)  
**Project / proof of concept:** `DualBluetoothPOC`  
**Current focus:** Single Windows laptop → 2 Bluetooth headphones, preparing **Option 2 (product-grade `DualBT Virtual Speaker` WaveRT driver)**.  
**Status:** E4 live Process Loopback + `SpeakerSilencer` validated and pushed to GitHub (`https://github.com/vishnusivakoti/DualAudio`, `main`). Active-stream latency probe (`dotnet run -- probe`) verified `OnePlus Buds 4` reports `~165.3 ms` via `IAudioClock::GetPosition()` (`BeyondPad`) while `OPPO Enco Air3 Pro` reports only `~16.4 ms`. `VIRTUAL_DRIVER_PLAN.md` created; next step is installing VS 2022 + Windows SDK `26100` + WDK `26100` to build stock `SysVAD`.

---

## 1. Project Vision

Build a consumer application for smartphones and laptops that allows two or more Bluetooth headphones or earbuds to play the same audio from one source device simultaneously, so people can listen to music or watch a movie together.

The key differentiator is cross-brand and cross-platform audio sharing. Users should not need to buy matching headphones from the same manufacturer. Older or technically incompatible headphones may be excluded, but a recent Bluetooth version alone does not prove compatibility.

### Product goals

- At least two headphone sets connected directly to one laptop or phone.
- Shared listening for music, movies, video, games, and other eligible system audio.
- Cross-brand compatibility for supported headphones.
- Low and stable inter-headphone playback latency; initial engineering target: under `10 ms` (to be measured acoustically).
- Simple device detection, selection, connection status, independent volume, and shared playback controls.
- No extra transmitter, root access, or Internet connection for the sharing mechanism, wherever the platform permits.
- Eventual support for Windows, Android, macOS, and iOS; universal compatibility is a research goal, not a proven capability.

### Out of scope for the current POC

- No UI, installer, backend, cloud account, streaming integration, custom firmware, or phone app yet.
- **Decision on WebSockets (21 Dec 2026):** Not used for 1 laptop → 2 Bluetooth earbuds. Earbuds cannot run WebSocket clients, and routing local PCM over loopback WebSockets would add TCP/framing overhead, copies, and jitter without gaining earbud playback ACKs. In-memory `ConcurrentQueue<AudioPacket>` is strictly faster and simpler. WebSockets are only relevant later if adding an optional UI control channel or Wi-Fi streaming to other phones/browsers.

---

## 2. Current Architecture (Modular Decode-Once Packet Engine)

Rather than recreate Bluetooth radio transport, the POC uses Windows WASAPI shared mode to drive independent stereo A2DP render endpoints. Audio is **decoded once**, normalized/resampled **once** to `48 kHz` stereo float PCM, sliced into **immutable shared `AudioPacket` objects**, and pushed into independent per-device queues.

```text
  Audio source (selectable via appsettings.json or CLI):
   • File     → FileAudioSource (test.mp3, ramp 10→1000 ms)
   • Loopback → LoopbackAudioSource (WasapiLoopbackCapture)
   • Process  → ProcessLoopbackAudioSource (Win11 ActivateAudioInterfaceAsync)
                         │  (default: System excl. self PID — zero feedback)
                         ▼
               PacketEngine (single pipeline)
           IAudioSource → ToStereo (if mono)
            → WdlResamplingSampleProvider (48 kHz)
         Live: fixed 5 ms packets, 15 ms max buf
         File: pre-decode 10×10 ms, ramp 10→1000 ms
              (same immutable AudioPacket shared)
                ┌────────┴────────┐
                ▼                 ▼
         InsertEngine A    InsertEngine B
       (ConcurrentQueue + (ConcurrentQueue +
        independent Vol +  independent Vol +
        probe ACK + stats) probe ACK + stats)
                │                 │
          WasapiOut A       WasapiOut B
      (Live: 10 ms; File: 100 ms, Shared, event-sync)
                │                 │
       MediaTek BT (A2DP) MediaTek BT (A2DP)
                │                 │
          OnePlus Buds 4   OPPO Enco Air3 Pro

  SpeakerSilencer: saves Speaker (Realtek(R) Audio) % + Mute → sets 0%
                   during live Process mode → restores on Enter/Ctrl+C/exit
```

### Key architectural decisions

1. **Stereo A2DP filtering:** Device matching always excludes `"Hands-Free"` and `"Headset"` endpoints so the app never silently opens mono low-bandwidth HFP endpoints.
2. **Decode-once + single resample:** Resamples `44100 Hz → 48000 Hz` once using `WdlResamplingSampleProvider` instead of twice per earbud.
3. **Per-device volume in `InsertEngine`:** Volume scaling runs during each consumer's copy loop so both earbuds have independent volume while sharing the exact same decoded PCM packet objects.
4. **NAudio `WaveBuffer` safety:** `PacketQueueStream.Read()` uses plain element loops instead of `Array.Copy` / `Array.Clear` because `SampleToWaveProvider` aliases a `byte[]` as `float[]`, which otherwise throws `ArrayTypeMismatchException`.
5. **Pre-decode before probe:** Pre-decodes the first `100 ms` (`10 × 10 ms`) before running the `5 ms` probe/ACK so `Packet #1` enters both queues immediately after ACK (prevents missing a `10 ms` WASAPI tick).
6. **Software ACK scope (important limit):** Standard Classic Bluetooth A2DP earbuds do **not** send speaker-emission ACKs back to Windows apps. Our probe ACK aligns **host/WASAPI refill timing**—not post-WASAPI Bluetooth radio, jitter-buffer, or earbud DSP latency.
7. **Duration-based back-pressure:** `PacketEngine` caps queued audio by duration (`MaxBufferMs = 2500 ms`), not packet count, so ramping to `1000 ms` packets never piles up huge buffers. (One `1000 ms` packet enqueued just below `2500 ms` temporarily raises buffer to `~3480 ms`.)
8. **External JSON config (`appsettings.json`):** Zero hardcoded device names, volumes, delays, or packet-ladder values in C# code; uses built-in `System.Text.Json` (no extra NuGet packages).

### Technology stack

| Technology | Purpose |
|---|---|
| C# / .NET 10 (`net10.0`) | Windows console POC |
| NAudio 2.2.1 | Endpoint enumeration, MP3 decoding, resampling (`WdlResamplingSampleProvider`), WASAPI playback |
| `System.Text.Json` | Load and validate `appsettings.json` |
| Windows MMDevice / WASAPI shared mode | Drive independent stereo Bluetooth render endpoints (event-sync, `100 ms`) |
| `ConcurrentQueue<AudioPacket>` | Lock-free per-device packet queues sharing immutable decoded PCM |
| `CountdownEvent`, `ManualResetEventSlim`, `Stopwatch` | Synchronized startup barriers, software probe ACKs, and timing telemetry |

---

## 3. Verified Local Development Environment

- **OS:** Microsoft Windows 11 Home Insider Preview Single Language, **Build `26320`** (`10.0.26320`)
- **Bluetooth adapter:** `MediaTek Bluetooth Adapter` (`USB\VID_0489&PID_E0E0&MI_00`), Driver **`1.1037.0.433`** (dated `2024-06-06`)
- **.NET SDK:** `10.0.405` (Windows x64)
- **NuGet dependency:** `NAudio` `2.2.1`
- **IDE / Shell:** Visual Studio Code / PowerShell 5.1
- **Project directory:** `C:\Users\hp\Projects\DualBluetoothPOC`
- **Verified active audio endpoints (21 Dec 2026):**
  - **Device A:** `Headphones (OnePlus Buds 4)` (`LOCALMFG&0046`) — `48000 Hz, 32-bit, 2 ch (Extensible)`, `DefaultDevicePeriod: 10.00 ms`, `MinimumDevicePeriod: 3.00 ms`
  - **Device B:** `Headphones (OPPO Enco Air3 Pro)` (`VID&000102B0`) — `48000 Hz, 32-bit, 2 ch (Extensible)`, `DefaultDevicePeriod: 10.00 ms`, `MinimumDevicePeriod: 3.00 ms`
  - *(Note: both earbuds also expose `Hands-Free` render and `Headset` capture endpoints—excluded by `DeviceManager`.)*
  - **Built-in mic:** `Microphone Array (AMD Audio Device)` — `48000 Hz, 32-bit, 2 ch (IeeeFloat)`, Volume `83%`, unmuted (but heavily attenuated/processed in capture test—see E3.5).
- **Other paired Bluetooth devices on this laptop (available for future E6 testing):** `OnePlus Buds 3` (`VID&000102B0`), `boAt Stone 1010`, `boAt Stone Grenade`, `Stone 1200`, `Pebble Evolve`.
- **Note:** Different vendor/chipset identifiers (`LOCALMFG&0046` on OnePlus Buds 4 vs `VID&000102B0` on OPPO Enco Air3 Pro) may explain subtle codec/DSP latency differences.

### Current project structure

```text
DualBluetoothPOC/
├── .gitignore                    # Ignores bin/, obj/, *.wav, test.mp3
├── appsettings.json              # Runtime config (SourceMode, devices, live/file latencies, ramp)
├── AudioConfig.cs                # Typed config models + JSON loader + CLI overrides + validation
├── AudioPacket.cs                # Immutable shared PCM packet + silence/probe helper
├── DeviceManager.cs              # Stereo A2DP endpoint resolver (excludes Hands-Free/Headset) + diagnostics
├── DualBluetoothPOC.csproj       # .NET 10 project + NAudio 2.2.1 + copies appsettings.json to output
├── DualBluetoothPOC_CONTEXT.md   # This context/handoff document
├── FileAudioSource.cs            # IAudioSource wrapper for local audio files (test.mp3)
├── IAudioSource.cs               # Common source interface (File / Loopback / Process)
├── InsertEngine.cs               # Per-device queue, WasapiOut, volume, probe ACK, telemetry
├── LiveFloatRingBuffer.cs        # Thread-safe live PCM ring buffer (drop-oldest overflow, zero-pad empty)
├── LoopbackAudioSource.cs        # Endpoint loopback via WasapiLoopbackCapture (blocks output collision)
├── PacketEngine.cs               # Single-pass producer, 48 kHz resampler, live pacing & file ramp
├── ProcessLoopbackAudioSource.cs # Win11 ActivateAudioInterfaceAsync (system excl. self PID or single app)
├── Program.cs                    # Thin entry point; non-blocking Enter / Ctrl+C shutdown loop
├── SpeakerSilencer.cs            # Saves/zeros/restores Speaker volume & mute on Enter/Ctrl+C/ProcessExit
├── SyncCoordinator.cs            # Warm-up, probe/ACK alignment, auto ramp controller, live monitor
├── test.mp3                      # Local test audio (6.99 MB, 44.1 kHz, 32-bit float decoded, 2 ch)
├── bin/
└── obj/
```

**Git checkpoint:** Initialized Git repository; E3.8 modular baseline committed at `5b9610b`. Leftover `e35_capture.wav` deleted.

---

## 4. Experiments and Verified Results

### E1 — Windows concurrent playback (PASS)
Assigning two browsers to OnePlus and OPPO via Windows Volume mixer produced simultaneous audio on both earbuds. Proves this laptop/adapter/pair supports concurrent independent media output.

### E2.1 — Application-level endpoint enumeration (PASS)
`MMDeviceEnumerator` discovered active render endpoints programmatically (`Headphones (OnePlus Buds 4)`, `Speaker (Realtek(R) Audio)`, `Headphones (OPPO Enco Air3 Pro)`).

### E2.2 — Same MP3 through two headphones (PASS)
Two `AudioFileReader`s + two `WasapiOut`s played simultaneously in one process. User heard sync on 4/5 runs and a slight constant offset on 1/5 runs.

### E3.1 — Reverse sequential start order (PARTIAL / INCONCLUSIVE)
Input prompt for A/B order; empty input defaulted to A, so order was not cleanly controlled in transcripts.

### E3.2 — Coordinated parallel `Play()` calls (PASS mechanically, poor acoustic sync)
Two-thread barrier achieved mean `Play()` call delta `0.0063 ms` (max `0.029 ms`), yet OPPO audibly started ahead of OnePlus—proving `Play()` call timestamps do not capture downstream WASAPI/Bluetooth startup timing.

### E3.3 — Manual `OffsetSampleProvider` delay on OPPO (DISPROVED fixed `1 ms` guess)
Tested `delayMs = 0, 1, 2`. User reported: *"Sometimes even with 0 delay both are synchronizing and sometimes with 1 or 2 delay it's fixing the synchronization, so it is changing for every play."*
- **Conclusion:** Run-to-run startup variance (not a fixed `1 ms` lag) was dominating cold starts. A fixed offset cannot fix a moving startup phase.

### E3.4 — Endpoint diagnostics + `1.5 s` silence warm-up gate (PASS — improved consistency)
Added `Hands-Free` exclusion, `MixFormat` / period printing, and `GatedSampleProvider` (streams `1.5 s` silence before opening gate).
- Confirmed both earbuds share `48000 Hz / 10.00 ms DefaultDevicePeriod / 3.00 ms MinimumDevicePeriod`, while `test.mp3` is `44100 Hz`.
- Caught `First audio-read difference` jumping up to **`7.205 ms`** across 6 runs (inside the `10 ms` WASAPI period), flipping randomly between OPPO and OnePlus.
- With listening notes (4 runs):
  - Run 1: `0.746 ms` (OPPO read first) → **OPPO audibly first**
  - Run 2: `1.018 ms` (OnePlus read first) → **Synced**
  - Run 3: `0.025 ms` (OPPO read first) → **Synced**
  - Run 4: `0.001 ms` (OnePlus read first) → **Synced**
- **Conclusion:** `1.5 s` warm-up improved consistency (3/4 synced), and `read diff` alone (`0.746 ms` vs `1.018 ms`) did not explain Run 1.

### E3.5 — Dual-tone (`1000 Hz` / `3300 Hz`) automatic laptop-mic test (BLOCKED by mic processing)
Synthesized native `48 kHz` bursts (`1000 Hz` on OnePlus, `3300 Hz` non-harmonic on OPPO) and recorded via `Microphone Array (AMD Audio Device)`.
- User confirmed hearing **both** short beeps aloud.
- Raw inspection of `e35_capture.wav` showed the laptop mic signal was crushed to **`~1.7e-6` max (`~-115` to `-125 dBFS`)** with quiet floor **`~3e-9` (`-170 dBFS`)**—far below normal room noise (`-70` to `-50 dBFS`)—and the `15 ms` bursts appeared as steady low-level tones lasting >1 s (suspected AMD/Windows Audio enhancements or noise suppression).
- Hardcoded `1e-6f` RMS floor in the initial script also masked them as `-20 dB / NO SIGNAL` (fixed along with a 3-second live mic check before pivoting back to playback testing).
- **Conclusion:** Do **not** trust the `-125 dBFS` mic artifact for timing. Objective acoustic offset in **ms** remains **unmeasured**; use a **phone recording + Audacity** as the reliable fallback when ready.

### E3.6 — New `test.mp3` + two-thread barrier start + `1.5 s` warm-up (PASS)
Replaced `test.mp3` (now `6.99 MB`). Started both `WasapiOut`s together on two threads for `1.5 s` silence warm-up, then opened both gates together on those same two threads.
- **User result:** *"Working good."*

### E3.7 — Decode-once packetized fan-out + `5 ms` probe/ACK alignment (PASS)
Replaced duplicate MP3 readers with single `AudioFileReader` → single `48 kHz` resampler → `5 ms` probe packet + software ACK + automatic alignment silence → `10 ms` shared immutable packets fanned out to both queues.
- Initial run threw `ArrayTypeMismatchException` on `Array.Copy` inside `PacketConsumerProvider.Read()` (NAudio `WaveBuffer` aliasing). Fixed by replacing `Array.Copy` and `Array.Clear` with plain element loops.
- Verified across **6 clean runs**:
  - **Zero underflows** (`A=0, B=0`) across all 6 runs.
  - **Zero host clock drift over `85 s`** (`Consumed A = 4,086,720`, `B = 4,086,720` frames = `0.00 ms`).
  - **4/6 runs** had `Packet #1` diff under `1.4 ms` (`0.010`, `0.013`, `0.028`, `1.211`, `1.361 ms`).
  - Run 1 caught a missed `10 ms` tick: `2.391 ms (ACK) + 7.706 ms (Packet #1) = 10.097 ms`, caused by decoding `Packet #1` *after* ACK arrived.

### E3.8 — Modular refactor + `appsettings.json` + pre-decode + dynamic ramp to `1 s` (PASS)
Split into modular single-purpose files (`AudioConfig`, `DeviceManager`, `AudioPacket`, `PacketEngine`, `InsertEngine`, `SyncCoordinator`, thin `Program`), added pre-decoded startup (`10 × 10 ms` before probe), and enabled dynamic packet-size ramping (`10 → 50 → 200 → 500 → 1000 ms`, duration-capped at `2500 ms`).
- **Build:** `0` errors, `0` code warnings (`appsettings.json` copied to output directory).
- **Verified results (5 runs, user reported "Going goof" [good]):**

| Run | Duration | Probe ACK spread | Alignment trim | Packet #1 spread | Steady `Diff` | Underflows |
|---|---:|---:|---|---:|---|---:|
| 1 | `84.4 s` | `2.398 ms` (OPPO) | `+115 frames` OPPO | `1.171 ms` | `+2.40 / -7.60 ms` | `0, 0` |
| 2 | `38.2 s` | `0.009 ms` | `0 frames` | `0.028 ms` | **`0.00 ms`** | `0, 0` |
| 3 | `10.1 s` | `0.036 ms` | `+2 frames` OnePlus | `0.014 ms` | **`-0.04 ms`** | `0, 0` |
| 4 | `24.1 s` | `0.866 ms` | `+42 frames` OPPO | `1.176 ms` | `+0.88 / -9.13 ms` | `0, 0` |
| 5 | `10.1 s` | `2.908 ms` | `+140 frames` OPPO | `3.010 ms` | `+2.92 / -7.08 ms` | `0, 0` |

- **Key observations:**
  - Pre-decoding eliminated the old `7.7 ms` missed-tick spike (`Packet #1 spread` stayed `0.014–3.010 ms`).
  - Steady `Diff` matched the exact inserted alignment frame count (`115 frames = 2.40 ms`, `42 frames = 0.88 ms`, `140 frames = 2.92 ms`, `2 frames = 0.04 ms`), toggling by `10.00 ms` only due to WASAPI's `10 ms` pull chunk.
  - Every run ramped smoothly `10 → 50 → 200 → 500 → 1000 ms` with **`0` underflows** and **zero measurable host drift**.

### E4.1 — Windows 11 Process Loopback (`excluding self PID`) initial run (PASS)
Added `IAudioSource` abstraction with `FileAudioSource`, `LoopbackAudioSource`, `ProcessLoopbackAudioSource` (using `ActivateAudioInterfaceAsync` + `IAgileObject` + `AudioClient`), `LiveFloatRingBuffer`, and CLI overrides (`dotnet run -- file | loopback [device] | process [name|system]`).
- **Initial live config:** `LivePacketSizeMs = 20`, `LiveMaxBufferMs = 200`, `WasapiLatencyMs = 100`.
- **Result (Brave + Netflix, `98 s` run):**
  - Windows 11 Process Loopback activated cleanly on Build `26320` on the very first run (`48000 Hz, 32-bit IEEE float, 2 ch`).
  - `Diff` held **`0.00 ms`** for nearly the entire `98 s` (`+10.00 ms` only on WASAPI chunk boundaries).
  - `UF` hit `4, 4` once at startup and never increased again for `98 s`.
  - **Findings:** Total delay vs. laptop speaker was **`~500 ms`** (`~210 ms` queue + `100 ms` `WasapiOut` + `~150–200 ms` BT A2DP). Audio also played aloud from `Speaker (Realtek(R) Audio)` simultaneously.

### E4.2 — Live latency reduction (`20/200/100 → 10/40/30 ms`) + speaker mute check (PASS)
- **Result (`112 s` Netflix run):**
  - `Buf(ms)` dropped from `210 ms` to **`20–30 ms`**.
  - `UF` stayed flat at **`2, 2`** for `94 s`, then climbed at `t = 96–112 s` (`UF: 11, 8`) as `Buf` slowly drained from `30–40 ms` → `10 ms` — **proving ~320 ppm clock drift** between Realtek's capture clock and the Bluetooth earbuds' render clocks.
- **Speaker silencing discovery on Build `26320`:**
  - Pressing hardware Mute key muted earbuds too in first quick test.
  - Dragging `Speaker (Realtek(R) Audio)` Volume slider down to **`0`** (Windows shows `× 0` on speaker icon) silenced the laptop speakers completely while **both earbuds kept playing cleanly**!

### E4.3 — `SpeakerSilencer` + ultra-low live config (`5/15/10 ms`) (PASS)
Added `SpeakerSilencer.cs` (saves exact speaker `%` and `Mute` state, sets volume to `0%` while live Process mode runs, restores on **Enter**, **`Ctrl+C`**, and **`ProcessExit`**) and replaced blocking `Console.ReadLine()` with a non-blocking key loop so `Ctrl+C` exits and restores immediately.
- Tightened live settings to `LivePacketSizeMs = 5`, `LiveMaxBufferMs = 15`, `LiveWasapiLatencyMs = 10` (matches `10.00 ms` `DefaultDevicePeriod`; producer poll sleep `1 ms`).
- **User-reported verified results (3–5 min Netflix/YouTube check):**
  - Total earbud delay vs. wired laptop speaker dropped from **`~500 ms` → `~100 ms`** (user confirmed `Speaker` stayed at `0%` and only raised it manually to measure delay).
  - **OnePlus vs. OPPO:** cleanly synced.
  - **Audio quality:** crackle-free.
  - **Speaker restore:** original `%` restored properly on exit.

### E4.4 — Active-stream Windows latency probe (`LatencyProbe.cs` / `dotnet run -- probe`) (PASS)
Measured `IAudioClient::GetStreamLatency()`, `DefaultDevicePeriod`, `CurrentPadding`, and `BeyondPad = (Written − AudioClock.GetPosition()) − CurrentPadding` over a 3-second active silent stream:
- **`Headphones (OnePlus Buds 4)`:** `Period = 10.00 ms`, `StreamLatency = 0.00 ms`, **`BeyondPad = 160.4 – 169.4 ms` (avg `165.3 ms`)** — supports Bluetooth AVDTP Delay Reporting.
- **`Headphones (OPPO Enco Air3 Pro)`:** `Period = 10.00 ms`, `StreamLatency = 0.00 ms`, **`BeyondPad = 13.7 – 19.7 ms` (avg `16.4 ms`)** — air/DSP lag is unreported.
- **`Speaker (Realtek(R) Audio)`:** `Period = 10.67 ms`, `StreamLatency = 0.00 ms`, **`BeyondPad = 13.4 – 20.6 ms` (avg `17.6 ms`)**.
- **Key driver design takeaway:** `DualBT Virtual Speaker` must offset **`KSAUDIO_PRESENTATION_POSITION`** (backing `IAudioClock::GetPosition()`), **not** rely solely on `GetStreamLatency()`, and run cleanly at `48 kHz / 10.00 ms`. Never blindly trust `< 40 ms` `BeyondPad` on Bluetooth devices.

---

## 5. Open Engineering Issues & Honest Caveats

1. **Exact acoustic offset (`< 10 ms` earbud-to-earbud) is still unmeasured.** Subjective sync is good across both file and live modes; phone recording + Audacity can quantify true ms offset later.
2. **Realtek capture clock vs. Bluetooth render clock drift (~320 ppm observed in E4.2):** On very long live sessions (minutes to hours) with a tight `15 ms` buffer, `Buf` can slowly drain and cause underflows (observed at `t = 96 s` in E4.2; not reported audibly in E4.3 check). A future **live drift keeper** (micro-silence insertion or slight adaptive resampling) will make multi-hour movies rock-solid.
3. **Classic Bluetooth A2DP hardware floor (`~100 ms` vs. wired speaker):** Cannot be reduced further in user-mode C#. For **browser video lip-sync** (Netflix/YouTube), browsers only auto-delay video when Windows reports the output device's true latency—solving this seamlessly for a consumer product requires a **virtual audio render driver** reporting `~100–200 ms` latency (whereas VLC already supports manual `J`/`K` sync offset).
4. **Speaker silencing quirk:** `SpeakerSilencer` sets `MasterVolumeLevelScalar = 0f` (verified on this Realtek driver + Build `26320`). Needs verification across other laptops/drivers; a virtual audio sink remains the universal fallback for production.
5. **Single laptop / single earbud pair:** Cross-brand testing (`OnePlus Buds 3`, `boAt`, `Pebble`) and other BT adapters (Intel/Realtek/Qualcomm) are still pending.
6. **File vs. live packet size trade-off:** File mode still ramps up to `1000 ms` packets (`MaxBufferMs = 2500 ms`); live mode uses fixed `5 ms` / `15 ms` max buffer / `10 ms` `WasapiOut`.

---

## 6. Current Configuration Reference (`appsettings.json`)

```json
{
  "SourceMode": "Process",
  "AudioFile": "test.mp3",
  "LoopbackDeviceName": "Speaker",
  "ProcessName": "system",
  "TargetSampleRate": 48000,
  "TargetChannels": 2,
  "Devices": [
    {
      "Name": "OnePlus Buds 4",
      "Label": "OnePlus",
      "Volume": 0.25,
      "ManualDelayMs": 0
    },
    {
      "Name": "OPPO Enco Air3 Pro",
      "Label": "OPPO",
      "Volume": 0.25,
      "ManualDelayMs": 0
    }
  ],
  "WasapiLatencyMs": 100,
  "WarmupMs": 1500,
  "ProbePacketMs": 5,
  "InitialPacketMs": 10,
  "PredecodePackets": 10,
  "PacketSizeLadderMs": [10, 50, 200, 500, 1000],
  "MaxBufferMs": 2500,
  "LivePacketSizeMs": 5,
  "LiveMaxBufferMs": 15,
  "LiveWasapiLatencyMs": 10,
  "AutoSilenceSpeaker": true,
  "MaxAutoAlignMs": 50.0,
  "SyncThresholdMs": 10.0,
  "ResyncDropMs": 20.0,
  "MonitorIntervalMs": 2000,
  "AckTimeoutMs": 2000,
  "AutoRampEnabled": true,
  "DynamicRampStepUpChecks": 1
}
```

### CLI mode overrides

```powershell
dotnet run                    # Uses appsettings.json (default: Process / system)
dotnet run -- process brave   # Capture Brave Browser only
dotnet run -- loopback        # Endpoint loopback (e.g., Speaker / VB-Cable)
dotnet run -- file            # Local test.mp3 with adaptive 10->1000 ms ramp
dotnet run -- probe           # Active-stream latency & BeyondPad probe
```

### Module responsibilities

- **`AudioConfig.cs`:** Strongly typed config loading (`System.Text.Json`), CLI overrides, and validation.
- **`DeviceManager.cs`:** Finds active stereo A2DP endpoints (`!Hands-Free && !Headset`) and prints `MixFormat`, periods, and config values.
- **`AudioPacket.cs`:** Immutable PCM packet model + `CreateSilence()` factory.
- **`IAudioSource.cs` / `FileAudioSource.cs` / `LoopbackAudioSource.cs` / `ProcessLoopbackAudioSource.cs` / `LiveFloatRingBuffer.cs`:** Pluggable audio source layer supporting local files, endpoint loopback (with feedback-loop guard), and Windows 11 Process Loopback (`INCLUDE` app tree or `EXCLUDE` self PID).
- **`PacketEngine.cs`:** Single-pass producer, optional mono→stereo and single `48 kHz` resampling, startup pre-decode, live real-time pacing, dynamic packet ladder (file mode), duration-based back-pressure, fan-out to all `InsertEngine`s.
- **`InsertEngine.cs`:** One device's `ConcurrentQueue<AudioPacket>`, `WasapiOut` (mode-aware latency), independent volume scaling, safe `WaveBuffer` copy loops, probe ACK signal/timestamp, and consumption/buffer/underflow telemetry.
- **`SpeakerSilencer.cs`:** Saves/zeros/restores `Speaker` endpoint volume `%` and `Mute` state across Enter, `Ctrl+C`, and `ProcessExit`.
- **`SyncCoordinator.cs`:** Generalized for **2+ devices**—runs synchronized warm-up, probe/ACK spread measurement, auto + manual delay injection relative to slowest ACK, packet ramp control (file mode), and live status logging.
- **`Program.cs`:** Thin orchestrator with non-blocking Enter / `Ctrl+C` shutdown.

---

## 7. Roadmap and Acceptance Criteria

| Stage | Status | Acceptance / remaining work |
|---|---|---|
| Product vision | Defined | Cross-brand, single-source, multi-headphone audio sharing |
| E1: Concurrent device playback | PASS | Both independent output endpoints audible concurrently |
| E2.1: Endpoint enumeration | PASS | Both stereo headphone endpoints discovered programmatically |
| E2.2: Dual MP3 playback | PASS | Same local music played by one process |
| E3.1: Reverse start order | Inconclusive | Superseded by later experiments |
| E3.2: Parallel startup | PASS (mech.) | Sub-ms `Play()` timestamps, audible delay remained |
| E3.3: Manual `0–2 ms` delay | Disproved | Startup offset varied run-to-run |
| E3.4: Warm-up + diagnostics | PASS | `48 kHz / 10 ms` verified; 3/4 runs synced |
| E3.5: Auto laptop-mic test | Blocked | Mic attenuated to `-125 dBFS`; retry via phone + Audacity later |
| E3.6: Two-thread warm-up (new MP3) | PASS | User reported "Working good" |
| E3.7: Decode-once packet + ACK | PASS | `0` underflows, `0.00 ms` drift over `85 s`, fixed `WaveBuffer` bug |
| E3.8: Modular engine + config + ramp | PASS | 5/5 clean runs, `0` underflows, ramped `10 → 1000 ms` (git `5b9610b`) |
| E3.10: Objective acoustic sync | Pending | Phone recording + Audacity click gap (true ms offset) |
| **E4: System / app audio capture** | **PASS** | Win11 Process Loopback (Brave/Netflix), `SpeakerSilencer` auto-restore, **`~500 ms → ~100 ms`** delay, clean sync & crackle-free |
| E4.4: Live clock-drift keeper | Pending | Handle ~320 ppm Realtek-vs-BT drift over multi-hour sessions |
| E5: Movies / lip-sync (driver/VLC) | **Next** | VLC `J`/`K` test; evaluate virtual audio driver reporting A2DP latency for browsers |
| E6: Device compatibility | Pending | Test `OnePlus Buds 3`, `boAt`, `Pebble`, 3-device fan-out, and other BT adapters |
| E7: Android POC | Pending | Validate mobile routing feasibility |
| E8: macOS / iOS evaluation | Pending | Identify platform capabilities and limits |
| Product UI & packaging | Pending | Build only after core engine + E5/E6 validation |

---

## 8. Handoff Instructions

Continue focused on **1 laptop → 2 Bluetooth devices**. Do **not** revisit WebSockets unless the user explicitly expands scope to Wi-Fi/multi-host streaming or a web UI control panel.

Best immediate next steps:
1. **E6 early check (fast):** Swap one earbud in `appsettings.json` for `OnePlus Buds 3` or a `boAt`/`Pebble` speaker (or add a 3rd entry to test 3-device fan-out!) and tune `ManualDelayMs` if needed.
2. **E4.4 live clock-drift keeper:** Monitor `BufferedFrames` trend over 15–30 minutes and add gentle drift correction so live sessions never underflow from the ~320 ppm Realtek-vs-BT clock mismatch.
3. **E5 movie lip-sync:** Verify perfect lip-sync in **VLC** (`J` / `K` offset ~`-100 ms`), and evaluate whether to prototype a signed virtual audio render driver (which silences speakers natively without volume tricks *and* reports A2DP latency so Netflix/YouTube auto-delay video).
4. **Objective `< 10 ms` earbud-to-earbud check:** Phone recording + Audacity click test whenever ready.

Always keep a clear distinction between (a) confirmed measurements/behavior on this laptop, (b) inferred causes, and (c) untested proposals. Remember the user prefers concise explanations, incremental experiments, and clean modular C# code.
