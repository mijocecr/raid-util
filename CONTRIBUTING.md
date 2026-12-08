# Contributing to RAID-Util

Thanks for your interest in improving RAID-Util. Bug reports, feature
suggestions and pull requests are welcome.

## Before you start

- Search existing issues to avoid duplicates.
- For large changes, open an issue first so the approach can be discussed.
- Never test destructive operations on disks that contain data you care about.
  Use virtual disks, loop devices or a disposable machine.

## Development setup

Requirements:

- .NET 10 SDK
- `mdadm` and the usual `util-linux` tools
- A Linux desktop session for the GUI

Build and test:

```bash
dotnet build RAID-Util.sln -c Release
dotnet test tests/RAID-Util.Tests/RAID-Util.Tests.csproj -c Release
./scripts/smoke-cli.sh
```

Run from source:

```bash
dotnet run -- --cli    # terminal interface
dotnet run -- --gui    # graphical interface
```

## Pull requests

- Keep changes focused and explain the motivation in the description.
- Add or update tests when behavior changes.
- Make sure the build has no warnings and all tests pass.
- Follow the existing code style and keep user-facing text in English.
- Update `README.md` and `CHANGELOG.md` when a change is user-visible.

## Commit messages

Use short, imperative English subjects, for example:

```
Warn before assembling arrays with missing disks
```

## Packaging

Release builds are produced with `scripts/build-release.sh`. The generated
`RAID-Util.tar.gz` is the source used by the AUR `raid-util-bin` package, so it
must keep `raid-util.desktop` and `raid-util.png` at its root.
