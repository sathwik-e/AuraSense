# AuraSense v1.4.2 Release Notes

## Fixes

- **Unlocks when you come back, even after a manual lock.** After **Lock Now**, auto-unlock used to wait until your device dropped all the way to the lock level (often −85 dBm), which walking to another room may never reach. Now it re-arms once your device has been well below the unlock level for 10 seconds, or out of range.
- **Display sleep no longer fights you.** When macOS locks the screen because the display slept while your device was right here, AuraSense no longer wakes the display straight away. It unlocks as soon as you wake the display yourself, or when you leave and come back.
- **Wakes the display when you return.** If the display is asleep when your device comes back, AuraSense wakes it and waits for the lock screen to be ready before typing your password. A miss caused by a slow display wake is retried once instead of counting as a wrong password.
- **Keeps working while the Mac is locked.** macOS could throttle AuraSense in the background (App Nap) while the screen was locked or the display slept, delaying unlocks. AuraSense now opts out of App Nap.
- **Diagnostics.** AuraSense logs why it unlocked or didn't. See them in Console (search for `com.aurasense.mac`) or run `log show --last 30m --predicate 'subsystem == "com.aurasense.mac"'`.
