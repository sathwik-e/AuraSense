# AuraSense for Windows 11

AuraSense locks your PC when your phone (or watch, earbuds or Bluetooth tag) walks away and unlocks it
when you come back. It is the Windows port of the macOS app in `../macos-host` and follows the same
principles: the same Kalman + EMA signal filter, the same hysteresis state machine, the same departure
grace period, idle guard, signal-loss handling and 10-second desk calibration, the same password-gated
device changes, and the same tokenized phone bridge.

## Install

1. Run `AuraSense-Setup.exe` and approve the administrator prompt.
2. AuraSense opens with **Guided Setup**:
   1. **Components**: confirms the service, the lock-screen component and Bluetooth.
   2. **Device**: pair your phone first (Settings › Bluetooth & devices › Add device, or Phone Link), pick it, leave it on the desk and run the 10-second scan.
   3. **Password**: save your Windows **account password** (not your PIN). Windows checks it before AuraSense stores it. Optionally scan the QR code to unlock from your phone.

Requires 64-bit Windows 10 2004 or later (built for Windows 11), and Bluetooth LE.

> **Microsoft account?** Save that account's password. If you only ever sign in with a PIN or Windows
> Hello, sign in once with the password first so Windows keeps a copy on this PC.

## How it differs from macOS (and why)

macOS lets AuraSense type the password into the lock screen. Windows does not: the lock screen runs on a
secure desktop that no app can send keystrokes to. So the Windows version uses the route Microsoft built
for exactly this, the one Windows Hello and smart cards use:

| Part | Runs as | Job |
| --- | --- | --- |
| `AuraSense.exe` | you | Tray app: Bluetooth, proximity engine, dashboard, sounds, animations, phone bridge |
| `AuraSense.Service.exe` | SYSTEM | Keeps the password as an LSA secret, checks passwords with Windows (`LogonUser`), holds the trusted-device record, brokers unlocks, relaunches the app |
| `AuraSenseCredentialProvider.dll` | inside LogonUI | When the service says "unlock", hands LogonUI a `KERB_INTERACTIVE_UNLOCK_LOGON` for you; also adds an **AuraSense** tile under Sign-in options |

```
Phone ─BLE─▶ AuraSense.exe ──pipe──▶ AuraSense Service ──pipe──▶ Credential provider ─▶ LogonUI unlocks
              (engine decides)         (password, checks)           (SYSTEM only)
```

What maps to what:

| macOS | Windows |
| --- | --- |
| Menu bar icon + popover | Tray icon + flyout (left-click), menu (right-click) |
| Keychain password | LSA private secret (`L$AuraSense_<SID>`), readable only by SYSTEM |
| Keychain trusted-device record | Service-owned file in `%ProgramData%\AuraSense` (SYSTEM/Administrators only) |
| OpenDirectory password check | `LogonUser` in the service |
| Accessibility permission | The service + lock-screen component (installed by Setup) |
| `SACLockScreenImmediate` | `LockWorkStation` |
| ⌃⌥⌘Space Instant-Fill on the lock screen | The **AuraSense** tile on the lock screen (works when your device is nearby) |
| LaunchAgent `KeepAlive` | The service relaunches AuraSense if it is closed or crashes |
| Login item | `HKCU\…\Run` |
| `/System/Library/Sounds` | `C:\Windows\Media` |
| Reduce Motion | Settings › Accessibility › Visual effects › Animation effects |

Intentional changes:

- **Win+L is respected.** A lock that follows a key press is treated like **Lock Now**: AuraSense waits
  until your device leaves and comes back. Screen-timeout locks still unlock while you're there, as on macOS.
- **Phone bridge only unlocks the lock screen.** Windows doesn't let apps fill UAC or Windows Security
  prompts, so a request on an unlocked PC is refused instead of filled.
- **Pair the phone with Windows.** Unpaired iPhones and Android phones rotate their Bluetooth address
  every few minutes. Windows resolves a paired phone's address, which gives AuraSense a stable identity.
  (macOS gets the same from iCloud pairing.)
- **No boot sign-in.** Like macOS, AuraSense only unlocks a locked session. It never signs in at boot or after sign-out.

## Security model

- The password goes from the app to the service only when you save it or confirm a protected action. It
  never comes back to the app. Only the SYSTEM-only pipe to LogonUI ever carries it, and only for one unlock request.
- The service serves only the installed `AuraSense.exe` (it checks the process path in Program Files).
  The credential provider talks only to `AuraSense.Service.exe` running in session 0.
- These actions need your Windows password, typed by hand (no paste) in AuraSense's prompt:
  changing or removing the trusted device (which also needs a fresh AuraSense unlock within 2 minutes),
  removing the saved password, turning off background protection, Stop Completely, and the lock-screen
  picture setting. The service checks the password itself. 5 wrong tries lock the prompt for 30 seconds.
- After two rejected unlocks, auto-unlock stops until you save the password again (as on macOS).
- The phone bridge needs the 256-bit pairing token on every unlock. GET never unlocks. Cross-origin POSTs
  are refused. By default it only works while your device is in range, and the firewall rule covers private networks only.
- Your PIN, password and Windows Hello always keep working. AuraSense doesn't filter other sign-in options.

## Troubleshooting

- **Logs:** `%ProgramData%\AuraSense\service.log` (service) and `credential-provider.log` (lock screen), plus the Activity page.
- **It locks but doesn't unlock:** open Password › Components. If the PC shows the clock picture first,
  turn on **Skip the lock screen picture**, or press a key and AuraSense will unlock it.
- **"Windows didn't accept that password":** use the account password, not the PIN. See the Microsoft account note above.
- **Remove everything:** Settings › Apps › AuraSense › Uninstall. This also deletes the stored passwords and undoes the lock-screen setting.
- **Emergency:** the lock-screen component never hides your other sign-in options. If you ever need to
  disable it manually, delete
  `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\{5C2B6E3A-7A41-4D8E-9F1B-AE5A3C0D1E77}`.

## Build from source

The build runs on Linux, macOS or Windows (MSYS2/Git Bash). It needs the .NET 8 SDK, MinGW-w64 and NSIS:

```bash
./build.sh        # tests → credential provider → app + service → build/AuraSense-Setup.exe
```

| Folder | What |
| --- | --- |
| `src/AuraSense.Core` | Platform-neutral engine, filter, calibration, phone bridge, service protocol (unit-tested) |
| `src/AuraSense.UI` | Avalonia UI: dashboard, setup, tray flyout, password prompt, SkiaSharp unlock animations |
| `src/AuraSense.Windows` | `AuraSense.exe`: WinRT Bluetooth, Win32 lock/idle/session, sounds, updates |
| `src/AuraSense.Service` | `AuraSense.Service.exe` |
| `src/AuraSense.CredentialProvider` | `AuraSenseCredentialProvider.dll` (C++, MinGW or MSVC) |
| `tests/AuraSense.Tests` | Engine, calibration, bridge, protocol tests (`dotnet test`) |
| `tests/CredentialProviderSmoke` | Drives the DLL like LogonUI would. Run it on Windows with the service stopped |
| `tools/AuraSense.Snapshots` | Renders every screen and animation to PNG without Windows |

Pushing a `v*` tag builds `AuraSense-Setup.exe` in CI and attaches it to the same GitHub Release as the
macOS DMG. `AuraSenseVersion` in `Directory.Build.props` must match the tag.
