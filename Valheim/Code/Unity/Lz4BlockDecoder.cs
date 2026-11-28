namespace Sandbox.Mounting.Valheim.Unity;

/// <summary>
/// Checked decoder for the raw LZ4 blocks stored by UnityFS. LZ4HC changes only encoding quality,
/// so both Unity compression modes 2 and 3 use this decoder.
/// </summary>
internal static class Lz4BlockDecoder
{
	public static byte[] Decode( ReadOnlySpan<byte> source, int uncompressedSize )
	{
		if ( uncompressedSize < 0 )
			throw new ArgumentOutOfRangeException( nameof(uncompressedSize) );

		byte[] destination = new byte[uncompressedSize];
		Decode( source, destination );
		return destination;
	}

	public static void Decode( ReadOnlySpan<byte> source, Span<byte> destination )
	{
		int sourceOffset = 0;
		int destinationOffset = 0;

		while ( sourceOffset < source.Length )
		{
			byte token = source[sourceOffset++];
			int literalLength = ReadLength( source, ref sourceOffset, token >> 4 );

			EnsureAvailable( source.Length, sourceOffset, literalLength, "literal" );
			EnsureAvailable( destination.Length, destinationOffset, literalLength, "literal output" );
			source.Slice( sourceOffset, literalLength ).CopyTo( destination[destinationOffset..] );
			sourceOffset += literalLength;
			destinationOffset += literalLength;

			// A final literal-only sequence is the normal terminator for a raw LZ4 block.
			if ( sourceOffset == source.Length )
				break;

			EnsureAvailable( source.Length, sourceOffset, sizeof(ushort), "match offset" );
			int matchOffset = source[sourceOffset] | (source[sourceOffset + 1] << 8);
			sourceOffset += sizeof(ushort);

			if ( matchOffset <= 0 || matchOffset > destinationOffset )
				throw new InvalidDataException( $"Invalid LZ4 match offset {matchOffset} at output offset {destinationOffset}." );

			int matchLength = checked(ReadLength( source, ref sourceOffset, token & 0x0F ) + 4);
			EnsureAvailable( destination.Length, destinationOffset, matchLength, "match output" );

			// Matches may overlap. Copying one byte at a time is simple, deterministic, and correct for
			// every offset; the CLR bounds checks are eliminated for the validated spans in practice.
			for ( int i = 0; i < matchLength; ++i )
				destination[destinationOffset + i] = destination[destinationOffset - matchOffset + i];

			destinationOffset += matchLength;
		}

		if ( sourceOffset != source.Length || destinationOffset != destination.Length )
		{
			throw new InvalidDataException(
				$"LZ4 block decoded {destinationOffset} of {destination.Length} bytes " +
				$"and consumed {sourceOffset} of {source.Length} bytes." );
		}
	}

	private static int ReadLength( ReadOnlySpan<byte> source, ref int offset, int initialLength )
	{
		int length = initialLength;
		if ( initialLength != 15 )
			return length;

		byte value;
		do
		{
			if ((uint)offset >= (uint)source.Length)
				throw new InvalidDataException( "Truncated LZ4 extended length." );

			value = source[offset++];
			length = checked(length + value);
		} while ( value == byte.MaxValue );

		return length;
	}

	private static void EnsureAvailable( int totalLength, int offset, int count, string description )
	{
		if ( offset < 0 || count < 0 || offset > totalLength || count > totalLength - offset )
			throw new InvalidDataException( $"Truncated or oversized LZ4 {description}." );
	}
}
