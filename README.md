# BeijerFXBridge

<img src="icon.png" width="96" alt="icon">

BeijerFXBridge (`BeijerFXBridgeNet.exe`) is a small Windows app (.NET Framework 4.8,
WinForms) that bridges a com0com virtual COM port to a Beijer HMI panel's transparent mode over UDP or TCP, so Mitsubishi
PLC software (GX Developer, GX Works2, GX IEC Developer...) can talk to the PLC
through the panel.

![Beijer FX Bridge running](screenshot.png)

*Main window. **Find**, next to Panel IP, opens the Probe panel.*

![Probe panel](probe-panel.png)

*Probe panel: scans the ticked network adapters for Beijer panels (detected by MAC vendor, ping and TCP/UDP 6004); **Use** sets the panel IP.*

    PLC software --COM10== com0com ==COM11-- BeijerFXBridgeNet --UDP/TCP--> panel :6004 --> PLC

## com0com setup

1. Install com0com and create a port pair, e.g. `COM10 <-> COM11`
   (setupc: `install PortName=COM10 PortName=COM11`).
2. "This app COM" = COM11 (opened by the bridge).
3. "PLC software COM" = COM10: select this port in GX Developer / GX Works2 /
   GX IEC Developer. The bridge does not open it; the field is for reference.
4. Only one program can own COM11 - stop any other bridge first.

## Config

`config.ini` next to the exe:

    [bridge]
    com = COM11
    plc_com = COM10
    host = 10.0.0.10
    port = 6004
    protocol = udp
    baud = 115200
    parity = E
    bytesize = 7
    stopbits = 1
    bind = 0.0.0.0
    local_port = 0
    verbose = true

`gx_com` is also accepted instead of `plc_com`. `protocol` is
`udp` or `tcp`, `parity` is E/N/O, `local_port = 0` means a random UDP source
port, `verbose = true` logs every packet. Inline comments are not supported.

UDP ignores packets that are not from the panel IP. TCP uses NoDelay and
reconnects every 2 s if the link drops.

## Network checks

The bridge logs two network checks. Neither one stops the bridge.

At start, and when **Probe** or **Find** sets the panel IP, it checks whether
that host is on a directly connected subnet (Windows `GetBestRoute`, or the
local IPv4 addresses and prefix lengths when the route cannot be read). If the
route uses a gateway the log names the host, the gateway and the local
interface, for example when the PC is `10.0.2.202/24` and the panel IP is
`10.0.0.10`:

    WARNING: 10.0.0.10 is not on any local subnet; traffic goes via gateway 10.0.2.1 (interface Ethernet, 10.0.2.202) - check the panel IP.

Ping can still answer from somewhere past the gateway, so a successful ping is
not proof the panel is on this LAN. An on-link host is logged without a warning.

Shortly after the first packet to a host on a physical Ethernet or Wi-Fi
subnet, the bridge looks up that host's MAC (`SendARP`, then the ARP table).
VPN and virtual adapters are not checked that way, because ARP would not see
the panel there. A Beijer OUI is logged as
`Beijer panel found at <ip> (<mac>)`. The OUIs are `00:50:6C` (Beijer
Electronics Products AB, the E-series) and `00:12:77` (Beijer Electronics
Corp.). If nothing answers ARP, it warns that no host is at that IP. When the
host is off-subnet or does not answer ARP, Beijer addresses already in the ARP
table are listed as suggested panel IPs. A MAC that answers but is not a
Beijer OUI is logged as a warning too.

## Run

- GUI: `BeijerFXBridgeNet.exe` (Save settings / Start bridge / Stop / Clear log / Quit)
- CLI: `BeijerFXBridgeNet.exe --cli [--com COM11] [--host 10.0.0.10] [--port 6004] [--protocol udp|tcp]`
  (also `--baud --parity --bytesize --stopbits --bind --local-port -v`, `--help`). Ctrl+C stops.

## Probe panel

The **Probe panel** button opens a read-only network scan to find the panel:

- If a Panel IP is set it is checked first (ping, TCP connect and UDP check on the configured port).
- **Scan** checks the local subnet of each ticked network adapter (max 1024 addresses per range).
  Tailscale/ZeroTier/VPN adapters are unticked by default; tick one to scan its subnet and, for
  Tailscale, the subnet routes via that adapter plus peers from `tailscale status --json` (longer timeouts).
- Before probing, every address in the on-link subnets of real (non-VPN, non-virtual) adapters gets an
  ARP request (`SendARP`, 64 in parallel). Hosts that answer are probed and listed even if they ignore
  ping and have nothing on the port. VPN, routed and *Extra range* targets outside the local segment use ping/TCP/UDP only.
  The **Find** button does the same on physical Ethernet/Wi-Fi adapters.
- Only likely panels are listed (Beijer MAC, TCP port open, or UDP open|filtered with no web server)
  plus the configured host; tick *Show all hosts* to list every responder.
- *Extra range* accepts e.g. `192.168.3.0/24` or `10.0.2.1-50`.
- Results show ping time, TCP and UDP result for the port, HTTP title/Server on port 80, MAC from the
  ARP table and *Likely panel* (Beijer Electronics MAC OUI). MAC detection only works on the local L2 network.
- Double-click a row or press **Use** to set Panel IP (and the protocol that answered).
  Use and Find also run the route check above, so an off-subnet address is flagged in the log immediately.

The probe only sends ARP requests (local segment), ping, TCP connects, one empty UDP datagram and an HTTP GET; no PLC data, no COM ports.

## Build (Linux or Windows, .NET SDK)

Targets .NET Framework 4.8, which is built into Windows 10/11, so the exe runs
with nothing installed. The reference-assemblies package lets it build on Linux.
The release exe is built this way (the installer script does the same
`dotnet build -c Release` from the repo root). No Windows toolchain is required
to compile.

    dotnet build -c Release

Output: `bin/Release/net48/BeijerFXBridgeNet.exe` (ship it with `config.ini`;
the `.exe.config` file is optional).

The subnet and MAC-vendor checks have a small test program. It uses the same
.NET SDK and does not need Windows:

    dotnet run --project tests/BeijerFXBridge.Tests.csproj -c Release

## Installer

`installer/` holds an Inno Setup 6 script. It installs the exe and a default
config.ini into Program Files\BeijerFXBridge (users get modify rights there,
so Save settings works), and adds Start menu, optional desktop shortcut and an
uninstaller. If com0com is missing, it runs the bundled signed com0com 2.2.2.0 x64
setup silently. If COM10 and COM11 are both free, it creates that pair with
`setupc install PortName=COM10 PortName=COM11`. An existing com0com setup is
never changed, and uninstalling leaves com0com alone.

Build on Linux (Wine with the null display driver works headless):

    export WINEPREFIX=~/.wine-inno
    wine reg add 'HKCU\Software\Wine\Drivers' /v Graphics /d null /f
    wine innosetup-6.7.3.exe /VERYSILENT /SUPPRESSMSGBOXES /SP- '/DIR=C:\InnoSetup6'
    installer/build.sh     # -> installer/Output/BeijerFXBridge-1.2.5-setup.exe

## License

MIT, see [LICENSE](LICENSE). The installer also installs it as `LICENSE.txt`.
The bundled com0com is GPL (`installer/com0com/COPYING.txt`).
