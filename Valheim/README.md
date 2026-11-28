# Valheim

This mount reads a local Steam installation of Valheim (app 892970).
It reads the SoftRef manifests and UnityFS bundles in `valheim_Data`.
It decompresses LZ4 blocks when it needs them. You do not need to extract or decrypt the game files first.

The mount converts models, animations, materials, textures, sounds, and supported effects at runtime.
