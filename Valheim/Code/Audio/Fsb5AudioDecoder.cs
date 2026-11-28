namespace Sandbox.Mounting.Valheim.Audio;

internal static class Fsb5AudioDecoder
{
	private const int MaximumDecodedBytes = 512 * 1024 * 1024;

	public static bool TryDecode(
		Fsb5Sample sample,
		VorbisSetupRegistry vorbisSetups,
		out Fsb5DecodedAudio decoded,
		out string error )
	{
		decoded = null;
		error = null;

		switch ( sample.Codec )
		{
			case Fsb5Codec.Pcm8:
				return TryCopyPcm( sample, 1, false, false, out decoded, out error );
			case Fsb5Codec.Pcm16:
				return TryCopyPcm( sample, 2, (sample.BankFlags & 1) != 0, false, out decoded, out error );
			case Fsb5Codec.Pcm32:
				return TryCopyPcm( sample, 4, (sample.BankFlags & 1) != 0, true, out decoded, out error );
			case Fsb5Codec.PcmFloat:
				return TryCopyPcm( sample, 4, (sample.BankFlags & 1) != 0, false, out decoded, out error );
			case Fsb5Codec.ImaAdpcm:
				if ( !Fsb5ImaAdpcmDecoder.TryDecode( sample, MaximumDecodedBytes, out var pcm, out error ) )
					return false;
				decoded = Create( sample, Fsb5DecodedAudioFormat.Pcm, pcm, 16 );
				return true;
			case Fsb5Codec.Vorbis:
				if ( vorbisSetups is null )
					return Fail( "A Vorbis setup registry is required to decode FSB Vorbis.", out error );
				if ( !Fsb5VorbisOggMuxer.TryMux( sample, vorbisSetups, MaximumDecodedBytes, out var ogg, out error ) )
					return false;
				decoded = Create( sample, Fsb5DecodedAudioFormat.OggVorbis, ogg, 0 );
				return true;
			default:
				return Fail( $"FSB5 codec {sample.Codec} is not supported by the Valheim mount.", out error );
		}
	}

	private static bool TryCopyPcm(
		Fsb5Sample sample,
		int bytesPerSample,
		bool bigEndian,
		bool integer32ToFloat,
		out Fsb5DecodedAudio decoded,
		out string error )
	{
		decoded = null;
		error = null;
		long expectedLength = (long)sample.SampleCount * sample.Channels * bytesPerSample;
		if ( expectedLength > MaximumDecodedBytes || expectedLength > int.MaxValue )
			return Fail( $"Decoded PCM sample would require {expectedLength} bytes.", out error );
		if ( sample.Data.Length < expectedLength )
			return Fail( $"PCM sample is truncated: expected {expectedLength} bytes, found {sample.Data.Length}.", out error );

		var output = sample.Data.Span[..(int)expectedLength].ToArray();
		if ( integer32ToFloat )
		{
			for ( var offset = 0; offset < output.Length; offset += sizeof( int ) )
			{
				var value = bigEndian
					? BinaryPrimitives.ReadInt32BigEndian( output.AsSpan( offset ) )
					: BinaryPrimitives.ReadInt32LittleEndian( output.AsSpan( offset ) );
				var normalized = value / 2147483648.0f;
				BinaryPrimitives.WriteInt32LittleEndian( output.AsSpan( offset ), BitConverter.SingleToInt32Bits( normalized ) );
			}
		}
		else if ( bigEndian && bytesPerSample > 1 )
		{
			for ( var offset = 0; offset < output.Length; offset += bytesPerSample )
				output.AsSpan( offset, bytesPerSample ).Reverse();
		}

		decoded = Create( sample, Fsb5DecodedAudioFormat.Pcm, output, bytesPerSample * 8 );
		return true;
	}

	private static Fsb5DecodedAudio Create(
		Fsb5Sample sample,
		Fsb5DecodedAudioFormat format,
		byte[] data,
		int bitsPerSample )
	{
		return new Fsb5DecodedAudio(
			format,
			data,
			sample.Channels,
			sample.Frequency,
			bitsPerSample,
			sample.SampleCount,
			sample.Loop );
	}

	private static bool Fail( string message, out string error )
	{
		error = message;
		return false;
	}
}
