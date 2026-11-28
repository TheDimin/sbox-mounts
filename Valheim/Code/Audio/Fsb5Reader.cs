namespace Sandbox.Mounting.Valheim.Audio;

/// <summary>
/// Bounds-checked reader for FSB5 banks. Parsed samples retain slices of the supplied memory, so
/// callers must keep the memory owner alive while using the returned bank.
/// </summary>
internal static class Fsb5Reader
{
	private const int HeaderV0Size = 0x40;
	private const int HeaderV1Size = 0x3C;
	private const int MaxSamplesPerBank = 1_000_000;
	private const int MaxSampleFrames = 200_000_000;
	private const int MaxSampleHeaderBytes = 64 * 1024 * 1024;
	private const int MaxNameTableBytes = 64 * 1024 * 1024;
	private const int MaxNameBytes = 4 * 1024;

	private static readonly int[] Frequencies =
	[
		4000, 8000, 11000, 11025, 16000, 22050, 24000, 32000,
		44100, 48000, 96000
	];

	private sealed class SampleHeader
	{
		public int Channels;
		public int Frequency;
		public int SampleCount;
		public int DataOffset;
		public uint? LoopStart;
		public uint? LoopEndInclusive;
		public uint? VorbisSetupCrc;
	}

	public static bool TryRead( ReadOnlyMemory<byte> source, out Fsb5Bank bank, out string error )
	{
		bank = null;
		error = null;

		var data = source.Span;
		if ( data.Length < HeaderV1Size || !data[..4].SequenceEqual( "FSB5"u8 ) )
			return Fail( "The audio data is not an FSB5 bank.", out error );

		var version = BinaryPrimitives.ReadUInt32LittleEndian( data[4..] );
		var baseHeaderSize = version switch
		{
			0 => HeaderV0Size,
			1 => HeaderV1Size,
			_ => 0
		};

		if ( baseHeaderSize == 0 )
			return Fail( $"Unsupported FSB5 version {version}.", out error );

		if ( data.Length < baseHeaderSize )
			return Fail( "The FSB5 base header is truncated.", out error );

		var sampleCountRaw = BinaryPrimitives.ReadUInt32LittleEndian( data[8..] );
		var sampleHeaderSizeRaw = BinaryPrimitives.ReadUInt32LittleEndian( data[12..] );
		var nameTableSizeRaw = BinaryPrimitives.ReadUInt32LittleEndian( data[16..] );
		var sampleDataSizeRaw = BinaryPrimitives.ReadUInt32LittleEndian( data[20..] );
		var codec = (Fsb5Codec)BinaryPrimitives.ReadUInt32LittleEndian( data[24..] );
		var flags = version == 1 ? BinaryPrimitives.ReadUInt32LittleEndian( data[32..] ) : 0u;

		if ( sampleCountRaw > MaxSamplesPerBank )
			return Fail( $"FSB5 sample count {sampleCountRaw} exceeds the safety limit.", out error );
		if ( sampleHeaderSizeRaw > MaxSampleHeaderBytes )
			return Fail( $"FSB5 sample header table is too large ({sampleHeaderSizeRaw} bytes).", out error );
		if ( nameTableSizeRaw > MaxNameTableBytes )
			return Fail( $"FSB5 name table is too large ({nameTableSizeRaw} bytes).", out error );

		long sampleHeadersEndLong = (long)baseHeaderSize + sampleHeaderSizeRaw;
		long nameTableEndLong = sampleHeadersEndLong + nameTableSizeRaw;
		long declaredEndLong = nameTableEndLong + sampleDataSizeRaw;
		if ( declaredEndLong != data.Length )
			return Fail( $"FSB5 declared size {declaredEndLong} does not match input size {data.Length}.", out error );
		if ( declaredEndLong > int.MaxValue )
			return Fail( "FSB5 bank is too large for an in-memory AudioClip.", out error );

		var sampleCount = (int)sampleCountRaw;
		var sampleHeadersEnd = (int)sampleHeadersEndLong;
		var nameTableStart = sampleHeadersEnd;
		var nameTableEnd = (int)nameTableEndLong;
		var sampleDataStart = nameTableEnd;
		var sampleHeaders = new SampleHeader[sampleCount];
		var cursor = baseHeaderSize;

		for ( var i = 0; i < sampleHeaders.Length; ++i )
		{
			if ( cursor > sampleHeadersEnd - sizeof( ulong ) )
				return Fail( $"FSB5 sample header {i} is truncated.", out error );

			var encoded = BinaryPrimitives.ReadUInt64LittleEndian( data[cursor..] );
			cursor += sizeof( ulong );
			var frequencyId = (int)((encoded >> 1) & 0x0F);
			if ( frequencyId >= Frequencies.Length )
				return Fail( $"FSB5 sample {i} uses unsupported frequency id {frequencyId}.", out error );

			var header = new SampleHeader
			{
				Frequency = Frequencies[frequencyId],
				Channels = ((encoded >> 5) & 0x03) switch
				{
					0 => 1,
					1 => 2,
					2 => 6,
					3 => 8,
					_ => throw new InvalidOperationException()
				},
				DataOffset = checked((int)(((encoded >> 7) & 0x07FF_FFFF) << 5)),
				SampleCount = checked((int)((encoded >> 34) & 0x3FFF_FFFF))
			};

			if ( header.SampleCount > MaxSampleFrames )
				return Fail( $"FSB5 sample {i} has too many frames ({header.SampleCount}).", out error );

			var hasMoreChunks = (encoded & 1) != 0;
			while ( hasMoreChunks )
			{
				if ( cursor > sampleHeadersEnd - sizeof( uint ) )
					return Fail( $"FSB5 sample {i} chunk header is truncated.", out error );

				var encodedChunk = BinaryPrimitives.ReadUInt32LittleEndian( data[cursor..] );
				cursor += sizeof( uint );
				hasMoreChunks = (encodedChunk & 1) != 0;
				var chunkSize = (int)((encodedChunk >> 1) & 0x00FF_FFFF);
				var chunkType = (Fsb5SampleChunkType)(encodedChunk >> 25);
				if ( chunkSize > sampleHeadersEnd - cursor )
					return Fail( $"FSB5 sample {i} chunk {chunkType} exceeds the header table.", out error );

				var payload = data.Slice( cursor, chunkSize );
				if ( !TryApplyChunk( i, header, chunkType, payload, out error ) )
					return false;
				cursor += chunkSize;
			}

			sampleHeaders[i] = header;
		}

		if ( cursor != sampleHeadersEnd )
		{
			var padding = data[cursor..sampleHeadersEnd];
			if ( padding.Length > 31 || padding.IndexOfAnyExcept( (byte)0 ) >= 0 )
				return Fail( $"FSB5 sample header table has {padding.Length} invalid trailing bytes.", out error );
		}

		for ( var i = 0; i < sampleHeaders.Length; ++i )
		{
			var offset = sampleHeaders[i].DataOffset;
			if ( (offset & 0x1F) != 0 || offset > sampleDataSizeRaw )
				return Fail( $"FSB5 sample {i} has invalid data offset {offset}.", out error );
			if ( i > 0 && offset < sampleHeaders[i - 1].DataOffset )
				return Fail( $"FSB5 sample {i} data offsets are not ordered.", out error );
		}

		if ( nameTableSizeRaw != 0 && nameTableSizeRaw < sampleCountRaw * sizeof( uint ) )
			return Fail( "FSB5 name table is smaller than its offset table.", out error );

		var samples = new Fsb5Sample[sampleCount];
		for ( var i = 0; i < samples.Length; ++i )
		{
			var header = sampleHeaders[i];
			var dataEnd = i + 1 < sampleHeaders.Length ? sampleHeaders[i + 1].DataOffset : (int)sampleDataSizeRaw;
			var dataLength = dataEnd - header.DataOffset;
			var name = TryReadName( data, nameTableStart, nameTableEnd, i, out var parsedName, out error )
				? parsedName
				: null;
			if ( error is not null )
				return false;

			Fsb5Loop? loop = null;
			if ( header.LoopStart is uint loopStart && header.LoopEndInclusive is uint loopEnd &&
				loopStart < header.SampleCount && loopEnd >= loopStart && loopEnd < header.SampleCount )
			{
				loop = new Fsb5Loop( (int)loopStart, checked((int)loopEnd + 1) );
			}

			samples[i] = new Fsb5Sample(
				i,
				name,
				codec,
				flags,
				header.Channels,
				header.Frequency,
				header.SampleCount,
				loop,
				header.VorbisSetupCrc,
				source.Slice( sampleDataStart + header.DataOffset, dataLength ) );
		}

		bank = new Fsb5Bank( version, flags, codec, samples );
		return true;
	}

	private static bool TryApplyChunk(
		int sampleIndex,
		SampleHeader header,
		Fsb5SampleChunkType type,
		ReadOnlySpan<byte> payload,
		out string error )
	{
		error = null;
		switch ( type )
		{
			case Fsb5SampleChunkType.Channels:
				if ( payload.Length < sizeof( byte ) )
					return Fail( $"FSB5 sample {sampleIndex} channel chunk is truncated.", out error );
				header.Channels = payload[0];
				if ( header.Channels is < 1 or > 32 )
					return Fail( $"FSB5 sample {sampleIndex} has invalid channel count {header.Channels}.", out error );
				break;
			case Fsb5SampleChunkType.Frequency:
				if ( payload.Length < sizeof( uint ) )
					return Fail( $"FSB5 sample {sampleIndex} frequency chunk is truncated.", out error );
				header.Frequency = checked((int)BinaryPrimitives.ReadUInt32LittleEndian( payload ));
				if ( header.Frequency is < 1000 or > 768000 )
					return Fail( $"FSB5 sample {sampleIndex} has invalid frequency {header.Frequency}.", out error );
				break;
			case Fsb5SampleChunkType.Loop:
				if ( payload.Length < sizeof( uint ) )
					return Fail( $"FSB5 sample {sampleIndex} loop chunk is truncated.", out error );
				header.LoopStart = BinaryPrimitives.ReadUInt32LittleEndian( payload );
				if ( payload.Length >= sizeof( uint ) * 2 )
					header.LoopEndInclusive = BinaryPrimitives.ReadUInt32LittleEndian( payload[4..] );
				break;
			case Fsb5SampleChunkType.VorbisData:
				if ( payload.Length < sizeof( uint ) )
					return Fail( $"FSB5 sample {sampleIndex} Vorbis chunk is truncated.", out error );
				header.VorbisSetupCrc = BinaryPrimitives.ReadUInt32LittleEndian( payload );
				break;
		}

		return true;
	}

	private static bool TryReadName(
		ReadOnlySpan<byte> data,
		int tableStart,
		int tableEnd,
		int sampleIndex,
		out string name,
		out string error )
	{
		name = null;
		error = null;
		if ( tableStart == tableEnd )
			return true;

		var offsetPosition = tableStart + sampleIndex * sizeof( uint );
		if ( offsetPosition > tableEnd - sizeof( uint ) )
			return Fail( $"FSB5 name offset {sampleIndex} is outside the name table.", out error );

		var relativeOffset = BinaryPrimitives.ReadUInt32LittleEndian( data[offsetPosition..] );
		if ( relativeOffset >= tableEnd - tableStart )
			return Fail( $"FSB5 name {sampleIndex} has invalid offset {relativeOffset}.", out error );

		var start = tableStart + (int)relativeOffset;
		var available = Math.Min( tableEnd - start, MaxNameBytes + 1 );
		var terminator = data.Slice( start, available ).IndexOf( (byte)0 );
		if ( terminator < 0 )
			return Fail( $"FSB5 name {sampleIndex} is missing a terminator or exceeds {MaxNameBytes} bytes.", out error );

		try
		{
			name = new UTF8Encoding( false, true ).GetString( data.Slice( start, terminator ) );
			return true;
		}
		catch ( DecoderFallbackException )
		{
			return Fail( $"FSB5 name {sampleIndex} is not valid UTF-8.", out error );
		}
	}

	private static bool Fail( string message, out string error )
	{
		error = message;
		return false;
	}
}
