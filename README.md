
---

<img width="550" height="667" alt="raid-util" src="https://github.com/user-attachments/assets/028ba2d1-a7cb-4e04-9652-db21840e0b22" />



---

# RAID‑Util

[![Release](https://img.shields.io/github/v/release/mijocecr/raid-util?label=release)](https://github.com/mijocecr/raid-util/releases/latest)
[![AUR](https://img.shields.io/aur/version/raid-util-bin?label=AUR)](https://aur.archlinux.org/packages/raid-util-bin)
[![CI](https://github.com/mijocecr/raid-util/actions/workflows/ci.yml/badge.svg)](https://github.com/mijocecr/raid-util/actions/workflows/ci.yml)
[![License](https://img.shields.io/github/license/mijocecr/raid-util)](LICENSE.txt)

RAID -> (Redundant Array of Independent Disks)

RAID‑Util is a graphical application designed to simplify the management, monitoring, and maintenance of Linux software RAID arrays (`mdadm`).  
It provides a clean, modern interface that allows administrators to work with RAID arrays, JBOD groups, and individual disks without relying on complex terminal commands.

The goal of the project is to offer a **safe, intuitive, and reliable** utility suitable for homelabs, servers, and advanced desktop users who want full control over their storage without risking system integrity.

---

## Manuals

- [User manual (English, PDF)](docs/RAID-Util-Manual-EN.pdf)
- [Manual de uso (Español, PDF)](docs/RAID-Util-Manual.pdf)

---

## Purpose

Managing RAID arrays with `mdadm` can be powerful but also error‑prone, especially when dealing with multiple disks, degraded arrays, metadata cleanup, or system‑level operations.  
RAID‑Util presents these capabilities through a structured interface that emphasizes **clarity, safety, and consistency**, helping users avoid destructive mistakes and streamline their workflow.

---

## Key Features

### RAID Array Management
- Create, assemble, stop, and delete RAID arrays  
- Support for RAID levels: **0, 1, 4, 5, 6, 10, Linear, JBOD**  
- Add, remove, re‑add, and repair disks  
- Trigger resync, reshape, and consistency checks  
- Real‑time monitoring of array state, progress, and events  
- Detect stopped arrays from `mdadm` metadata and show their member disks  
- Warn before assembling when a stopped array has lost member disks  
- Safe handling of degraded or recovering arrays  


### Disk Management
- View all disks grouped by array  
- Initialize, wipe, or clean RAID metadata  
- View SMART data (temperature, health, attributes)  
- Detect system disks and protect them from destructive actions  

### System Integration
- Universal detection of `mdadm` path  
- All operations executed through controlled `sudo` helpers  
- Pre‑UI system checks to ensure safe startup  
- Automatic updates to `mdadm.conf` when arrays change  
- Optional initramfs regeneration when needed  

### Modern Interface
- Built with Avalonia for a consistent cross‑platform experience  
- Clean, organized layout with dedicated tabs: **Status**,**Arrays RAID**, **Disks**, **Logs**  
- Real‑time progress indicators for RAID operations  
- Unified HDD icon theme for all disk types  
- Designed for readability and operational safety  

---

## Installation

Pre‑built packages and AppImage builds are available on the project’s GitHub page:

**https://github.com/mijocecr/raid-util/releases**

AUR (Arch Linux / Manjaro / EndeavourOS)
RAID‑Util is available in the Arch User Repository.

Install with yay:
```bash
yay -S raid-util-bin
```
Install with paru:
```bash
paru -S raid-util-bin
```
Manual AUR clone:

```bash
git clone https://aur.archlinux.org/raid-util-bin.git
cd raid-util-bin
makepkg -si
```

---

## Running RAID‑Util

### From source:
```bash
git clone https://github.com/mijocecr/raid-util.git
cd raid-util
dotnet run
```

### Command-line interface

When no graphical session is detected, RAID‑Util starts a **numbered menu** in the
terminal. The same menu can be forced at any time:

```bash
dotnet run -- --cli    # force the CLI
dotnet run -- --gui    # force the GUI
dotnet run -- --help   # show the available arguments
```

Every option is selected by number, including confirmations (`1) Yes`, `2) No`),
so no `mdadm` syntax has to be memorized. The CLI and the GUI call the same
services, which means identical mount points, permissions and exit codes.

Privileges are obtained without blocking: `sudo -n` is tried first, the password
is requested only once when needed, and all later calls stay non-interactive.
`doas` is supported with `NOPASSWD` rules; an interactive `doas` password prompt
is deliberately avoided because it would hang the interface.

### Smoke test (no real disks)

```bash
./scripts/smoke-cli.sh
```

It builds the project and exercises the menus and the deep-clean flow against
fake tools in a temporary `PATH`. No device is touched and no sudo password is
required.

---

## Requirements

To function correctly, RAID‑Util requires:

- A Linux system with `mdadm` installed  
- `systemd` for managing RAID‑related services  
- `smartmontools` for SMART disk monitoring  
- Administrative privileges for operations such as creating arrays, wiping metadata, or managing disks  
- Access to `/etc/mdadm/mdadm.conf` or `/etc/mdadm.conf` depending on the distribution  

---

## Usage Overview

RAID‑Util is organized into several sections, each focused on a specific aspect of RAID and disk management:

- **Status** — Review system‑level information, RAID service state, and overall health.
- **Arrays RAID** — Create, assemble, stop, delete, and repair RAID arrays.  
- **Disks** — Inspect disks, view SMART data, wipe RAID metadata, mount/unmount partitions, and safely eject USB devices.    
- **Logs** — Inspect relevant system messages and RAID events in real time.

Each section is designed with clear labels, structured layouts, and informative messages to guide the user through safe and predictable workflows.

---

## Contributing

Contributions, suggestions, and issue reports are welcome.  
Please use the GitHub issue tracker or submit a pull request to participate in the project’s development.

---

## License

RAID‑Util is distributed under the **MIT License**, allowing free use, modification, and distribution.

---

## Project Status

RAID‑Util is stable, safe, and suitable for production use in home servers, homelabs, and small office environments.  
It focuses on reliability and does not modify any RAID configuration outside the user’s explicit actions.

---

<img width="1264" height="842" alt="image" src="https://github.com/user-attachments/assets/ffb8eadb-a45c-4087-9d95-3fe5d954f13b" />



---


