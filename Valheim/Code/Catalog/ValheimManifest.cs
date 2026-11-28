namespace Sandbox.Mounting.Valheim;

internal sealed class ValheimManifest
{
	public int Version { get; init; }
	public string BundlesDirectory { get; init; }
	public IReadOnlyDictionary<string, IReadOnlyList<string>> Dependencies { get; init; }
	public IReadOnlyList<ValheimAssetLocation> Assets { get; init; }
	public IReadOnlyList<ValheimAssetLocation> AnimationAssets { get; init; } = [];
}
