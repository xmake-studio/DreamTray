# LAN power

Your other PCs, from the tray. Every PC running DreamTray with this plugin turned
on finds the others on the local network and remembers them. From the **LAN PCs**
widget you can put any of them to sleep, hibernate, restart or shut it down, and
wake it up again with Wake-on-LAN.

## Setup

1. Turn the plugin on in **Settings → Plugins → LAN power** on every PC.
2. Each PC starts with its own random network key. Pick one PC, press **Copy** next
   to *This PC's key*, and on each of the others paste it into *Key from another PC*
   and press **Use this key**.
3. Add the **LAN PCs** widget to the panel (**+**).

PCs appear on their own within a few seconds. A PC with a different key is still
listed (marked *different network key*), so you can tell why it can't be controlled.

## What the widget shows

| Status | Meaning | Actions |
|---|---|---|
| Online | DreamTray on it answered within the last few seconds | Sleep (☾), Shut down/Restart (⏻) |
| Asleep / Hibernating / Shut down | It said so on its way down | Wake |
| Waking up… | A wake was sent; waiting for it to answer | Wake (again) |
| Awake · DreamTray not answering | It answers ping but DreamTray doesn't (sitting at the sign-in screen after a wake, or DreamTray is closed) | — |
| Offline | Nothing answers and it never said why | Wake |

A power action always asks first: the button opens a confirmation line under the
row, which also offers the less common variant (hibernate next to sleep, restart
next to shut down) and goes away by itself after a few seconds.

The PC being switched off gets a tray notification saying which PC asked.

## Settings on the controlled PC

- **Let other PCs put this PC to sleep or shut it down**: on by default. Turn it
  off and the PC is still listed and can still be woken, but refuses commands.
- **Close apps with unsaved work when shut down remotely**: off by default. When
  off, an app holding unsaved work asks the person at the PC first, and the
  shutdown waits for the answer — the same as clicking *Shut down* in Start.

## Wake-on-LAN

Waking needs nothing running on the sleeping PC: the plugin remembers each PC's
network adapter MAC addresses from when it was last online, and sends the standard
magic packet out of every local adapter. The PC being woken has to allow it:

- **BIOS/UEFI**: enable *Wake on LAN* (sometimes *Power on by PCI-E*), and turn off
  *ErP* / *Deep Sleep*, which cut power to the network adapter when the PC is off.
- **Device Manager → network adapter → Power Management**: tick *Allow this device
  to wake the computer* and *Only allow a magic packet to wake the computer*. On
  the *Advanced* tab, *Wake on Magic Packet* should be enabled.
- **Wired Ethernet.** Most Wi-Fi adapters cannot wake a PC.

Waking from sleep usually works with only the Device Manager settings. Waking from
shutdown also needs the BIOS settings.

After a wake from shutdown, Windows sits at the sign-in screen and DreamTray isn't
running yet, so the PC shows *Awake · DreamTray not answering* (if it answers ping)
until someone signs in. Until then it can't be put back to sleep from here.

## Network and security

- One UDP port, **4749**, for everything. On start the plugin adds a Windows
  Firewall rule allowing it inbound **from the local subnet only** (any network
  profile, since home networks are often left marked *Public*). That needs
  DreamTray to be running as administrator, which it normally is. If it isn't, the
  settings page says so; the PC can then still control others but cannot be found.
- Every message is signed with HMAC-SHA256 under the network key. Unsigned or
  wrongly signed messages can list a PC but never change anything: they can't send
  a command, mark a PC as asleep, or change the MAC address a wake goes to.
- Commands carry a timestamp (corrected for the difference between the two PCs'
  clocks) and a request id. A command more than two minutes old is refused, and a
  repeated request id is answered again but not carried out again, so a captured
  packet can't be replayed.
- Idle cost: one socket blocked in a receive. The PC announces itself when it
  starts, wakes up or changes address, and says goodbye when it goes to sleep or
  shuts down. Polling — a query every 4 s and an ICMP ping for silent PCs — runs
  only while the widget or the settings page is on screen.
- PCs on another subnet or VLAN, where broadcasts don't reach, can be added by IP
  address under *Other subnets*. Waking them needs a router that forwards directed
  broadcasts.
