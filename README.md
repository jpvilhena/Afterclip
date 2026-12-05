# Afterclip

Afterclip is a Windows 11 replay recorder. It captures one display or application
window while armed and saves the most recent footage as an H.264/AAC MP4.

## Windows x64 preview

Afterclip v0.1.1 runs on Windows 11 x64. Both downloads include the .NET
runtime and can run without installation.

- **Portable ZIP** — Extract the ZIP to a folder and launch `Afterclip.exe`.
  Keep the extracted files together.
- **Standalone EXE** — Launch `Afterclip-v0.1.1-win-x64.exe` directly. It
  extracts its bundled native dependencies to a local temporary cache.

Both downloads are unpackaged, so Windows can display its capture border.

## Build from source

Install the .NET 10 SDK and run these commands from the repository root.

```powershell
dotnet build -c Release
dotnet run --project src/Afterclip.App -c Release
```

Select a source and click **Arm**. Save from the settings window, the tray menu,
or **Ctrl+Shift+F10** by default. Choose **Edit hotkey**, hold the shortcut keys,
then release them all to apply the new shortcut. **Disarm** ends capture,
finishes any save in progress, and clears the in-memory replay. Closing the settings window hides it to the tray. Choose
**Exit** from the tray to stop capture and close the app. Sign-in arming is
opt-in. The clip folder defaults to **Videos\Afterclip**.

The tray icon shows a green dot while capture is armed. Successful exports
send a Windows notification naming the destination folder.

### Borderless capture and updates

Install the signed MSIX build and allow borderless capture when Windows asks
the first time you arm. Unpackaged builds, denied consent, and another app
requiring a border on the same source can leave the Windows indicator visible.

Afterclip checks GitHub Releases on startup. **Check for updates** runs the
same check on demand. When you approve an update, a packaged installation
stages the signed MSIX for the next launch. Unpackaged builds open the release
page after approval.

To build a release, point the packaging script at the Windows SDK folder
containing `makeappx.exe` and `signtool.exe`. Use a trusted code-signing
certificate in the current user's certificate store, keeping the same package
publisher across updates.

```powershell
.\packaging\Build-Msix.ps1 -Version 1.0.0 -SdkBin $sdkBin -CertificateThumbprint $thumbprint
```

The script writes to `src/Afterclip.App/bin/packages`. Publish the signed
`Afterclip-win-x64.msix` or `Afterclip-win-arm64.msix` as a release asset with
the corresponding version tag, for example `v1.0.0`.

To reproduce the preview downloads, run
`./packaging/Build-Portable.ps1 -Version 0.1.1 -OutputDirectory ./src/Afterclip.App/bin/releases`.

The default preset is 1080p30 hardware H.264. Use 720p30 for a smaller hardware
preset. If hardware encoding is unavailable, choose the provisional 720p15 CPU
preset. Preset dimensions are maxima and preserve the source aspect ratio.

## Capture and retention

- Windows Graphics Capture supplies Direct3D 11 surfaces. A one-frame handoff
  queue drops older frames under load. Media Foundation scales and converts on
  the GPU, then passes GPU surfaces to the hardware H.264 encoder. The explicit
  CPU preset reads back the converted frame. Static sources get sparse refresh
  frames to keep the replay timeline moving. There is no live preview.
- Display mode mixes WASAPI loopback from active render endpoints. Application
  mode requests loopback for the selected process and its child processes.
  The default microphone is optional and enabled on a fresh profile. The mixer
  clocks playback and microphone packets against the video timeline and encodes
  one stereo AAC track.
- The history choices are 15, 30, 60, and 120 seconds, budgeted at 160 MiB for the
  encoded replay and samples pinned by a save. The buffer retains the preceding
  IDR when space allows. Capture interruptions preserve the previous replay
  until a new decodable sequence starts.
- Export writes the selected samples directly to MP4 and publishes the file once
  the write finishes. Clip names use local save time, such as
  `Desktop_2026-12-04-17-27.mp4`, with a numeric suffix for collisions.
- The current replay method is encoded RAM. The recorder contract is shared by
  the settings and tray controls and provides the extension point for rolling
  disk segments and raw-frame retention.

## Performance checks

Run the benchmark host from the repository root. Presets `0`, `1`, and `2`
select 1080p30 hardware, 720p30 hardware, and 720p15 CPU respectively. The final
optional argument is a window title substring. Without it, the host captures
the primary display. It reports a capture-off interval, an armed interval, and
one save, including process CPU, peak private memory and working set, queue
drops, and export time.

```powershell
dotnet run --project tools/Afterclip.Bench -c Release -- 0 30 "$env:TEMP\AfterclipBench"
dotnet run --project tools/Afterclip.Bench -c Release -- 1 30 "$env:TEMP\AfterclipBench" "Window title"
```

Use the emitted process ID and phase timestamps to correlate Windows
`GPU Engine(*)\Utilization Percentage` counters for copy, video processing,
and video encode. For game testing, compare frame-time traces from the same
repeatable scene while capture is off, armed, and saving. For A/V sync, record
a flash paired with an audio pulse at the start and end of a longer run and
compare their decoded timestamps.

A short development run used Windows 11, a Ryzen 5 3600, and an RTX 3060 Ti.
Each off and armed phase lasted about eight seconds. CPU is a percentage of
one logical core and includes the benchmark host. GPU values are the maximum
sampled per-process video-encode counter. Copy counters rounded to 0.00% on
these samples and do not establish the absence of GPU copies.

| Workload and preset | CPU off / armed | Peak private RAM armed | Video encode peak | Queue drops armed | Export |
| --- | ---: | ---: | ---: | ---: | ---: |
| Quiet desktop, 1080p30 hardware | 3.5% / 7.3% | 119 MiB | 3.0% | 0 | 24 ms |
| Quiet desktop, 720p15 CPU | 2.9% / 8.1% | 162 MiB | 0.0% | 0 | 23 ms |
| Animated window, 720p30 hardware | 2.7% / 12.6% | 119 MiB | 6.4% | 0 | 26 ms |

These exports contained about eight seconds of footage. A separate 11-second
application-mode flash-and-pulse test matched nine events. The decoded audio
onsets followed their corresponding flashes by 7–33 ms, including the test
fixture's display and playback latency. The integrated-GPU
run, GPU-heavy game runs, long-run A/V drift, and full-history export timings
are outstanding.
