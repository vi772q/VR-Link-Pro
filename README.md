# VR Link Pro

An open-source Windows (.NET 8 WPF) companion launcher, telemetry monitor, and visual optimizer for **ALVR + SteamVR** on standalone headsets (designed and tested on **Meta Quest 3S** + **NVIDIA RTX 40-series** GPUs).

## Key Features
- **One-Click USB & Wi-Fi 6 LAN Launch:** Cleanly manages ALVR (`v20.14.1+`) and SteamVR lifecycle without manual config editing.
- **Hardware USB Link Speed Detection (`UsbSpeedDetector.cs`):** Uses Windows `IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX` to detect `USB 2.0 (480 Mbps)` vs `USB 3.x (5+ Gbps)` and automatically enforces safe bitrate ceilings.
- **Live Closed-Loop Telemetry (`AlvrTelemetryClient.cs`):** Connects directly to `driver_alvr_server.dll` on `127.0.0.1:8082` (`/api/events` + `/api/dashboard-request`) for real-time latency breakdown (`Encode / Network / Decode / Queue`), automatic `InsertIdr` recovery on packet loss, and zero-restart visual calibration.
- **Anti-Shimmer & Per-Eye Clarity Pipeline (`AlvrPresets.cs`):** Separates PC render resolution from headset encode resolution within XR2 Gen 2 decode limits, eliminates double-supersampling in SteamVR, disables radial-warp shimmer, and configures NVENC `P5 / FullResolution` + 10-bit Full-Range + Meta hardware `SuperSampling = Quality`.
- **A/B 60-Second Benchmark Runner (`AlvrBenchmarkRunner.cs`):** Applies presets safely with atomic `.tmp` writes + `.vrlink-preset.bak` automatic rollback, measures mean/p95 latencies, NVENC utilization (`nvidia-smi dmon`), and sanitized Wi-Fi link stats.
- **SteamVR Stability & Crash Protection:** Gracefully shuts down `vrmonitor`/`vrserver`, isolates `driver_alvr_server.dll` while idle to prevent `Steam.exe` `VRApplication_SteamWatchdog` unload crashes (`0xc0000005`), auto-heals `AttemptingInit` lockouts, and supports direct `/VR` game launching + non-Steam VR game manifests (`CustomGamesManager.cs`).
- **Crash-Safe System Hygiene:** Automatically saves and restores Windows Power Plans, Mobile Hotspot, and WLAN AutoConfig on exit or after an unexpected crash, and redacts serial numbers and IP addresses from logs.

## Requirements
- Windows 10 / 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (to build from source)
- [ALVR](https://github.com/alvr-org/ALVR) (`v20.14.1`+) and SteamVR

## Build from Source
```powershell
dotnet build VRLinkPro.csproj -c Release
```

## License
MIT License — see [LICENSE](LICENSE).
