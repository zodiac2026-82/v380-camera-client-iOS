# V380 Cameras for iPhone

This independent fork brings V380 camera viewing to iPhone using C# and .NET 10 for iOS. Watch live video, pan and tilt compatible cameras, browse microSD recordings by date and save clips as MP4 files. Development focuses on the solar-powered V380 Pro.

**[Download the latest unsigned IPA](https://github.com/zodiac2026-82/v380-camera-client-iOS/releases/latest/download/V380Cameras-unsigned.ipa)** · [iOS source](https://github.com/zodiac2026-82/v380-camera-client-iOS/tree/codex/ios-ipa) · [Build history](https://github.com/zodiac2026-82/v380-camera-client-iOS/actions/workflows/build-ios.yml)

## Try it

1. Sign the IPA with your own signing tool and install it on an ARM64 iPhone running iOS 16 or later. Keep the same signing identity and bundle ID when updating.
2. On the camera’s Wi-Fi, allow **Local Network** access. Add the camera using its IP address, numeric device ID and camera credentials.
3. Open **Recordings** to play a clip. Tap **Save** and keep the page open. Find downloads in **Files → On My iPhone → V380 Cameras**.

**Remote access** is optional. Choose **Remote via V380** to connect by device ID without a home server. The legacy directory uses unauthenticated HTTP. An attacker on the network could redirect the connection and access camera credentials or footage. Prefer local mode and use a unique camera password.

**Alarm → In-app alerts** checks the SD card for new motion and alarm clips while the camera page is open. Alerts pause while browsing recordings. Person identification and background push notifications are unavailable.

**V380 cloud diagnostics** checks account inventory, camera SD events and the experimental live alarm feed. It can produce a report for testing future notifications.

This is a test build. Audio, controls and event labels vary by firmware. For troubleshooting, use **Info → Copy diagnostics** and review the text before sharing.

## Windows ONVIF probe

The repository includes a standard-library Python probe for checking whether a
local V380 camera exposes ONVIF services or motion events. It scans TCP ports
1 through 65535, sends an ONVIF WS-Discovery probe, tests every discovered open
port for GetServices, and attempts an event PullPoint subscription.

From PowerShell on a Windows computer connected to the same Wi-Fi:

    py tools\\onvif_probe_windows.py --host 192.168.1.119 --user admin --password your-camera-password

The full scan can take a few minutes. The script prints open ports, ONVIF
service addresses, event topics, authentication challenges, and any
notifications received during the 20-second PullPoint wait. Use
`--skip-scan` after the first run when testing a known port.

[Platform guide and protocol credits](https://github.com/zodiac2026-82/v380-camera-client-iOS/blob/codex/ios-ipa/PLATFORM-GUIDE.md) · [MIT license](LICENSE)

This project is independent of MacroVideo and V380.
