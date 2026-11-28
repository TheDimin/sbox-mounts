namespace Sandbox.Mounting.Valheim.Audio;

internal static class Fsb5ImaAdpcmDecoder
{
	private const int SamplesPerFramePerChannel = 64;
	private const int BytesPerFramePerChannel = 0x24;

	private static readonly int[] StepTable =
	[
		7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
		34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
		157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658,
		724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024,
		3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
		15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
	];

	private static readonly int[] IndexTable =
	[
		-1, -1, -1, -1, 2, 4, 6, 8,
		-1, -1, -1, -1, 2, 4, 6, 8
	];

	public static bool TryDecode( Fsb5Sample sample, int maximumDecodedBytes, out byte[] pcm, out string error )
	{
		pcm = null;
		error = null;
		if ( sample.Channels is < 1 or > 32 )
			return Fail( $"Unsupported FSB IMA channel count {sample.Channels}.", out error );

		long outputLength = (long)sample.SampleCount * sample.Channels * sizeof( short );
		if ( outputLength > maximumDecodedBytes || outputLength > int.MaxValue )
			return Fail( $"Decoded FSB IMA sample would require {outputLength} bytes.", out error );

		pcm = new byte[(int)outputLength];
		var encoded = sample.Data.Span;
		var frameSize = checked(BytesPerFramePerChannel * sample.Channels);
		var output = pcm.AsSpan();

		for ( var frameStart = 0; frameStart < sample.SampleCount; frameStart += SamplesPerFramePerChannel )
		{
			var blockIndex = frameStart / SamplesPerFramePerChannel;
			var blockOffset = checked(blockIndex * frameSize);
			var samplesInFrame = Math.Min( SamplesPerFramePerChannel, sample.SampleCount - frameStart );

			for ( var channel = 0; channel < sample.Channels; ++channel )
			{
				var historyOffset = sample.Channels <= 2
					? blockOffset + sizeof( int ) * channel
					: blockOffset + sizeof( short ) * channel;
				var stepOffset = sample.Channels <= 2
					? historyOffset + sizeof( short )
					: blockOffset + sizeof( short ) * sample.Channels + channel;

				if ( historyOffset > encoded.Length - sizeof( short ) || stepOffset >= encoded.Length )
					return Fail( $"FSB IMA frame {blockIndex} header is truncated.", out error );

				var history = (int)BinaryPrimitives.ReadInt16LittleEndian( encoded[historyOffset..] );
				var stepIndex = Math.Clamp( encoded[stepOffset], 0, StepTable.Length - 1 );
				WriteSample( output, frameStart, channel, sample.Channels, (short)history );

				for ( var sampleInFrame = 1; sampleInFrame < samplesInFrame; ++sampleInFrame )
				{
					var nibbleIndex = sampleInFrame - 1;
					var byteOffset = sample.Channels <= 2
						? blockOffset + 4 * sample.Channels + 4 * channel + 4 * sample.Channels * (nibbleIndex / 8) + (nibbleIndex % 8) / 2
						: blockOffset + 4 * sample.Channels + 2 * channel + 2 * sample.Channels * (nibbleIndex / 4) + (nibbleIndex % 4) / 2;

					if ( byteOffset >= encoded.Length )
						return Fail( $"FSB IMA frame {blockIndex} data is truncated.", out error );

					var nibble = (encoded[byteOffset] >> ((nibbleIndex & 1) * 4)) & 0x0F;
					ExpandNibble( nibble, ref history, ref stepIndex );
					WriteSample( output, frameStart + sampleInFrame, channel, sample.Channels, (short)history );
				}
			}
		}

		return true;
	}

	private static void ExpandNibble( int nibble, ref int history, ref int stepIndex )
	{
		var step = StepTable[stepIndex];
		var delta = step >> 3;
		if ( (nibble & 1) != 0 ) delta += step >> 2;
		if ( (nibble & 2) != 0 ) delta += step >> 1;
		if ( (nibble & 4) != 0 ) delta += step;
		if ( (nibble & 8) != 0 ) delta = -delta;

		history = Math.Clamp( history + delta, short.MinValue, short.MaxValue );
		stepIndex = Math.Clamp( stepIndex + IndexTable[nibble], 0, StepTable.Length - 1 );
	}

	private static void WriteSample( Span<byte> output, int frame, int channel, int channels, short value )
	{
		var offset = checked((frame * channels + channel) * sizeof( short ));
		BinaryPrimitives.WriteInt16LittleEndian( output[offset..], value );
	}

	private static bool Fail( string message, out string error )
	{
		error = message;
		return false;
	}
}
