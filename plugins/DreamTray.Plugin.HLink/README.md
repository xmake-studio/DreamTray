# HLink plugin

Controls HLink smart-home devices (ESP32/ESP8266 firmware from
`Documents/PlatformIO/Projects/HLink`) from DreamTray: lights, LED effects,
sensors, covers — anything a device describes about itself.

## Setup

1. Settings → Plugins → enable **HLink — умный дом**.
2. Panel → ✎ → **+** → **Умный дом (HLink)**. Add it more than once and pick one
   device per widget in its "…" settings, or keep one widget showing everything.

Devices are found automatically. The PC and the devices must be on the same LAN
segment; for a device on another subnet, list its IP under *Адреса вручную*.

## What it does

- **Widget** — controls generated from each device's schema: a switch per power
  property, a combo per effect list, sliders for brightness/speed/scale (with the
  per-effect ranges the device publishes), readouts for sensors.
- **Settings page** — device list with online state and firmware, rename/room
  (stored on the device, so the E-INK panel shows the same names), the rule and
  scene editor (rules run on the device), device info, the device's web page.

## Scenes and automations

The plugin page has **Снапшоты** and **Автоматизации** sections. Both are stored
and run on the scene host — the device whose schema has a node of kind `scenes`
(currently `smarthome`) — so they keep working with the PC off.

- **Снапшот:** a named set of property values on any devices. Add a property and
  it takes its current value; "Записать текущие значения" re-captures them all.
  Switching it on remembers the previous values; switching it off puts them
  back (or just turns the lights off). The on/off switch is the host's property
  `scenes/<id>`, so the panel widget, the E-INK panel and the web page show it too.
- **Автоматизация:** a form — when (time + weekdays, a property crossing a value,
  a property changing), only if (time window, property), do (switch scenes on/off/
  toggle, set properties). The form writes the canonical rule JSON from
  HLink/docs/PROTOCOL.md §10; rules written by hand in another shape are listed
  read-only and kept intact.

`AutomationModel.cs` has the parsing/serialisation, `SceneEditor.cs` and
`RuleEditor.cs` the dialogs, `AutomationsPanel.cs` the lists.

## Cost when idle

One UDP socket blocked in a receive and a timer that does nothing but a discovery
broadcast every five minutes. Subscriptions — what makes devices push changes to
this PC — are taken when a widget becomes visible and dropped when the panel
closes. Opening the panel subscribes and every device answers with its full state
in tens of milliseconds, so there is nothing to keep warm.

## Networking notes

Discovery is sent to the directed broadcast address of every IPv4 interface, not
only to 255.255.255.255: on a PC with a full-tunnel VPN the limited broadcast
leaves through the VPN and never reaches the home LAN.

Windows Firewall must allow inbound UDP replies for DreamTray; the first start
may show the usual firewall prompt.

`HLinkClient.cs` and `HLinkModel.cs` have no WPF dependency and can be reused in
any .NET app.
