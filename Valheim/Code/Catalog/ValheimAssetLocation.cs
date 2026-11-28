namespace Sandbox.Mounting.Valheim;

internal enum ValheimAssetKind
{
	Model,
	Texture,
	Material,
	Sound,
	Effect
}

internal sealed record ValheimAssetLocation(
	string AssetId,
	string BundleName,
	string SourcePath,
	string VirtualPath,
	ValheimAssetKind Kind );
