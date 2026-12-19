# Security policy

PredatorHelper runs with Administrator rights and talks to the BIOS and the embedded controller,
so security bugs matter here. Thank you for reporting them privately.

## Reporting a vulnerability

Please **don't open a public issue** for a security problem. Use GitHub's private reporting
instead: open the [Security tab](https://github.com/mammadow/predator-helper/security) and click
**Report a vulnerability**, or go straight to the
[new advisory form](https://github.com/mammadow/predator-helper/security/advisories/new).

If that form isn't available, open an issue that only asks for a private contact, without any
details of the problem.

Please include the affected version, what an attacker could do, and the steps to reproduce.
You can expect a first reply within a week. Once a fix is released, the advisory is published
with credit to you, unless you'd rather stay anonymous.

## Supported versions

Only the latest release gets security fixes.

## What's in scope

- PredatorHelper running elevated: for example a way for a non-admin process to make it run
  code, write files or change system settings it shouldn't
- the elevated *Start with Windows* scheduled task
- service, driver and scheduled-task changes made during the PredatorSense migration
- the in-app updater: what it downloads, how it checks the download, and how it swaps files
- Quick cleanup: a way to make it delete anything outside the temporary and browser cache folders
  it lists, for example through a link, junction or renamed folder
- the DTS:X Ultra library PredatorHelper loads into its elevated process, and the event-tracing
  session the in-game overlay uses to count frames
- release artifacts and the CI/release workflows

## How releases and code are checked

- Every release zip is listed in `SHA256SUMS.txt` and has a build attestation:
  `gh attestation verify <file> --repo mammadow/predator-helper` proves it was built by this
  repository's release workflow from the tagged commit.
- CodeQL scans the C# app, the C tools and the workflows on every pull request, every push to
  `main` and once a week. Findings appear in the repository's Security tab.
- Release tags are signed (`git tag -v v2.5.2`).

## Known limitations

- *Start with Windows* is only as safe as the folder PredatorHelper runs from. Before turning it
  on, the app checks whether accounts without admin rights can change that folder, its files or
  its parent folders, and warns if they can. Install to `C:\Program Files\PredatorHelper` to
  avoid this.
- The task starts `PredatorHelperLauncher.exe`, which removes .NET runtime variables from the
  user's environment before starting PredatorHelper. Starting `PredatorHelper.exe` yourself and
  accepting the UAC prompt passes your environment as it is.
- `inpoutx64.sys` is Acer's driver, installed by PredatorSense. It lets any local program do raw
  port I/O without elevation. PredatorHelper uses it but didn't create the problem and can't fix
  it; report it to Acer. Uninstalling PredatorSense and deleting the driver removes it, but
  PredatorHelper's EC features then stop working.
- Quick cleanup runs elevated in folders your own account can write to. It never follows links
  or junctions, opens every file before deleting it, checks the opened file's real path is still
  inside the folder being cleaned, and deletes through that handle, so swapping a folder for a
  link while it runs doesn't redirect it.
- Sound modes need `DtsApoAppWin32DLL.dll` from Acer's `predatorservice` driver package.
  PredatorHelper loads it only from that DriverStore folder, only when accounts without admin
  rights can't change the folder or file, and only when Windows confirms its Microsoft catalog
  signature. The check doesn't look up revocation online.
- The overlay's frame counter starts a real-time event-tracing session named
  `PredatorHelper Frame Rate` that only listens to the DXGI and Direct3D 9 *Present* events. It
  runs while the overlay shows the frame rate and stops when it closes; a session left behind by a
  crash is stopped the next time it starts.
- `predator_i2ec` and the scripts under `windows/` are research tools meant to be run by hand,
  as Administrator, on your own machine.
