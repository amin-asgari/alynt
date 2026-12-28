# Alynt

Use your Android phone as a microphone and webcam for Windows, hear your PC through your phone, or open the Windows desktop on your phone. Alynt 1.4.0 connects one phone to one PC on a local network.

> **Trusted private networks only.** This version has no authenticated device pairing or transport encryption. A local address is not proof of identity. Another device on the network could connect to the phone while its listener is on. Keep the listener off when unused, turn off unnecessary permissions and avoid sensitive clipboard contents. Do not expose the ports to the internet.

## Get started

Download the two files from the **Releases** section of this repository.

| Platform | Release asset | Requirements |
| --- | --- | --- |
| Windows | `Alynt-Setup-1.4.0-x64.exe` | Windows 11 x64, administrator approval for installation |
| Android | `Alynt-1.4.0.apk` | Android 12 or later, API 31+, preferably a recent 64-bit phone |

1. Quit older portable copies of Alynt from their tray menu. Run Setup to check the virtual camera and VB-CABLE. Click **Next**, then choose the installation folder. **Browse** adds an Alynt subfolder to the directory you pick. You can also type the exact path, for example `D:\Apps\Alynt`. Use a dedicated empty folder. Leave **Create a desktop shortcut** selected for an all-users shortcut or clear it, then click **Install**. The Start menu entry is always created. Windows manages the virtual camera and driver files separately on the system drive. If the VB-Audio installer appears, choose **Install Driver** and restart Windows after setup. Existing devices are retained. The desktop runtime is included.
2. Install the APK. Keep Play Protect enabled and allow the scan if offered. If a previous test APK used another signing key with the same package name, uninstall that test copy once. This clears its local settings.
3. Put both devices on the same trusted network. Ethernet on the PC and Wi-Fi on the phone work together when clients can reach one another. Open Alynt on Android and enable the switch next to the phone address.
4. Open Alynt from the Windows Start menu. Enter that IPv4 address and click **Connect**. Enable only the features you need. Grant microphone or camera access on Android when prompted.
5. Closing the PC window leaves Alynt in the notification area. Launch it again to restore the window. Choose **Quit** to stop the Windows client. On Android use the listener switch to stop the service. Android can also stop it because of device policy, memory pressure or force stop.

## Features

| Feature | How to use it |
| --- | --- |
| Microphone | Enable **Microphone** on the phone. Choose **CABLE Output** as your recording input in the Windows calling or recording app. Use **Mic level** on the phone or **Mute** in Alynt Desktop. |
| Speaker | Enable **Speaker** to hear the default Windows playback device on the phone. Adjust the media volume on Android. Keep your normal speakers or headphones selected on the PC. |
| Camera | Enable **Camera**, switch between front and back and select **Quality**. Choose **Alynt Camera** in your meeting app while connected. The preview fits a widescreen canvas. The virtual camera outputs 1920 × 1080. Available capture modes and frame rates depend on the phone. |
| Screen | Click **Screen** on Windows to allow viewing. Enable **Screen** on Android and tap **Open**. This starts the speaker by default. You can turn it off independently. The viewer opens full screen. Pinch to zoom or use **Float** for picture-in-picture. |
| Remote control | Allow **Screen** and **Remote control** on Windows and enable both on the phone. Drag to move the pointer, tap to click, double-tap to double-click, hold to right-click and use **Keyboard** for text. Protected Windows desktops and elevated windows can reject input. |
| Clipboard | Toggle **Clipboard** on either device for plain text sync. After copying in another Android app, return to Alynt to send the text. No keyboard replacement is needed. Files and images are unsupported. |

Windows stores the two access switches for the most recently authorized phone address. The phone starts viewing or sending input separately. Switching an access tile off on Windows revokes that permission. An IP address can be reassigned. Revoke access before changing networks and recheck the address on every connection.

## Audio and video notes

- The microphone uses natural capture with gain from −24 dB to +12 dB. Start at 0 dB. Playback through a nearby speaker can enter the microphone. Headphones are recommended for simultaneous playback and recording. Software echo filtering is disabled in this version.
- Screen capture targets up to 60 fps at a maximum width of 1920 pixels. Camera capture attempts the highest supported rate up to 60 fps with a lower-rate fallback. Wi-Fi congestion, hardware codecs, concurrent streams and thermal throttling affect latency and quality.
- If the connection fails, check the phone address, guest-network isolation, VPN LAN access and private-network firewall rules. Control uses TCP 45821. Audio and video negotiate UDP ports, normally 45822 and 45823. Do not configure router port forwarding.
- If the camera is absent, connect first, enable the camera and reopen the receiving app. Check Windows camera privacy permissions. For missing microphone input, make sure both CABLE endpoints are enabled. Run Setup again to repair Alynt.
- USB, Bluetooth, multiple simultaneous phones and online update checks are outside the 1.x release.

## Updates and removal

Run the newer Setup to upgrade the installed copy. The same version offers repair. Updates and repairs retain the installation folder. To move an installed copy, uninstall Alynt first and run Setup again. You can change the desktop shortcut selection during repair. To downgrade, uninstall the newer copy first in **Settings → Apps → Installed apps**. Portable folders are separate and are never deleted automatically. Uninstalling Alynt leaves independently installed audio or camera components in place. VB-CABLE can be used by other apps.

Android updates require a higher version code and the same release certificate. The release certificate SHA-256 fingerprint is `9b6daeae4c9821bcc98e87d58b59f7035b63e32abaf566388b3461b3602cac68`. The current Windows installer has no Authenticode signature. Check release hashes before installing.

## Project layout

| Path | Contents |
| --- | --- |
| `app/` | Android app, Kotlin sources, Compose UI, media processing and tests |
| `gradle/`, `gradlew`, `gradlew.bat` | Gradle wrapper for Android builds |
| `windows/Alynt.Desktop/` | WinUI desktop client, LAN transport and media services |
| `windows/Camera/`, `windows/Video/` | Native Windows camera and video code |
| `windows/Setup/`, `windows/Alynt.Installer/` | Setup interface, build script and WiX package |
| `windows/Alynt.Desktop.Core.Tests/` | Windows protocol and media tests |
| `brand/` | Logo and interface icons |
| `outputs/` | Local builds and installers, excluded from Git |
| `SHA256SUMS.txt` | SHA-256 hashes of the two published 1.4.0 assets |

Use the **Releases** section for prebuilt files. A fresh Git clone does not include `outputs/`. To verify downloaded files on Windows, place both assets in `outputs/` and run the following command from the project root. Compare each hash with the matching filename in `SHA256SUMS.txt`.

```powershell
Get-FileHash -Algorithm SHA256 -Path .\outputs\*.apk, .\outputs\*.exe
```

## Build from source

Open the repository root in Android Studio with Android SDK 36, a compatible JDK 17+ and support for AGP 9.0.0. Set the SDK location in Android Studio or through `ANDROID_HOME`. Open `windows/Alynt.Windows.sln` for the desktop client. Use .NET 10 SDK, Visual Studio with Desktop development with C++, MSVC x64 and a Windows 11 SDK supporting Media Foundation virtual cameras. The first dependency restore needs internet access.

```powershell
.\gradlew.bat :app:testDebugUnitTest :app:assembleDebug
dotnet run --project windows/Alynt.Desktop.Core.Tests -c Release
dotnet publish windows/Alynt.Desktop/Alynt.Desktop.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -p:PublishSingleFile=false -p:PublishTrimmed=false -o .\outputs\desktop
```

For the offline installer, obtain the unmodified [VB-CABLE Driver Pack 46](https://vb-audio.com/Cable/) ZIP from VB-Audio. The script checks its hash. Run this from the repository root using 64-bit PowerShell on Windows 11.

```powershell
.\windows\Setup\build.ps1 -CablePack "$HOME\Downloads\VBCABLE_Driver_Pack46.zip"
```

The script restores WiX, publishes the desktop app, builds the MSI, compiles the WPF installer and checks its embedded packages. Release signing credentials are never included in the repository. Forks must use their own signing keys.

## Credits and distribution

[VB-CABLE](https://www.vb-cable.com/) is a VB-Audio application and donationware. Contributions are welcome. The installer contains the unmodified standard package. See the [VB-Audio distribution terms](https://vb-audio.com/Services/licensing.htm) for professional deployment and licensing.

The virtual camera adapts [VCamSample](https://github.com/smourier/VCamSample) and uses Microsoft WIL. Audio uses NAudio. The Android project includes CameraX, Jetpack Compose and experimental echo processing sources. See the notices in `windows/Camera`, `windows/Setup/Licenses` and `app/src/main/assets`. Third-party materials retain their own license terms.
