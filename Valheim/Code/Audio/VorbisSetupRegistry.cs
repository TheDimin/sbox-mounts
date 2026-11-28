using System.Collections.Concurrent;

namespace Sandbox.Mounting.Valheim.Audio;

internal sealed class VorbisSetup
{
	private static ReadOnlySpan<byte> VorbisSetupPrefix => [5, (byte)'v', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'s'];

	public uint Crc { get; }
	public byte[] Packet { get; }
	public byte ShortBlockExponent { get; }
	public byte LongBlockExponent { get; }
	public IReadOnlyList<bool> ModeBlockFlags { get; }
	public int ModeBits { get; }

	private VorbisSetup(
		uint crc,
		byte[] packet,
		byte shortBlockExponent,
		byte longBlockExponent,
		bool[] modeBlockFlags )
	{
		Crc = crc;
		Packet = packet;
		ShortBlockExponent = shortBlockExponent;
		LongBlockExponent = longBlockExponent;
		ModeBlockFlags = modeBlockFlags;

		var value = modeBlockFlags.Length - 1;
		while ( value > 0 )
		{
			ModeBits++;
			value >>= 1;
		}
	}

	public static bool TryCreate(
		uint crc,
		ReadOnlySpan<byte> packet,
		int modeTableBitOffset,
		byte shortBlockExponent,
		byte longBlockExponent,
		out VorbisSetup setup,
		out string error )
	{
		setup = null;
		error = null;
		if ( packet.Length < VorbisSetupPrefix.Length || !packet[..VorbisSetupPrefix.Length].SequenceEqual( VorbisSetupPrefix ) )
			return Fail( $"Vorbis setup 0x{crc:X8} is missing the setup packet signature.", out error );
		if ( shortBlockExponent is < 6 or > 13 || longBlockExponent is < 6 or > 13 || shortBlockExponent > longBlockExponent )
			return Fail( $"Vorbis setup 0x{crc:X8} has invalid block exponents {shortBlockExponent}/{longBlockExponent}.", out error );
		if ( modeTableBitOffset < VorbisSetupPrefix.Length * 8 || modeTableBitOffset >= packet.Length * 8 )
			return Fail( $"Vorbis setup 0x{crc:X8} has invalid mode table bit offset {modeTableBitOffset}.", out error );

		var reader = new VorbisLsbBitReader( packet, modeTableBitOffset );
		if ( !reader.TryRead( 6, out var encodedModeCount ) )
			return Fail( $"Vorbis setup 0x{crc:X8} mode table is truncated.", out error );

		var modes = new bool[encodedModeCount + 1];
		for ( var i = 0; i < modes.Length; ++i )
		{
			if ( !reader.TryRead( 1, out var blockFlag ) ||
				!reader.TryRead( 16, out var windowType ) ||
				!reader.TryRead( 16, out var transformType ) ||
				!reader.TryRead( 8, out _ ) )
			{
				return Fail( $"Vorbis setup 0x{crc:X8} mode {i} is truncated.", out error );
			}

			if ( windowType != 0 || transformType != 0 )
				return Fail( $"Vorbis setup 0x{crc:X8} mode {i} uses reserved window or transform types.", out error );
			modes[i] = blockFlag != 0;
		}

		setup = new VorbisSetup( crc, packet.ToArray(), shortBlockExponent, longBlockExponent, modes );
		return true;
	}

	private static bool Fail( string message, out string error )
	{
		error = message;
		return false;
	}
}

/// <summary>
/// Thread-safe dispatch table for stripped FSB Vorbis setup packets. It deliberately has no
/// fallback: a CRC must identify an exact setup packet before compressed audio is reconstructed.
/// </summary>
internal sealed class VorbisSetupRegistry
{
	private readonly ConcurrentDictionary<uint, VorbisSetup> _setups = new();

	public IReadOnlyCollection<uint> KnownCrcs => _setups.Keys.ToArray();

	public bool TryRegister(
		uint crc,
		ReadOnlySpan<byte> packet,
		int modeTableBitOffset,
		out string error,
		byte shortBlockExponent = 8,
		byte longBlockExponent = 11 )
	{
		if ( !VorbisSetup.TryCreate(
			crc,
			packet,
			modeTableBitOffset,
			shortBlockExponent,
			longBlockExponent,
			out var setup,
			out error ) )
		{
			return false;
		}

		if ( !_setups.TryAdd( crc, setup ) )
		{
			error = $"Vorbis setup CRC 0x{crc:X8} is already registered.";
			return false;
		}

		return true;
	}

	public bool TryResolve( uint crc, out VorbisSetup setup, out string error )
	{
		if ( _setups.TryGetValue( crc, out setup ) )
		{
			error = null;
			return true;
		}

		error = $"No approved Vorbis setup packet is registered for CRC 0x{crc:X8}.";
		return false;
	}
}

internal ref struct VorbisLsbBitReader
{
	private readonly ReadOnlySpan<byte> _data;
	private int _bitOffset;

	public VorbisLsbBitReader( ReadOnlySpan<byte> data, int bitOffset = 0 )
	{
		_data = data;
		_bitOffset = bitOffset;
	}

	public bool TryRead( int bitCount, out int value )
	{
		value = 0;
		if ( bitCount is < 0 or > 24 || _bitOffset < 0 || bitCount > _data.Length * 8 - _bitOffset )
			return false;

		for ( var bit = 0; bit < bitCount; ++bit )
		{
			var sourceBit = _bitOffset + bit;
			value |= ((_data[sourceBit >> 3] >> (sourceBit & 7)) & 1) << bit;
		}

		_bitOffset += bitCount;
		return true;
	}
}
