# Unity game mounts

This add-on contains the Valheim, Rust, and Kerbal Space Program mounts. The package ID remains `local.valheim`. The mounts expose separate `mount://` roots.

The shared reader handles UnityFS versions 6 through 8 and serialized-file versions 20 through 22. It reads installed files on demand. It supports uncompressed, LZMA, LZ4, and LZ4HC blocks.

- **Valheim** uses the local Steam installation (app 892970) and its SoftRef manifests. It converts supported models, animations, materials, textures, sounds, and effects.
- **Rust** uses the local Steam installation (app 252490). It indexes the item preload and texture bundles and reads loose item icons. Prefab and audio conversion have partial coverage.
- **Kerbal Space Program** uses the local Steam installation (app 220200). It reads supported textures from UnityFS bundles under `GameData`, including installed mod bundles. It also imports the stock Twitch engine and Oscar-B tank from their installed `.mu` meshes, colliders, and part configs.

## KSP propulsion

The part prefabs are `mount://kerbalspaceprogram/parts/twitch.prefab` and `mount://kerbalspaceprogram/parts/oscar-b.prefab`. Spawn them as separate rigid bodies and connect them with a fixed joint. Set the engine component's **Throttle** to a value above zero. Throttle defaults to zero.

The engine applies force at the imported nozzle and draws LiquidFuel and Oxidizer from tanks connected by active fixed joints. A broken joint removes that connection before the next physics update. The engine uses the stock vacuum specific impulse for fuel consumption.
