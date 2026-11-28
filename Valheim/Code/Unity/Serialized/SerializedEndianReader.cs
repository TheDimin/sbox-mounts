#nullable enable

namespace Sandbox.Mounting.Valheim.Unity.Serialized;

/// <summary>
/// Bounds-checked, position-independent reader over a window in a Unity data source.
/// </summary>
internal sealed class SerializedEndianReader
{
	private readonly IRandomAccessDataSource _source;
	private readonly long _origin;
	private readonly long _length;
	private long _position;

	public bool BigEndian { get; }
	public long Length => _length;
	public long Remaining => _length - _position;
	public long AbsolutePosition => checked(_origin + _position);

	public long Position
	{
		get => _position;
		set
		{
			if ( value < 0 || value > _length )
				throw new InvalidDataException( $"Position {value} is outside a {_length}-byte serialized-data window." );

			_position = value;
		}
	}

	internal SerializedEndianReader( IRandomAccessDataSource source, long origin, long length, bool bigEndian )
	{
		ArgumentNullException.ThrowIfNull( source );
		ValidateRange( origin, length, source.Length, "reader window" );

		_source = source;
		_origin = origin;
		_length = length;
		BigEndian = bigEndian;
	}

	public SerializedEndianReader Slice( long offset, long length )
	{
		ValidateRange( offset, length, _length, "slice" );
		return new SerializedEndianReader( _source, checked(_origin + offset), length, BigEndian );
	}

	public SerializedEndianReader SliceFromCurrent( long length, bool advance = false )
	{
		var result = Slice( _position, length );
		if ( advance )
			Skip( length );

		return result;
	}

	public void ReadExactly( Span<byte> destination )
	{
		EnsureAvailable( destination.Length );
		_source.ReadExactly( checked(_origin + _position), destination );
		_position += destination.Length;
	}

	public byte[] ReadBytes( int count )
	{
		if ( count < 0 )
			throw new InvalidDataException( $"Negative byte count {count}." );

		var bytes = new byte[count];
		ReadExactly( bytes );
		return bytes;
	}

	public byte ReadByte()
	{
		Span<byte> bytes = stackalloc byte[1];
		ReadExactly( bytes );
		return bytes[0];
	}

	public sbyte ReadSByte() => unchecked((sbyte)ReadByte());

	public bool ReadBoolean()
	{
		var value = ReadByte();
		if ( value > 1 )
			throw new InvalidDataException( $"Invalid serialized boolean value {value} at 0x{AbsolutePosition - 1:X}." );

		return value != 0;
	}

	public short ReadInt16()
	{
		Span<byte> bytes = stackalloc byte[2];
		ReadExactly( bytes );
		return BigEndian ? BinaryPrimitives.ReadInt16BigEndian( bytes ) : BinaryPrimitives.ReadInt16LittleEndian( bytes );
	}

	public ushort ReadUInt16()
	{
		Span<byte> bytes = stackalloc byte[2];
		ReadExactly( bytes );
		return BigEndian ? BinaryPrimitives.ReadUInt16BigEndian( bytes ) : BinaryPrimitives.ReadUInt16LittleEndian( bytes );
	}

	public int ReadInt32()
	{
		Span<byte> bytes = stackalloc byte[4];
		ReadExactly( bytes );
		return BigEndian ? BinaryPrimitives.ReadInt32BigEndian( bytes ) : BinaryPrimitives.ReadInt32LittleEndian( bytes );
	}

	public uint ReadUInt32()
	{
		Span<byte> bytes = stackalloc byte[4];
		ReadExactly( bytes );
		return BigEndian ? BinaryPrimitives.ReadUInt32BigEndian( bytes ) : BinaryPrimitives.ReadUInt32LittleEndian( bytes );
	}

	public long ReadInt64()
	{
		Span<byte> bytes = stackalloc byte[8];
		ReadExactly( bytes );
		return BigEndian ? BinaryPrimitives.ReadInt64BigEndian( bytes ) : BinaryPrimitives.ReadInt64LittleEndian( bytes );
	}

	public ulong ReadUInt64()
	{
		Span<byte> bytes = stackalloc byte[8];
		ReadExactly( bytes );
		return BigEndian ? BinaryPrimitives.ReadUInt64BigEndian( bytes ) : BinaryPrimitives.ReadUInt64LittleEndian( bytes );
	}

	public float ReadSingle() => BitConverter.Int32BitsToSingle( ReadInt32() );
	public double ReadDouble() => BitConverter.Int64BitsToDouble( ReadInt64() );

	public PPtr ReadPPtr() => new( ReadInt32(), ReadInt64() );

	public string ReadNullTerminatedUtf8( int maximumByteCount = 16 * 1024 * 1024 )
	{
		if ( maximumByteCount < 0 )
			throw new ArgumentOutOfRangeException( nameof(maximumByteCount) );

		using var bytes = new MemoryStream();
		while ( bytes.Length <= maximumByteCount )
		{
			if ( Remaining == 0 )
				throw new EndOfStreamException( "Unterminated UTF-8 string in serialized metadata." );

			var value = ReadByte();
			if ( value == 0 )
				return DecodeUtf8( bytes.ToArray() );

			bytes.WriteByte( value );
		}

		throw new InvalidDataException( $"Serialized string exceeds the {maximumByteCount}-byte limit." );
	}

	public string ReadLengthPrefixedUtf8( int maximumByteCount = 16 * 1024 * 1024, bool align = true )
	{
		var length = ReadInt32();
		if ( length < 0 || length > maximumByteCount )
			throw new InvalidDataException( $"Invalid serialized string length {length}." );

		var value = DecodeUtf8( ReadBytes( length ) );
		if ( align )
			Align();

		return value;
	}

	public void Skip( long byteCount )
	{
		if ( byteCount < 0 )
			throw new InvalidDataException( $"Cannot skip a negative byte count ({byteCount})." );

		EnsureAvailable( byteCount );
		_position += byteCount;
	}

	public void Align( int alignment = 4 )
	{
		if ( alignment <= 0 || (alignment & (alignment - 1)) != 0 )
			throw new ArgumentOutOfRangeException( nameof(alignment), "Alignment must be a positive power of two." );

		var absolute = checked(_origin + _position);
		var aligned = checked((absolute + alignment - 1) & ~(long)(alignment - 1));
		Skip( aligned - absolute );
	}

	private void EnsureAvailable( long byteCount )
	{
		if ( byteCount < 0 || byteCount > Remaining )
			throw new EndOfStreamException( $"Read of {byteCount} bytes at 0x{AbsolutePosition:X} exceeds the serialized-data window by {Math.Max( 0, byteCount - Remaining )} bytes." );
	}

	private static string DecodeUtf8( ReadOnlySpan<byte> bytes )
	{
		try
		{
			return new UTF8Encoding( false, true ).GetString( bytes );
		}
		catch ( DecoderFallbackException exception )
		{
			throw new InvalidDataException( "Serialized metadata contains invalid UTF-8.", exception );
		}
	}

	private static void ValidateRange( long offset, long length, long totalLength, string description )
	{
		if ( offset < 0 || length < 0 || offset > totalLength || length > totalLength - offset )
			throw new InvalidDataException( $"The {description} [{offset}, {offset + length}) is outside a {totalLength}-byte source." );
	}
}
