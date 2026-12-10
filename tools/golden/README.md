# Golden equivalence harness

Checks that the logic moved from Moz_Avalonia into Moz.App.Core still behaves the same.

`Moz.Golden` is one console program that builds two ways:

- `-p:GoldenTarget=old` builds against a source snapshot of commit `7d1c7ea`, from before the split. It uses the `Moz_Avalonia.*` namespaces.
- `-p:GoldenTarget=new` (the default) builds against `Moz.App.Core`. It uses the `Moz.App.Core.*` namespaces.

`#if GOLDEN_OLD` chooses which namespaces are imported. Everything else is shared code, and it uses only API that both versions have.

```sh
tools/golden/compare.sh                  # exit 0 = identical outputs
GOLDEN_OUT=/some/dir tools/golden/compare.sh
```

The script:

1. Extracts the old snapshot with `git archive`, including the LiteNetLib, STUN and HttpToSocks5Proxy submodules. The default location is `$TMPDIR/moz-golden-old`; set `GOLDEN_OLD_ROOT` to change it. An existing snapshot is reused.
2. Builds both targets in Release with `-p:EnableAndroidTarget=false`.
3. Runs each target in a throwaway sandbox. `HOME` and `XDG_DATA_HOME` point inside it, and the program refuses to run otherwise. The real `~/.local/share/MozVpn/avalonia-settings.json` is copied in read-only, and only its hashes are printed.
4. Diffs `old/*.txt` against `new/*.txt`.

The comparison covers:

- every `SingBoxConfigBuilder` entry point, over 3 platforms × 15 split-tunnel variants × 7 option sets;
- JSON round trips through the source-generated `SettingsJsonContext`, including legacy and malformed input;
- `SettingsStore`;
- `EasyServerCatalog.Load` and `Parse`;
- `ResourceCatalog`;
- split-rule parsing, import and export;
- `LinuxExecutableResolver`, using fake launchers and fake Flatpak installs;
- `TransportNames`;
- the MPRoam server line built by `ConnectionViewModel`;
- the small static helpers;
- data paths, including the extracted sing-box binary and the supervisor script.
