namespace Sandbox.Mounting.Valheim.Audio;

internal enum Fsb5Codec : uint
{
	None = 0,
	Pcm8 = 1,
	Pcm16 = 2,
	Pcm24 = 3,
	Pcm32 = 4,
	PcmFloat = 5,
	GcAdpcm = 6,
	ImaAdpcm = 7,
	Vag = 8,
	Hevag = 9,
	Xma = 10,
	Mpeg = 11,
	Celt = 12,
	Atrac9 = 13,
	Xwma = 14,
	Vorbis = 15,
	Fadpcm = 16,
	Opus = 17
}

internal enum Fsb5SampleChunkType : byte
{
	Channels = 1,
	Frequency = 2,
	Loop = 3,
	Comment = 4,
	XmaSeek = 6,
	DspCoefficients = 7,
	Atrac9Config = 9,
	XwmaData = 10,
	VorbisData = 11,
	PeakVolume = 13,
	VorbisIntraLayers = 14,
	OpusDataLength = 15
}

internal readonly record struct Fsb5Loop( int Start, int EndExclusive );

internal sealed class Fsb5Sample
{
	public int Index { get; }
	public string Name { get; }
	public Fsb5Codec Codec { get; }
	public uint BankFlags { get; }
	public int Channels { get; }
	public int Frequency { get; }
	public int SampleCount { get; }
	public Fsb5Loop? Loop { get; }
	public uint? VorbisSetupCrc { get; }
	public ReadOnlyMemory<byte> Data { get; }

	internal Fsb5Sample(
		int index,
		string name,
		Fsb5Codec codec,
		uint bankFlags,
		int channels,
		int frequency,
		int sampleCount,
		Fsb5Loop? loop,
		uint? vorbisSetupCrc,
		ReadOnlyMemory<byte> data )
	{
		Index = index;
		Name = name;
		Codec = codec;
		BankFlags = bankFlags;
		Channels = channels;
		Frequency = frequency;
		SampleCount = sampleCount;
		Loop = loop;
		VorbisSetupCrc = vorbisSetupCrc;
		Data = data;
	}
}

internal sealed class Fsb5Bank
{
	public uint Version { get; }
	public uint Flags { get; }
	public Fsb5Codec Codec { get; }
	public IReadOnlyList<Fsb5Sample> Samples { get; }

	internal Fsb5Bank( uint version, uint flags, Fsb5Codec codec, IReadOnlyList<Fsb5Sample> samples )
	{
		Version = version;
		Flags = flags;
		Codec = codec;
		Samples = samples;
	}
}

internal enum Fsb5DecodedAudioFormat
{
	Pcm,
	OggVorbis
}

/// <summary>
/// Decoder-neutral output. PCM bytes are interleaved and little-endian. Thirty-two bit PCM is
/// represented as IEEE float because that is the 32-bit input expected by SoundFile.FromPcm.
/// </summary>
internal sealed class Fsb5DecodedAudio
{
	public Fsb5DecodedAudioFormat Format { get; }
	public byte[] Data { get; }
	public int Channels { get; }
	public int Frequency { get; }
	public int BitsPerSample { get; }
	public int SampleCount { get; }
	public Fsb5Loop? Loop { get; }

	internal Fsb5DecodedAudio(
		Fsb5DecodedAudioFormat format,
		byte[] data,
		int channels,
		int frequency,
		int bitsPerSample,
		int sampleCount,
		Fsb5Loop? loop )
	{
		Format = format;
		Data = data;
		Channels = channels;
		Frequency = frequency;
		BitsPerSample = bitsPerSample;
		SampleCount = sampleCount;
		Loop = loop;
	}
}
