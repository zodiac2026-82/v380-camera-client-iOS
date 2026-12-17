# V380 Camera Client (iPhone, Android & Local Bridge)

A local-first client for V380-compatible cameras. Local mode connects directly to the camera. The mobile apps also offer [experimental remote access](#remote-access-by-device-id).

---

## Highlights

- **Local mode**: Communicates directly with your cameras over the local network via TCP port 8800.
- **Standalone iPhone App** runs the shared camera client and web UI in C# on .NET 10 for iOS. [Download and sign the IPA](#iphone-build-and-installation).
- **Standalone Android App**: Runs independently on phone or tablet with **no computer required**. Built with modern .NET for Android (C#) using native `MediaCodec` hardware video decoding and Android Keystore AES-GCM credential encryption.
- **Local Desktop Bridge**: Lightweight Python/C# loopback service for PC browsers (`http://127.0.0.1:8080`) and home server deployments.
- **Full Camera Control**:
  - Low-latency live video streaming (~4–5 fps snapshot polling or continuous decoding).
  - Live audio listening (G.711 A-law decoded to 16-bit PCM WAV).
  - MicroSD card event playback with scrubbable timeline.
  - MP4 video clip export directly to your device storage via `MediaMuxer`.
  - Motion alarm configuration with interactive 6x8 cell detection grid read/write.
  - Physical night light and infrared toggle controls.
- **Mobile-First Responsive UI**: Fast, responsive web UI embedded directly in the Android app and installable as a Progressive Web App (PWA) on desktop.
- **Honest Capability Tracking**: Data-driven capability profiles. Untested features on specific camera firmwares remain explicitly labeled **"Not confirmed"** rather than assuming support.

---

## iPhone build and installation

Every push starts [Build unsigned iPhone IPA](.github/workflows/build-ios.yml) on a GitHub-hosted macOS runner. You can also run it manually from Actions. GitHub needs no Apple account, signing certificate, provisioning profile or signing secrets.

1. Open **Actions → Build unsigned iPhone IPA** and select the successful run for your commit.
2. Under **Artifacts**, download `V380Cameras-unsigned.ipa` directly.
3. Sign the IPA with your iPhone signing tool and install on an ARM64 iPhone running iOS 16 or newer. Keep the same signing identity and bundle ID across updates for access to the Keychain encryption key. The default bundle ID is `local.v380.cameras`.
4. Connect to the camera’s LAN and allow **Local Network** access. Add the camera using its local IP, numeric device ID and camera credentials. The client uses TCP port 8800. Start with Standard quality and verify that the picture updates. Try HD next.
5. Open **Recordings** and select a date according to the camera clock. Start with a short event, then try a longer event and seek across the first ten seconds to check multi-chunk playback.

The target is a solar-powered V380 Pro running hardware firmware `HwV380BE_WF_20201116` and software `AppV380BE_V1.1.6.5_20231130`. Compatibility with that unit is unverified. The camera must be awake and accepting LAN connections. There is no vendor cloud wake-up service. The camera list keeps live streams open for thumbnails, which can drain a solar camera. Background the app to stop live streams.

The [iOS project](ios/V380Cameras.csproj) links the Android project's C# protocol, session manager, HTTP server and SD retrieval loop, and packages the same `ui/` files for WKWebView. VideoToolbox decodes H.264 and HEVC for live pictures and SD playback. The iPhone app reads one preview at a time for visible recordings. Selecting a clip interrupts previews and streams pictures directly to the player at up to eight frames per second. Playback supports 8 kHz mono PCM16, G.711 A-law and IMA ADPCM. Use the speaker button beside the time to mute the recording. The spinner overlays the thumbnail or last decoded picture during loading and buffering. Pause releases the SD connection. Resume and seek request the selected camera time, so timing depends on the camera's keyframes. Info → Copy diagnostics includes first-picture timing, the selected event code and audio packet details.

**Save to iPhone** — Select a recording, tap **Save** and keep the Recordings tab open until the download finishes. Saving pauses playback and fetches the full clip (1–600 seconds) from the SD card. The MP4 preserves the camera video and encodes supported audio as AAC. Find completed downloads in **Files → On My iPhone → V380 Cameras**. Move them elsewhere before deleting the app. Cancel, switching clips or leaving the tab stops the download.

**Recording badges** — The SD index supplies one event byte per clip. The app uses the [TFV2 event mapping](https://github.com/cimplesid/v380-mac/blob/main/Sources/V380/Recordings.swift) for normal (1, blue clock), motion (2, blue arrows) and alarm (3, red siren). Other values appear by number. An alarm alone does not confirm a person was detected.

## Remote access by device ID

On iPhone or Android, open **Add camera → Connection → Remote via V380**. Enter the numeric ID and the camera's own username and unique password. Do not use a cloud account password. You can keep a separate local entry for the same camera. Each active entry streams while the app is open, including on cellular.

**Security and privacy.** This mode sends the device ID to V380's legacy HTTP directory and uses the returned relay for the camera login and media, even on Wi-Fi. The directory response is unauthenticated. An active network attacker could redirect the connection and recover camera credentials or see video. Use local mode if this is unacceptable. Local entries never fall back to the relay. No port forwarding, VPN or home server is required for relay mode.

To troubleshoot a connection, open **Info → Connection diagnostics**. Review the last failure and expand **Recent events**. **Copy diagnostics** copies a snapshot in chronological order. The history is held in memory for the current camera session and excludes camera names, addresses, device IDs, credentials and tickets.

This is a C# implementation of the device-ID flow described by [V380Decoder](https://github.com/PyanSofyan/V380Decoder), independent of the manufacturer's app and SDK. It uses the existing cloud login and session packet formats. It does not implement a separate solar wake-up command, account binding or P2P hole punching. Remote SD search and playback use the [relay-specific recording protocol](https://github.com/fleshmit/v380-SD-card-fetcher/blob/main/docs/PROTOCOL.md). Compatibility varies by firmware. Use local mode for alarm configuration if the relay closes the request. If HD frames arrive without a decoded picture for 15 seconds, the app tries Standard quality until the next session. Info shows the active quality.

To test, first confirm that the camera is awake and online. Disable phone Wi-Fi, allow cellular data and open the remote entry. Check for moving video, then try **Recordings** with a known event. See the camera's menu for the latest connection error. If a sleeping camera fails, repeat while awake. Run `dotnet run --project tests/Relay` for the offline protocol checks.

## Screenshots

| Original App (Aggressive Cloud Upsell) | Original App Controls Menu |
| :---: | :---: |
| <img src="images/original-app-cloud-storage-upsell.jpg" width="360" alt="Cloud Storage Upsell" /> | <img src="images/original-app-controls-menu.jpg" width="360" alt="Controls Menu" /> |

| MicroSD Event Playback List | Timeline & Event Playback |
| :---: | :---: |
| <img src="images/original-app-microsd-playback-list.jpg" width="360" alt="MicroSD Playback List" /> | <img src="images/original-app-microsd-playback-timeline.jpg" width="360" alt="Playback Timeline" /> |

| Night Vision Doorway Preview | Daytime MicroSD Playback |
| :---: | :---: |
| <img src="images/original-app-night-vision-live.jpg" width="360" alt="Night Vision Live" /> | <img src="images/original-app-microsd-playback-doorway-day.jpg" width="360" alt="Daytime Playback" /> |

---

## Architecture

The project is structured into two interoperable clients sharing the exact same frontend assets:

```
v380-camera-client/
├── android/V380Cameras/    # Standalone .NET for Android application
│   ├── App/                # Camera session, manager, keystore encryption, storage
│   ├── Core/               # Pure C# V380 TCP protocol implementation (port 8800)
│   ├── Http/               # In-process loopback HTTP servers (one per camera)
│   ├── Media/              # MediaCodec video decoder, Alaw audio, MediaMuxer MP4 exporter
│   ├── MainActivity.cs     # Android Activity hosting WebView & native JS bridge
│   └── V380Cameras.csproj  # Target net10.0-android, API 24-36, ARM64 & ARM32
├── ui/                     # Responsive HTML5/JS/CSS frontend (packaged into APK & desktop)
├── camera-manager.py       # Desktop loopback multi-camera manager (port 8080)
├── camera-web.py           # Desktop per-camera HTTP bridge
├── cameras.example.json    # Example configuration template
└── images/                 # App and protocol reference screenshots
```

### Standalone Android App Internals
1. **In-Process Protocol Client (`Core/`)**: Connects directly to the camera's TCP port 8800, handling the proprietary binary handshake, ticket authentication, and stream demuxing.
2. **Buffer-to-Buffer Video Pipeline (`Media/VideoDecoder.cs`)**: Decodes H.264 video using Android's native `MediaCodec` in buffer-to-buffer mode (`COLOR_FormatYUV420Flexible`). YUV frames are converted to NV21 and compressed via `YuvImage.CompressToJpeg`, avoiding buggy surface drivers on customized OEM Android ROMs.
3. **Hardware Keystore Protection (`App/SecretProtector.cs`)**: Passwords are encrypted with AES-256-GCM using a master key securely stored in the **Android Keystore** (`v380-camera-secrets`). Sensitive credentials are kept in app-private storage and never exposed to external storage or logs.
4. **Isolated Ephemeral Loopback Bridge (`Http/`)**: The app spins up in-process HTTP servers on loopback (`127.0.0.1`) for the manager and each camera, allowing the shared `ui/` frontend to function identically inside the Android `WebView` without modifications.
5. **Native Storage Integration (`MainActivity.cs`)**: Snapshots are saved to the device's gallery via `AndroidCameras.savePhoto()` JavaScript bridge, and downloaded MP4 clips are streamed into the public `Movies` / `Download` directories via the `MediaStore` API.

---

## Getting Started: Standalone Android App

### Prerequisites
- .NET 10 SDK with Android workload (`dotnet workload install android`)
- JDK 17 (set `JAVA_HOME`)
- Android SDK (API 24 or newer; build-tools 36.0.0+ recommended)

### Build & Install

You can build and deploy using the included PowerShell script:

```powershell
# Build signed Release APK
.\android\V380Cameras\build.ps1

# Build and automatically install to a USB-connected phone with ADB enabled:
.\android\V380Cameras\build.ps1 -Install
```

Or build manually via the .NET CLI:
```bash
dotnet build android/V380Cameras/V380Cameras.csproj -c Release
```
The output APK will be located at:
`android/V380Cameras/bin/Release/net10.0-android/local.v380.cameras-Signed.apk`

### First Launch on Phone
1. When launched, the app contains **no pre-seeded credentials**.
2. Tap **Add camera**.
3. Enter:
   - **Name**: e.g., "Front Door"
   - **IP Address**: Camera's local IP (e.g., `192.168.1.100`)
   - **Device ID**: Numeric ID printed on the camera label or sticker
   - **Username**: Camera user (typically `admin` or custom account)
   - **Password**: Your camera password
   - **Stream**: SD or HD
4. Tap **Save**. The camera card appears on your dashboard and immediately connects over your local Wi-Fi.

---

## Getting Started: Desktop Bridge

If you prefer running a local server on your PC or home server (e.g. Raspberry Pi / mini PC):

### Prerequisites
- Python 3.8+
- FFmpeg installed and available on `PATH`
- .NET runtime (for protocol decoder)

### Setup
1. Copy the example configuration:
   ```bash
   cp cameras.example.json cameras.local.json
   ```
2. Edit `cameras.local.json` with your camera IP, Device ID, and credentials.
3. Start the camera manager:
   ```bash
   python camera-manager.py
   ```
4. Open your browser and navigate to:
   ```
   http://127.0.0.1:8080
   ```
5. You can install the page as a Progressive Web App (PWA) via Chrome/Edge ("Install app" icon in the address bar).

---

## Protocol & Reverse-Engineering Insights

The V380 communication protocol uses proprietary binary framing over TCP port 8800:
- **Authentication**: A multi-step handshake exchanging a device ID, challenge nonces, and MD5-hashed credentials yielding a session ticket.
- **Framing**: Packets begin with a 4-byte magic header followed by opcode, sequence numbers, and payload length.
- **Video Stream**: Carried as raw H.264 Annex-B NAL units. Keyframes include SPS/PPS parameter sets.
- **Audio Stream**: G.711 A-law sampled at 8 kHz.
- **SD Card File Listing & Playback**: Event recordings are stored in a FAT filesystem on the camera's MicroSD card. Playback requests return variable-frame-rate video and IMA-ADPCM audio.
- **Alarm Registers**: Opcodes 321 (Read) and 322 (Write) read and write motion alarm configuration, including schedule windows and a 6×8 cell detection bitmap (48 bits).

---

## Security & Privacy Notice

- **Never publish credentials**: `cameras.local.json` and any local configuration files contain sensitive plaintext passwords and must never be committed to public repositories. `.gitignore` is pre-configured to exclude these files.
- **Local Network Scope**: The web servers in both the desktop version and the Android app bind strictly to `127.0.0.1` (loopback). They do not expose open ports to the broader LAN or WAN.

---

## License

This project is distributed under the [MIT License](LICENSE).

### Disclaimer
This is an independent open-source reverse-engineering project created for interoperability, local ownership, and privacy. It is **not** affiliated with, endorsed by, or associated with MacroVideo, V380, or any of their affiliates. All trademarks, service marks, and trade names are the property of their respective owners.

## V380 cloud diagnostics on iPhone

Open **V380 cloud diagnostics** on the camera dashboard. Enter your V380 Pro account credentials and the numeric ID of a camera you own or can access. The report compares today's camera SD index with the account inventory and recent cloud alarm history. **Account and live alarms** also attempts a 60-second MQTT subscription. Wait for the listening line before triggering a test event. Use **Copy** to copy the report. Credentials are used in memory for the run. The report omits account and camera identifiers, credentials, broker topics and raw payloads.

The experimental cloud requests are based on [HA-V380](https://github.com/AryanKedare/HA-V380/blob/main/custom_components/v380_cloud/account.py) and the MIT-licensed [ESP32 CCTV Bridge alarm tools](https://github.com/rakib-sikder/esp32-cctv-bridge/tree/main/cctv-vps). MQTT requires a trusted TLS certificate and an accepted subscription. If the broker rejects the diagnostic client ID, close V380 Pro and use **Live test with issued ID**. That option uses the ID exactly as issued and may briefly disconnect an existing live message session. Empty cloud history can coexist with a working live subscription. A test result applies to the account and camera tested.

An always-on Wi-Fi ESP32 could relay confirmed MQTT alarms to a push gateway if it can validate the broker certificate and refresh its session credentials. For lock-screen notifications bearing this app's identity, the gateway would send APNs messages and the iPhone app would need a push-enabled provisioning profile. Keep the APNs signing key on the gateway. A notification service with its own iOS app can be used to test event delivery before adding native push support.

## Camera battery and clock on iPhone

Open the camera’s **Info** tab. The live picture overlays the last battery percentage reported by the camera. A bolt appears when the camera reports charging. The overlay also works over the V380 relay when it forwards the battery report. **Read power status** uses the encrypted LAN settings channel to ask for battery percentage and charging state. Some firmware does not answer this query. The app marks charging as unknown until it receives a power state. The fork uses a separate LAN channel for explicit power queries and clock settings. Remote clock and power commands would need support for the vendor’s remote settings protocol.

On the same Wi-Fi as the camera, open its **local** entry, then tap **Info → Read camera time**. Choose **Adelaide** or a custom whole-hour or half-hour UTC offset. **Set and verify camera time** writes the phone’s current time at that offset and checks the time and offset the camera returns. Firmware must advertise half-hour support before the app sends a half-hour setting.

Adelaide uses UTC+09:30 in standard time and UTC+10:30 in daylight-saving time. The preset selects today’s offset. The camera stores a fixed offset, so apply it again after a seasonal change. Read the clock later to check whether the firmware keeps the setting after a sleep or reboot. Existing recording timestamps remain as recorded.
