namespace Sandbox.Mounting.Valheim;

internal sealed record ValheimTextureData(
	string Name,
	int Width,
	int Height,
	int MipCount,
	UnityTextureFormat Format,
	byte[] Data );

internal static class ValheimTextureConverter
{
	public static Texture Create( ValheimTextureData texture )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( texture );
		byte[] dds = DdsTextureEncoder.Encode( texture.Width, texture.Height, texture.MipCount, texture.Format, texture.Data );
		return TextureLoader.FromDds( dds );
	}
}
