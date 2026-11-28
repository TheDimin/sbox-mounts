namespace Sandbox.Mounting.Valheim.Audio;

/// <summary>Minimal Ogg framing writer. It emits one packet per one or more pages.</summary>
internal sealed class OggPageWriter
{
	private const uint Polynomial = 0x04C11DB7;
	private readonly MemoryStream _output = new();
	private readonly uint _serial;
	private readonly int _maximumBytes;
	private uint _sequence;

	public OggPageWriter( uint serial, int maximumBytes )
	{
		_serial = serial == 0 ? 1u : serial;
		_maximumBytes = maximumBytes;
	}

	public bool TryWritePacket(
		ReadOnlySpan<byte> packet,
		long granulePosition,
		bool beginningOfStream,
		bool endOfStream,
		out string error )
	{
		error = null;
		var packetOffset = 0;
		var continued = false;
		Span<byte> lacing = stackalloc byte[255];

		do
		{
			var segmentCount = 0;
			var bodyStart = packetOffset;
			var completesPacket = false;

			while ( segmentCount < lacing.Length )
			{
				var remaining = packet.Length - packetOffset;
				if ( remaining >= 255 )
				{
					lacing[segmentCount++] = 255;
					packetOffset += 255;
					continue;
				}

				lacing[segmentCount++] = (byte)remaining;
				packetOffset += remaining;
				completesPacket = true;
				break;
			}

			var bodyLength = packetOffset - bodyStart;
			var header = new byte[27 + segmentCount];
			"OggS"u8.CopyTo( header );
			header[4] = 0;
			header[5] = (byte)((continued ? 1 : 0) |
				(beginningOfStream && !continued ? 2 : 0) |
				(endOfStream && completesPacket ? 4 : 0));
			BinaryPrimitives.WriteInt64LittleEndian( header.AsSpan( 6 ), completesPacket ? granulePosition : -1 );
			BinaryPrimitives.WriteUInt32LittleEndian( header.AsSpan( 14 ), _serial );
			BinaryPrimitives.WriteUInt32LittleEndian( header.AsSpan( 18 ), _sequence++ );
			header[26] = (byte)segmentCount;
			lacing[..segmentCount].CopyTo( header.AsSpan( 27 ) );

			var body = packet.Slice( bodyStart, bodyLength );
			var requiredLength = (long)header.Length + body.Length;
			if ( requiredLength > _maximumBytes - _output.Length )
			{
				error = $"Reconstructed Ogg exceeds the {_maximumBytes} byte safety limit.";
				return false;
			}

			var checksum = CalculateChecksum( header, body );
			BinaryPrimitives.WriteUInt32LittleEndian( header.AsSpan( 22 ), checksum );
			_output.Write( header );
			_output.Write( body );
			continued = true;

			if ( completesPacket )
				break;
		}
		while ( true );

		return true;
	}

	public byte[] ToArray() => _output.ToArray();

	private static uint CalculateChecksum( ReadOnlySpan<byte> header, ReadOnlySpan<byte> body )
	{
		var checksum = UpdateChecksum( 0, header );
		return UpdateChecksum( checksum, body );
	}

	private static uint UpdateChecksum( uint checksum, ReadOnlySpan<byte> data )
	{
		foreach ( var value in data )
		{
			checksum ^= (uint)value << 24;
			for ( var bit = 0; bit < 8; ++bit )
				checksum = (checksum & 0x8000_0000) != 0 ? (checksum << 1) ^ Polynomial : checksum << 1;
		}

		return checksum;
	}
}
