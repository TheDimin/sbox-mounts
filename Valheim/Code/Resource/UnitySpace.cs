namespace Sandbox.Mounting.Valheim;

internal static class UnitySpace
{
	public const float MetresToInches = 39.3701f;

	public static Vector3 Position( Vector3 value ) => new Vector3( value.z, -value.x, value.y ) * MetresToInches;
	public static Vector3 Direction( Vector3 value ) => new( value.z, -value.x, value.y );
	public static Vector3 Scale( Vector3 value ) => new( value.z, value.x, value.y );

	/// <summary>
	/// Converts an axial quaternion through the reflected Unity-to-s&amp;box basis.
	/// </summary>
	public static Rotation Rotation( Rotation value ) => new( -value.z, value.x, -value.y, value.w );

	public static Vector4 Tangent( Vector4 value )
	{
		Vector3 direction = Direction( new Vector3( value.x, value.y, value.z ) );
		return new Vector4( direction, -value.w );
	}
}
