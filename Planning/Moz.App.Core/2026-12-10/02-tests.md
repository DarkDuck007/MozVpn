# Behaviour tests for the split (2026-12-10)

## Golden equivalence (`tools/golden/compare.sh`)

Builds one harness against the pre-split commit (7d1c7ea, via `git archive` plus its submodule commits) and against
the current tree, runs both and diffs the outputs. Result at `e25cf3b`+: all 8 outputs identical (about 61,000
lines): 315 sing-box configs (3 platforms x 15 split-tunnel variants x 7 option sets), settings JSON round trips
(including legacy and broken input, and a read-only copy of the real settings file), server catalogues, split-rule
import/export, launcher resolution, data paths, hashes of the extracted binaries, and static helpers.

## Unit tests (`Moz.App.Core.Tests`)

`dotnet test Moz.App.Core.Tests/Moz.App.Core.Tests.csproj -p:EnableAndroidTarget=false` (give the .csproj path; the
folder form fails restore with NU1012). 51 tests, about 1 s, offline: host hooks and defaults, brand resource
precedence, catalogue parsing, MainViewModel profile flows (metadata-only edits keep the live connection object),
editor discard/cancel, STUN fastest-server selection with fake local STUN servers. Tests use a temporary data
folder and refuse to run against the real one; they never call `MainViewModel.DisposeAsync` (see below).

## Differences found (by reading, not hit by current callers)

- `ResourceCatalog.Load` with a suffix matching two resources used to throw; it now returns the first match.
  Resource names are matched ordinally instead of culture-sensitively.

## Pre-existing bugs (same before and after; not fixed)

- A `null` entry in `EasyServers.json` makes the whole catalogue load fail.
- `LinkStatRow.Compact(NaN)` throws IndexOutOfRange.
- `MainViewModel.DisposeAsync` always resets the GNOME proxy on Linux, even if the app never set it.
- A launcher that runs `exec env X=... prog` resolves to `/usr/bin/env`.

Fixed here: the split-tunnel export header and a Windows TUN error used the literal "MozVPN"; they now use
`AppIdentity.DisplayName` (unchanged output under the Moz identity).

## Other checks

Desktop Release build 0 errors; WinTests build 0 errors; Linux GUI smoke test healthy (timeout 124).
