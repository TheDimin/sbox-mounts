namespace Sandbox.Mounting.Valheim.Audio;

internal static class Fsb5VorbisOggMuxer
{
	private const int MaximumPacketCount = 4_000_000;
	private static ReadOnlySpan<byte> VorbisSignature => "vorbis"u8;

	private readonly record struct PacketRange( int Offset, int Length );
	private readonly record struct AudioPacket( PacketRange Range, long Granule );

	public static bool TryMux(
		Fsb5Sample sample,
		VorbisSetupRegistry setups,
		int maximumOutputBytes,
		out byte[] ogg,
		out string error )
	{
		ogg = null;
		error = null;
		if ( sample.VorbisSetupCrc is not uint setupCrc )
			return Fail( "FSB Vorbis sample is missing its setup CRC chunk.", out error );
		if ( !setups.TryResolve( setupCrc, out var setup, out error ) )
			return false;
		if ( sample.Channels is < 1 or > 255 )
			return Fail( $"Vorbis channel count {sample.Channels} is invalid.", out error );
		if ( sample.Frequency <= 0 )
			return Fail( $"Vorbis frequency {sample.Frequency} is invalid.", out error );
		if ( !TryReadPackets( sample.Data.Span, out var packets, out error ) )
			return false;

		var audioPackets = new List<AudioPacket>( packets.Count );
		var previousBlockSize = 0;
		long granule = 0;
		foreach ( var packet in packets )
		{
			var packetBytes = sample.Data.Span.Slice( packet.Offset, packet.Length );
			if ( !TryGetBlockSize( setup, packetBytes, out var blockSize, out error ) )
				return false;

			if ( previousBlockSize != 0 )
				granule += (previousBlockSize + blockSize) / 4;
			previousBlockSize = blockSize;
			if ( granule >= sample.SampleCount )
			{
				audioPackets.Add( new AudioPacket( packet, sample.SampleCount ) );
				break;
			}

			audioPackets.Add( new AudioPacket( packet, granule ) );
		}

		if ( audioPackets.Count == 0 )
			return Fail( "FSB Vorbis sample contains no audio packets.", out error );

		var last = audioPackets[^1];
		audioPackets[^1] = last with { Granule = sample.SampleCount };
		var serial = setupCrc ^ (uint)sample.SampleCount ^ ((uint)sample.Channels << 24) ^ (uint)sample.Frequency;
		var writer = new OggPageWriter( serial, maximumOutputBytes );

		var identification = BuildIdentificationPacket( sample, setup );
		var comment = BuildCommentPacket();
		if ( !writer.TryWritePacket( identification, 0, true, false, out error ) ||
			!writer.TryWritePacket( comment, 0, false, false, out error ) ||
			!writer.TryWritePacket( setup.Packet, 0, false, false, out error ) )
		{
			return false;
		}

		for ( var i = 0; i < audioPackets.Count; ++i )
		{
			var audioPacket = audioPackets[i];
			var bytes = sample.Data.Span.Slice( audioPacket.Range.Offset, audioPacket.Range.Length );
			if ( !writer.TryWritePacket( bytes, audioPacket.Granule, false, i == audioPackets.Count - 1, out error ) )
				return false;
		}

		ogg = writer.ToArray();
		return true;
	}

	private static byte[] BuildIdentificationPacket( Fsb5Sample sample, VorbisSetup setup )
	{
		var packet = new byte[30];
		packet[0] = 1;
		VorbisSignature.CopyTo( packet.AsSpan( 1 ) );
		BinaryPrimitives.WriteUInt32LittleEndian( packet.AsSpan( 7 ), 0 );
		packet[11] = (byte)sample.Channels;
		BinaryPrimitives.WriteInt32LittleEndian( packet.AsSpan( 12 ), sample.Frequency );
		// Maximum, nominal, and minimum bitrates remain unspecified (zero).
		packet[28] = (byte)((setup.LongBlockExponent << 4) | setup.ShortBlockExponent);
		packet[29] = 1;
		return packet;
	}

	private static byte[] BuildCommentPacket()
	{
		var vendor = "s&box Valheim mount"u8;
		var packet = new byte[7 + sizeof( uint ) + vendor.Length + sizeof( uint ) + 1];
		packet[0] = 3;
		VorbisSignature.CopyTo( packet.AsSpan( 1 ) );
		BinaryPrimitives.WriteUInt32LittleEndian( packet.AsSpan( 7 ), (uint)vendor.Length );
		vendor.CopyTo( packet.AsSpan( 11 ) );
		// User comment count remains zero.
		packet[^1] = 1;
		return packet;
	}

	private static bool TryReadPackets( ReadOnlySpan<byte> data, out List<PacketRange> packets, out string error )
	{
		packets = [];
		error = null;
		var cursor = 0;
		while ( cursor <= data.Length - sizeof( ushort ) )
		{
			var packetSize = BinaryPrimitives.ReadUInt16LittleEndian( data[cursor..] );
			cursor += sizeof( ushort );
			if ( packetSize is 0 or ushort.MaxValue )
				break;
			if ( packetSize > data.Length - cursor )
				return Fail( $"FSB Vorbis packet {packets.Count} is truncated.", out error );
			if ( packets.Count >= MaximumPacketCount )
				return Fail( $"FSB Vorbis packet count exceeds {MaximumPacketCount}.", out error );

			packets.Add( new PacketRange( cursor, packetSize ) );
			cursor += packetSize;
		}

		if ( packets.Count == 0 )
			return Fail( "FSB Vorbis sample contains no length-prefixed packets.", out error );

		// FSB aligns sample data offsets. Only zero padding is accepted after the packet stream.
		if ( data[cursor..].IndexOfAnyExcept( (byte)0 ) >= 0 )
			return Fail( "FSB Vorbis sample has non-zero trailing data after its packet stream.", out error );
		return true;
	}

	private static bool TryGetBlockSize( VorbisSetup setup, ReadOnlySpan<byte> packet, out int blockSize, out string error )
	{
		blockSize = 0;
		error = null;
		var reader = new VorbisLsbBitReader( packet );
		if ( !reader.TryRead( 1, out var packetType ) || packetType != 0 )
			return Fail( "FSB Vorbis audio packet has an invalid packet type bit.", out error );

		var mode = 0;
		if ( setup.ModeBits > 0 && !reader.TryRead( setup.ModeBits, out mode ) )
			return Fail( "FSB Vorbis audio packet is missing its mode number.", out error );
		if ( mode < 0 || mode >= setup.ModeBlockFlags.Count )
			return Fail( $"FSB Vorbis audio packet references invalid mode {mode}.", out error );

		var exponent = setup.ModeBlockFlags[mode] ? setup.LongBlockExponent : setup.ShortBlockExponent;
		blockSize = 1 << exponent;
		return true;
	}

	private static bool Fail( string message, out string error )
	{
		error = message;
		return false;
	}
}
