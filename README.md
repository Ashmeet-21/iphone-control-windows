# iPhone Control for Windows

Use your iPhone from your Windows laptop, like iPhone Mirroring on a Mac.
Your phone shows up in a phone-shaped window on your desktop. Click to tap, drag to swipe, scroll with the wheel, and type with your keyboard.

<!-- demo: drop the LinkedIn/GitHub demo video or GIF here -->

- **Live screen, about 50-58 fps**, over a USB cable or your home Wi-Fi
- **Real touches.** The mouse is your finger: tap, swipe, scroll.
- **Keyboard typing** goes straight into the phone
- **No Apple ID, no sideloaded app, no AirPlay.** It uses the developer services built into iOS.
- **Shortcuts:** `Ctrl+1` Home, `Ctrl+2` App Switcher, `Ctrl+3` Search, `Ctrl+Alt+O` open any app by name
- **Files:** send files to the iPhone, get files from it, and copy photos to the laptop
- **Phone controls:** Lock, Unlock (brings up the passcode screen), Wake, brightness, volume, screenshot
- **Privacy:** auto-lock the iPhone when you walk away or when Windows locks
- **Optional (with Bluetooth):** the phone's sound through the laptop speakers, music controls, and notifications (experimental)

## What you need

- Windows 10 or 11 (64-bit)
- [Python 3.11+](https://www.python.org/downloads/). Tick "Add python.exe to PATH" when installing.
- The **Apple Devices** app (Microsoft Store) or iTunes. This provides the iPhone USB driver.
- An iPhone on iOS 17.4 or later and a USB cable for the first setup
- Developer Mode on the iPhone. `phone-setup.bat` walks you through it.

Tested on an iPhone 15 Plus (iOS 27.2) with Windows 11.

## Install (about 5 minutes)

1. Download this repo (green **Code** button → **Download ZIP**) and unzip it somewhere permanent.
2. Double-click **`install.bat`**. It installs the Python packages, builds the app with Windows' own compiler, and adds an **iPhone Control** shortcut to your Desktop.
3. Plug in your iPhone, unlock it, tap **Trust**, then double-click **`phone-setup.bat`**:
   - It shows the **Developer Mode** switch on the phone. Go to **Settings → Privacy & Security → Developer Mode → On**. The phone restarts.
   - Run `phone-setup.bat` again. It mounts Apple's developer image (a one-time download).
4. Open **iPhone Control**. Your phone appears on the screen.

After the first USB connection it also works over **Wi-Fi**, as long as the laptop and phone are on the same network.

## Using it

| Do this | To do this on the phone |
|---|---|
| Click | Tap |
| Click and drag | Swipe |
| Mouse wheel / touchpad | Scroll |
| Type | Type |
| `Ctrl+1` | Home |
| `Ctrl+3` | Search |
| `Ctrl+2` | App Switcher |
| `Ctrl+=` / `Ctrl+-` / `Ctrl+0` | Bigger / smaller / actual size window |

Right-click the window or use the tray icon for the rest: files, photos, lock, music, settings.

**Optional Bluetooth extras:** on the iPhone, open **Settings → Bluetooth** and pair with your laptop. This adds notifications, music controls, and phone sound through the laptop.

## Limits

- The iPhone has to be **unlocked** when you connect. iOS doesn't allow the developer services on a locked phone.
- Developer Mode stays on while you use this. You can turn it off any time in Settings.
- It's a personal project, tested on one phone. Please open an issue if something breaks on yours.

## How it works

```
iPhone ──USB / Wi-Fi──► touch/bridge.py  (Python, pymobiledevice3)
                         • Apple's screen stream (HEVC) → decoded with PyAV → shared memory
                         • real touches + keys through iOS's HID services
                              ▲ stdin commands        │ frames
                              │                        ▼
                         app/IPhoneControl.exe  (C#, WinForms, built with Windows' csc)
                         • phone-shaped window, mouse/keyboard capture, menus, files
                         • Bluetooth LE: notifications, music, keyboard fallback
```

Nothing you type, touch, or see is logged or saved. The file page used for transfers runs only on your local network, uses a random private link, and closes after 15 minutes idle.

## Building it yourself

`app\build.ps1` compiles the app with the C# compiler that ships with Windows (no Visual Studio needed).
`.\build.ps1 -Define MAC_MODE,DRIVE` builds the developer extras.

## Credits

- [pymobiledevice3](https://github.com/doronz88/pymobiledevice3) (GPL-3.0): talks to the iPhone's developer services
- [PyAV](https://github.com/PyAV-Org/PyAV): video and audio decoding
- [DanielLemky/omarchy-iphone-mirror](https://github.com/DanielLemky/omarchy-iphone-mirror) (MIT): how to receive the screen stream
- [gbulog/pcairplay](https://github.com/gbulog/pcairplay) (MIT): the phone-shaped window technique
- [enegalan/MacPhoneMirror](https://github.com/enegalan/MacPhoneMirror) (MIT): the Bluetooth pointer layout

## License

GPL-3.0. See [LICENSE](LICENSE).

Not affiliated with or endorsed by Apple. iPhone is a trademark of Apple Inc. Use it only with your own devices.
