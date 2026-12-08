## What and why

<!-- What does this change, and what problem does it solve? Link the issue if there is one. -->

## How it was tested

- [ ] `dotnet build PredatorHelper/PredatorHelper.sln -c Release -warnaserror` (zero warnings)
- [ ] `dotnet test PredatorHelper/PredatorHelper.sln -c Release`
- [ ] Tried it in `--simulate`
- [ ] Tried it on real hardware: <!-- model and BIOS version -->
- [ ] `make` / `mingw32-make` (only if `predator_i2ec.c` changed)

## Hardware safety

<!-- Delete this section if nothing here talks to WMI, the EC, NVAPI, services, drivers or scheduled tasks. -->

- [ ] No new firmware writes, or each new write is documented with how it was verified
- [ ] Fans still fall back to firmware Auto on exit, sleep and crash, and the overheat watchdog still applies
- [ ] System changes are backed up and can be restored

## Docs

- [ ] README / guides updated, or no user-visible change
