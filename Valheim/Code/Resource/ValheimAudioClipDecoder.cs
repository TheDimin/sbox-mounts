using Sandbox.Mounting.Valheim.Unity;

namespace Sandbox.Mounting.Valheim;

internal static class ValheimAudioClipDecoder
{
	public const int ClassId = 83;

	public static ValheimSoundData Decode( ValheimObjectHandle handle, bool loopByDefault )
	{
		if ( handle.Info.ClassId != ClassId )
			throw new InvalidDataException( $"Object {handle.Info.PathId} is not an AudioClip." );

		var fields = new UnityFieldSet( handle.Read(
			"m_Name",
			"m_SubsoundIndex",
			"m_Resource.m_Source",
			"m_Resource.m_Offset",
			"m_Resource.m_Size" ) );
		ulong size = fields.Unsigned( "m_Resource.m_Size" );
		if ( size == 0 ) throw new InvalidDataException( "AudioClip has no FSB5 resource data." );
		byte[] data = handle.ReadResource(
			fields.String( "m_Resource.m_Source", string.Empty ),
			fields.Unsigned( "m_Resource.m_Offset" ),
			size );
		return new ValheimSoundData(
			fields.String( "m_Name", $"audio_{handle.Info.PathId}" ),
			data,
			checked((int)fields.Integer( "m_SubsoundIndex" )),
			loopByDefault );
	}
}
