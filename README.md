# PulseLAN

**A lightweight, collapsible Windows desktop widget for fast peer-to-peer LAN file sharing — built with WinUI 3 & Windows App SDK 1.8.**

[![License: MIT](https://img.shields.io/badge/License-MIT-0F6FFF.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0F6FFF.svg)](#requirements)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/)

---

## Features

- **Collapsible Right-Edge Desktop Widget**
  - Docks flush to the right edge of your desktop with true Win32 `WS_POPUP` rounded corners (no OS border ghosting).
  - Collapses to a compact borderless `18 × 40` DIP edge tab with a live status dot (`Ready` / `Locked`).
  - Lives in the **Windows System Tray** with a custom PulseLAN icon (left-click to open, right-click for quick actions).
- **Unique Device ID & Quick Connect**
  - Generates a persistent 6-character device ID (e.g., `7F3K9M`).
  - One-click **Copy ID** buttons for both your own PC and every discovered peer on the LAN.
  - Connect directly by typing a peer's ID or `IP:Port` (paste your own ID to test over `127.0.0.1` loopback).
- **Fast Direct LAN Transfer**
  - Automatic UDP LAN discovery (`UDP 47821`) with multi-select sending.
  - Direct TCP streaming (`TCP 47822`, 64 KB buffered chunks) with **SHA-256 integrity verification**.
  - Live progress bar, transfer speed, **Cancel** support, and receiver **Accept / Decline** approval before saving to `Downloads\Pulse Received`.
- **Password-Protected Admin Panel (IT Control Panel)**
  - Mandatory password gate on first open (stored as a salted **PBKDF2 SHA-256** hash in `%LOCALAPPDATA%\Pulse\policy.json`).
  - **Network Policy**: master kill switch to lock file sharing, plus `Allow` / `Block` rules by **CIDR / IP subnet** (`+ Use current subnet` shortcut).
  - **Permissions**: toggle sending, receiving, LAN discovery, max file size (MB), and blocked extensions.
  - **Device Control**: allow or block specific PCs by unique ID (enforced in the network engine).
  - **Logs & Reports**: live timestamped audit log of transfers, blocks, and admin sign-ins.

---

## Requirements

- Windows 10 (1809+) or Windows 11 (`x64`)
- **.NET 8 SDK** (for building from source)
- **WiX Toolset v6** (optional, for building `PulseLAN.msi`)

---

## Build & Package

```powershell
# 1. Restore & build Release
dotnet publish Pulse.csproj -c Release -r win-x64 -p:Platform=x64 -o dist\publish

# 2. Copy WinUI 3 compiled XBF & PRI resources into dist\publish
Copy-Item "bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\*" "dist\publish" -Recurse -Force

# 3. Build the Windows MSI installer (requires WiX 6)
wix build installer\PulseLAN.wxs -arch x64 -bindpath "PublishDir=dist\publish" -o dist\PulseLAN.msi
```

### Firewall Configuration

For multi-PC discovery and transfers on an office or home LAN, allow `PulseLAN.exe` on **Private** networks for:
- **UDP `47821`** (LAN peer discovery)
- **TCP `47822`** (direct file transfer; falls back to `47823–47831` if busy)

---

## Project Structure

```text
├── Assets/PulseLAN.ico             # Multi-size app, shortcut & system tray icon
├── Models/PulseModels.cs           # Identity, peer, transfer & admin policy models
├── Services/
│   ├── FileTransferService.cs      # TCP streaming server/client + SHA-256 check
│   ├── IdentityAndPolicyStore.cs   # Persistence & PBKDF2 SHA-256 admin auth
│   ├── LanDiscoveryService.cs      # UDP broadcast beacon discovery
│   ├── NetworkPolicyEngine.cs      # CIDR, SSID, device ID & file rule enforcement
│   └── SystemTrayService.cs        # Native Win32 Shell_NotifyIconW tray integration
├── Styles/PulseTheme.xaml          # Light pearl + electric blue glassmorphism theme
├── installer/PulseLAN.wxs          # WiX v6 MSI installer definition
├── App.xaml / App.xaml.cs          # Application entry point & crash logging
└── MainWindow.xaml / .cs           # Collapsible desktop widget & all views
```

---

## License

Released under the [MIT License](LICENSE).
