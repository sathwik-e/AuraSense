# AuraSense v1.4 Release Notes

## New

- **Two new unlock animations.** Pick one on the **Sound** page: **Aperture**, a camera iris that spins open to reveal your desktop, or **Stardust**, where light spirals into a ring and bursts into sparks. **Eclipse** is still there. Hover a tile to watch it; click to use it and see it full screen.
- **Sound page is back in the sidebar**, with your own unlock sounds: **Add Sound…** takes an MP3, M4A, WAV or AIFF file.

## Safer settings

- **Changing or removing the saved Mac password asks for your password first.**
- **Changing the linked device requires a fresh AuraSense unlock.** Lock the Mac, let AuraSense unlock it (by proximity or Instant-Fill, ⌃⌥⌘Space), then change the device within two minutes. **Lock Now** in the prompt starts this for you.

## Fixes

- **Only one AuraSense runs at a time.** Opening AuraSense just as it starts at login could leave two copies running, both locking and unlocking the Mac. The login copy now always takes over and the other closes.

## Windows 11 (new)

- **AuraSense for Windows.** Download `AuraSense-Setup.exe`. It has the same proximity engine as the Mac
  app: Kalman/EMA smoothing, unlock and lock thresholds with a hysteresis gap, grace period, idle guard
  and the 10-second desk calibration.
- **Unlock** goes through a Windows service and a lock-screen component, the way Windows Hello works,
  because Windows doesn't let apps type on the lock screen. Your password is stored as an LSA secret that
  only Windows can read.
- **Lock-screen tile:** press the AuraSense tile under Sign-in options to unlock while your phone is nearby.
- **Tray icon and flyout**, Guided Setup, the Eclipse, Aperture and Stardust animations, custom sounds,
  and phone unlock over Wi-Fi with the same pairing-token rules.
