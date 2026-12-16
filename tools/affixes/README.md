# GameData

GameHelper.GameData.ModDatabase owns the shared snapshot. GameData checks the source once on the first successful game connection and once per reconnect. An explicit GH_POE2_DATA source is checked at startup instead of waiting for the first connection. There is no timer or automatic retry during play. Failed checks retain the last snapshot until the next connection or manual reload. Reload GameData forces another attempt. The plugin settings page also lists unresolved rules without deleting them.

## Build and run

Install Node.js 22.14+ and Python 3.10+ with the Windows py launcher for automatic generation. Run the following commands at the repository root. The release builder also restores the pinned npm dependencies. Without extraction dependencies the host can still use its last good snapshot or bundled data.

    npm.cmd ci --prefix tools/affixes --ignore-scripts --no-audit --no-fund
    dotnet build GameOverlay.sln -c Release
    py -3 -B -m unittest discover -s tools/affixes
    pwsh -NoProfile -File scripts/Test-GameData.ps1

The host looks for Bundles2/_.index.bin and then Content.ggpk beside the attached client. Override GH_POE2_DATA with the full path of either file or with a decoded directory containing the six JSON tables from config.json and English .csd descriptions. The generator opens the game files for reading only. Run the following to generate a separate offline snapshot.

    py -3 -B tools/affixes/generate.py PATH_TO_SOURCE GameHelper/GameData/Seed OUTPUT_DIR VERSION

For integration tests pass -Tables PATH_TO_DECODED_DIRECTORY to Test-GameData.ps1. Its exact ID assertions target the historical fixture containing MapMonsterDamageAsFire1 and JewelAilmentChance.

## Updates and recovery

The version key uses the source path, length and modification time. For a decoded directory it uses the JSON and description files. The key is not a game patch number. Use Reload GameData after changing a generator or schema. The current and previous pointers in configs/GameData refer to immutable snapshot directories. Each manifest records SHA-256 hashes. On startup an invalid current snapshot falls back to the previous one and then to GameData/Seed. Older directories are retained. User rules remain in the plugin config.

The generator reads domain 6 map, 34 tablet, 11 jewel and 1 equipment prefix/suffix records. It keeps the existing filter keys and groups numbered map and tablet variants. ModDatabase.Find returns the individual record and raw stat intervals. The CSD reader extracts simple English single-stat templates only. Complex conditional lines can fall back to the bundled label, affix name or internal ID. The UI retains bundled numeric fallback bonuses for waystones. Diamond aliases are limited to known definitions. The bundled seed does not provide the raw Find index.

The layouts in current.json and legacy.json are reduced PoE2 table definitions from [dat-schema](https://github.com/poe-tool-dev/dat-schema) under SCHEMA-LICENSE.txt. Unsupported row widths and ambiguous column offsets abort extraction. If the game changes table semantics without changing widths, review the layouts and domain IDs before relying on the results. The decoder uses [pathofexile-dat](https://github.com/SnosMe/poe-dat-viewer). The read-only generation approach was inspired by [PoeRedux](https://github.com/Gineticus/PoeRedux/tree/main/PoeRedux.Tools/ModCatalogGen).
