using Sandbox.Mounting.Valheim.Audio;

namespace Sandbox.Mounting.Valheim;

internal sealed record ValheimSoundData(
	string Name,
	byte[] FsbData,
	int SubsoundIndex,
	bool LoopByDefault );

/// <summary>
/// Fully managed FSB decode output that can safely cross from the worker decode
/// phase to main-thread SoundFile creation.
/// </summary>
internal sealed record ValheimDecodedSoundData(
	string Name,
	uint BankVersion,
	Fsb5Codec Codec,
	int SubsoundIndex,
	int SourceByteCount,
	uint? VorbisSetupCrc,
	Fsb5DecodedAudioFormat Format,
	byte[] Data,
	int Channels,
	int Frequency,
	int BitsPerSample,
	int SampleCount,
	Fsb5Loop? Loop,
	bool LoopByDefault );

internal static class ValheimSoundConverter
{
	private static readonly Lazy<VorbisSetupRegistry> VorbisSetups = new( ValheimVorbisSetupCatalog.CreateRegistry );

	public static ValheimDecodedSoundData Decode( ValheimSoundData source )
	{
		ArgumentNullException.ThrowIfNull( source );
		if ( !Fsb5Reader.TryRead( source.FsbData, out Fsb5Bank bank, out string readError ) )
			throw new InvalidDataException( readError );
		if ( source.SubsoundIndex < 0 || source.SubsoundIndex >= bank.Samples.Count )
			throw new InvalidDataException( $"AudioClip subsound index {source.SubsoundIndex} is outside the FSB5 sample table." );

		Fsb5Sample sample = bank.Samples[source.SubsoundIndex];
		if ( !Fsb5AudioDecoder.TryDecode( sample, VorbisSetups.Value, out Fsb5DecodedAudio decoded, out string decodeError ) )
			throw new NotSupportedException( decodeError );

		return new ValheimDecodedSoundData(
			source.Name,
			bank.Version,
			sample.Codec,
			source.SubsoundIndex,
			source.FsbData.Length,
			sample.VorbisSetupCrc,
			decoded.Format,
			decoded.Data,
			decoded.Channels,
			decoded.Frequency,
			decoded.BitsPerSample,
			decoded.SampleCount,
			decoded.Loop,
			source.LoopByDefault );
	}

	/// <summary>
	/// Compatibility entry point for mounts that have not yet adopted the split
	/// decode/create pipeline.
	/// </summary>
	public static SoundFile Create( string resourcePath, ValheimSoundData source ) =>
		Create( resourcePath, Decode( source ) );

	public static SoundFile Create( string resourcePath, ValheimDecodedSoundData source )
	{
		ArgumentNullException.ThrowIfNull( source );
		ThreadSafe.AssertIsMainThread();

		int loopStart = source.Loop?.Start ?? (source.LoopByDefault ? 0 : -1);
		int loopEnd = source.Loop?.EndExclusive ?? 0;
		bool loop = source.Loop is not null || source.LoopByDefault;
		if ( source.Format == Fsb5DecodedAudioFormat.OggVorbis )
		{
			return SoundFile.FromOgg( resourcePath, source.Data, new SoundFile.LoadOptions
			{
				Loop = loop,
				LoopStart = loopStart,
				LoopEnd = loopEnd
			} );
		}

		return SoundFile.FromPcm( resourcePath, source.Data, new SoundFile.PcmOptions
		{
			Channels = source.Channels,
			Rate = checked((uint)source.Frequency),
			Bits = source.BitsPerSample,
			Loop = loop,
			LoopStart = loopStart,
			LoopEnd = loopEnd
		} );
	}
}
