# MSI Mystic Light for Home Assistant

Control the RGB lighting (fans, ARGB/JRGB headers, onboard zones) of an MSI PC from Home Assistant.

It has two parts:

1. **Bridge** (`bridge/`): a small HTTP service on the Windows PC that wraps MSI's official
   [Mystic Light SDK](https://www.msi.com/Landing/mystic-light-rgb-gaming-pc/download). It talks to
   MSI Center's Mystic Light service, so anything MSI Center can control, this can too.
2. **Integration** (`custom_components/mystic_light`): one HA light entity per LED area, with
   on/off, colour, brightness and MSI's lighting styles as effects, plus two-colour effects on
   the ARGB headers (see below).

## 1. Install the bridge (Windows)

Requires MSI Center with the Mystic Light component installed.

1. Copy the `bridge` folder somewhere permanent, e.g. `C:\Users\<you>\MysticLightBridge`.
2. In an **elevated** PowerShell run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File C:\Users\<you>\MysticLightBridge\install.ps1
   ```

   This downloads MSI's signed SDK DLL (if missing), creates `config.json` with a random token,
   registers a logon task named *Mystic Light Bridge* that runs elevated (the SDK requires admin),
   an on-demand task *Mystic Light LEDKeeper* the bridge uses to restart MSI's LEDKeeper2,
   and opens TCP 8765 in Windows Firewall for the local subnet only.

   Re-run it after updating the bridge files to restart the bridge on the new version.

`uninstall.ps1` removes the task and firewall rule.

## 2. Install the integration (HACS)

1. HACS → ⋮ → **Custom repositories** → add this repo's URL, category **Integration**.
2. Download **MSI Mystic Light**, restart Home Assistant.
3. Settings → Devices & services → **Add integration** → *MSI Mystic Light*.
   Enter the PC's IP, port `8765`, and the `token` from `config.json`.

## Two-colour effects

MSI's SDK only offers one colour for the whole board, so for these the bridge drives the Mystic
Light controller directly (USB `0DB0:0076`, the protocol OpenRGB uses for the MS-7E56 boards) and
sets each LED on the ARGB headers (JARGB_1..3):

| Effect | Look |
| --- | --- |
| Two-tone | Static sections of the two colours |
| Two-tone spin | The sections rotate |
| Two-tone flow | A smooth wave between the two colours travels around |
| Two-tone swap | The sections cross-fade into each other and back |

- The light's colour is the first colour. A second entity, **"… color 2"**, sets the second colour:
  turning it on switches to two colours (starting *Two-tone*), turning it off goes back to one.
- Picking one of MSI's styles (e.g. *Steady*) hands the headers back to MSI and goes back to one colour.
- Turning the light off and on again resumes the two-colour effect.
- The bridge streams animation frames (~30 fps) and re-asserts its setup every few seconds if MSI's
  software takes the headers back; the effect is saved in `effect.json` and resumes after restarts.
- Only tested on the MSI PRO B850-VC WIFI (MS-7E56). Effects only appear in HA if the bridge supports them.

## Notes

- Brightness is applied by scaling the colour, which works on every device the SDK supports.
- **Power cap** (integration options, default 60%): bright white can draw more current than an ARGB
  header supplies, which makes fans flicker. Total R+G+B output is capped at this share of full white;
  saturated colours keep full brightness, and HA still shows the brightness you asked for.
- Turning a light off uses the device's `Off` style when available, otherwise black.
- Picking a colour while an animated style (e.g. Rainbow) is active switches to a solid style.
- State is polled every 15 seconds, so changes made in MSI Center show up shortly after.
- The bridge runs under a small supervisor (`MysticLightBridge.ps1`) that restarts it within seconds
  if MSI's SDK crashes the process, which has been seen after days of polling. If the SDK keeps
  failing to start, it also starts or restarts MSI's LEDKeeper2 and, after that, the
  `Mystic_Light_Service` (seen: LEDKeeper2 gone, or wedged after hours of device-change events).
- Don't run OpenRGB alongside: it doesn't support this board yet, and its device scan blanks the headers.
