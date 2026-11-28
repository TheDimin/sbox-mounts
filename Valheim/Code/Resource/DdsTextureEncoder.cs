namespace Sandbox.Mounting.Valheim;

internal enum UnityTextureFormat
{
	Alpha8 = 1,
	Rgb24 = 3,
	Rgba32 = 4,
	Dxt1 = 10,
	Dxt5 = 12,
	Bc6H = 24,
	Bc7 = 25,
	Bc4 = 26,
	Bc5 = 27
}

/// <summary>
/// Wraps the native texture payload used by Valheim in a DDS header understood by TextureLoader.
/// No pixel copy or decompression is performed beyond creating the header.
/// </summary>
internal static class DdsTextureEncoder
{
	private const uint DdsCaps = 0x1;
	private const uint DdsHeight = 0x2;
	private const uint DdsWidth = 0x4;
	private const uint DdsPitch = 0x8;
	private const uint DdsPixelFormat = 0x1000;
	private const uint DdsMipMapCount = 0x20000;
	private const uint DdsLinearSize = 0x80000;
	private const uint DdpfAlphaPixels = 0x1;
	private const uint DdpfAlpha = 0x2;
	private const uint DdpfFourCc = 0x4;
	private const uint DdpfRgb = 0x40;
	private const uint CapsTexture = 0x1000;
	private const uint CapsComplex = 0x8;
	private const uint CapsMipMap = 0x400000;

	public static byte[] Encode( int width, int height, int mipCount, UnityTextureFormat format, ReadOnlySpan<byte> data )
	{
		if ( width <= 0 || height <= 0 || width > 32768 || height > 32768 )
			throw new InvalidDataException( $"Invalid texture dimensions {width}x{height}." );
		if ( mipCount <= 0 || mipCount > 16 )
			throw new InvalidDataException( $"Invalid texture mip count {mipCount}." );

		FormatInfo info = GetFormatInfo( format );
		long expectedSize = GetDataSize( width, height, mipCount, info );
		if ( data.Length != expectedSize )
			throw new InvalidDataException( $"Texture payload has {data.Length} bytes; exactly {expectedSize} are required." );

		int headerSize = info.DxgiFormat == 0 ? 128 : 148;
		byte[] output = new byte[checked(headerSize + data.Length)];
		Span<byte> header = output.AsSpan( 0, headerSize );
		header.Clear();

		Write( header, 0, FourCc( "DDS " ) );
		Write( header, 4, 124 );
		uint flags = DdsCaps | DdsHeight | DdsWidth | DdsPixelFormat | (info.Compressed ? DdsLinearSize : DdsPitch);
		if ( mipCount > 1 ) flags |= DdsMipMapCount;
		Write( header, 8, flags );
		Write( header, 12, height );
		Write( header, 16, width );
		Write( header, 20, info.Compressed ? SurfaceSize( width, height, info ) : checked(width * info.BitsPerPixel / 8) );
		Write( header, 28, mipCount );

		Write( header, 76, 32 );
		if ( info.FourCc != 0 || info.DxgiFormat != 0 )
		{
			Write( header, 80, DdpfFourCc );
			Write( header, 84, info.DxgiFormat == 0 ? info.FourCc : FourCc( "DX10" ) );
		}
		else
		{
			Write( header, 80, info.PixelFlags );
			Write( header, 88, info.BitsPerPixel );
			Write( header, 92, info.RedMask );
			Write( header, 96, info.GreenMask );
			Write( header, 100, info.BlueMask );
			Write( header, 104, info.AlphaMask );
		}

		uint caps = CapsTexture;
		if ( mipCount > 1 ) caps |= CapsComplex | CapsMipMap;
		Write( header, 108, caps );

		if ( info.DxgiFormat != 0 )
		{
			Write( header, 128, info.DxgiFormat );
			Write( header, 132, 3 ); // D3D10_RESOURCE_DIMENSION_TEXTURE2D
			Write( header, 136, 0 );
			Write( header, 140, 1 );
			Write( header, 144, 0 );
		}

		data.CopyTo( output.AsSpan( headerSize ) );
		return output;
	}

	private static FormatInfo GetFormatInfo( UnityTextureFormat format ) => format switch
	{
		UnityTextureFormat.Alpha8 => new( false, 8, 0, 0, DdpfAlpha, 0, 0, 0, 0x000000FF ),
		UnityTextureFormat.Rgb24 => new( false, 24, 0, 0, DdpfRgb, 0x000000FF, 0x0000FF00, 0x00FF0000, 0 ),
		UnityTextureFormat.Rgba32 => new( false, 32, 0, 0, DdpfRgb | DdpfAlphaPixels, 0x000000FF, 0x0000FF00, 0x00FF0000, 0xFF000000 ),
		UnityTextureFormat.Dxt1 => new( true, 4, FourCc( "DXT1" ), 0, 0, 0, 0, 0, 0 ),
		UnityTextureFormat.Dxt5 => new( true, 8, FourCc( "DXT5" ), 0, 0, 0, 0, 0, 0 ),
		UnityTextureFormat.Bc6H => new( true, 8, 0, 95, 0, 0, 0, 0, 0 ),
		UnityTextureFormat.Bc7 => new( true, 8, 0, 98, 0, 0, 0, 0, 0 ),
		UnityTextureFormat.Bc4 => new( true, 4, 0, 80, 0, 0, 0, 0, 0 ),
		UnityTextureFormat.Bc5 => new( true, 8, 0, 83, 0, 0, 0, 0, 0 ),
		_ => throw new NotSupportedException( $"Unity texture format {(int)format} is unsupported." )
	};

	private static long GetDataSize( int width, int height, int mipCount, FormatInfo info )
	{
		long size = 0;
		for ( int mip = 0; mip < mipCount; ++mip )
		{
			size = checked(size + SurfaceSize( Math.Max( 1, width >> mip ), Math.Max( 1, height >> mip ), info ));
		}
		return size;
	}

	private static int SurfaceSize( int width, int height, FormatInfo info )
	{
		if ( !info.Compressed ) return checked(width * height * info.BitsPerPixel / 8);
		int blockBytes = info.BitsPerPixel == 4 ? 8 : 16;
		return checked(Math.Max( 1, (width + 3) / 4 ) * Math.Max( 1, (height + 3) / 4 ) * blockBytes);
	}

	private static uint FourCc( string value )
	{
		if ( value.Length != 4 ) throw new ArgumentException( "FourCC values must contain four characters.", nameof(value) );
		return (uint)value[0] | ((uint)value[1] << 8) | ((uint)value[2] << 16) | ((uint)value[3] << 24);
	}

	private static void Write( Span<byte> destination, int offset, int value ) => BinaryPrimitives.WriteInt32LittleEndian( destination[offset..], value );
	private static void Write( Span<byte> destination, int offset, uint value ) => BinaryPrimitives.WriteUInt32LittleEndian( destination[offset..], value );

	private readonly record struct FormatInfo(
		bool Compressed,
		int BitsPerPixel,
		uint FourCc,
		uint DxgiFormat,
		uint PixelFlags,
		uint RedMask,
		uint GreenMask,
		uint BlueMask,
		uint AlphaMask );
}
