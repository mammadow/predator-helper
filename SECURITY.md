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
- release artifacts and the CI/release workflows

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
- `predator_i2ec` and the scripts under `windows/` are research tools meant to be run by hand,
  as Administrator, on your own machine.
