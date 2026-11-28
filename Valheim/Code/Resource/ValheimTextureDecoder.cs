using Sandbox.Mounting.Valheim.Unity;

namespace Sandbox.Mounting.Valheim;

internal static class ValheimTextureDecoder
{
	public const int ClassId = 28;

	public static ValheimTextureData Decode( ValheimObjectHandle handle, long loadId = 0 )
	{
		if ( handle.Info.ClassId != ClassId )
			throw new InvalidDataException( $"Object {handle.Info.PathId} is not a Texture2D." );

		UnityFieldSet fields;
		using ( ValheimDiagnostics.Measure( loadId, "texture-fields", $"serialized='{handle.File.Identity}', path_id={handle.Info.PathId}" ) )
		{
			fields = new UnityFieldSet( handle.Read(
				"m_Name",
				"m_Width",
				"m_Height",
				"m_TextureFormat",
				"m_MipCount",
				"m_TextureDimension",
				"image data",
				"m_StreamData.offset",
				"m_StreamData.size",
				"m_StreamData.path" ) );
		}

		int width = checked((int)fields.Integer( "m_Width" ));
		int height = checked((int)fields.Integer( "m_Height" ));
		int mipCount = checked((int)fields.Integer( "m_MipCount", 1 ));
		int dimension = checked((int)fields.Integer( "m_TextureDimension", 2 ));
		if ( dimension is not 2 and not 4 )
			throw new NotSupportedException( $"Texture dimension {dimension} is unsupported." );

		byte[] data;
		ulong streamSize = fields.Unsigned( "m_StreamData.size" );
		if ( streamSize != 0 )
		{
			string streamPath = fields.String( "m_StreamData.path", string.Empty );
			ulong streamOffset = fields.Unsigned( "m_StreamData.offset" );
			ValheimDiagnostics.Trace( loadId, "texture-stream",
				$"name='{fields.String( "m_Name", $"texture_{handle.Info.PathId}" )}', path='{streamPath}', offset={streamOffset}, bytes={streamSize}" );
			using ( ValheimDiagnostics.Measure( loadId, "texture-stream-read", $"path='{streamPath}', offset={streamOffset}, bytes={streamSize}" ) )
			{
				data = handle.ReadResource( streamPath, streamOffset, streamSize );
			}
		}
		else
		{
			data = fields.Bytes( "image data" );
			ValheimDiagnostics.Trace( loadId, "texture-inline", $"bytes={data.Length}" );
		}

		if ( data.Length == 0 ) throw new InvalidDataException( "Texture2D has no image data." );
		return new ValheimTextureData(
			fields.String( "m_Name", $"texture_{handle.Info.PathId}" ),
			width,
			height,
			mipCount,
			(UnityTextureFormat)checked((int)fields.Integer( "m_TextureFormat" )),
			data );
	}
}
