# Unity game mounts

This add-on contains the Valheim, Rust, and Kerbal Space Program mounts. The package ID remains `local.valheim`. The mounts expose separate `mount://` roots.

The shared reader handles UnityFS versions 6 through 8 and serialized-file versions 20 through 22. It reads installed files on demand. It supports uncompressed, LZMA, LZ4, and LZ4HC blocks.

- **Valheim** uses the local Steam installation (app 892970) and its SoftRef manifests. It converts supported models, animations, materials, textures, sounds, and effects.
- **Rust** uses the local Steam installation (app 252490). It indexes the item preload and texture bundles and reads loose item icons. Prefab and audio conversion have partial coverage.
- **Kerbal Space Program** uses the local Steam installation (app 220200). It reads supported textures from UnityFS bundles under `GameData`, including installed mod bundles. KSP part models use the separate `.mu` format. This mount has no part or propulsion importer.
