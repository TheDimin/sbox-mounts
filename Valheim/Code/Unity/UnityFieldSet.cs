using Sandbox.Mounting.Valheim.Unity.Serialized;

namespace Sandbox.Mounting.Valheim.Unity;

internal readonly struct UnityFieldSet
{
	private readonly TypeTreeReadResult _values;

	public UnityFieldSet( TypeTreeReadResult values )
	{
		_values = values ?? throw new ArgumentNullException( nameof(values) );
	}

	public IEnumerable<TypeTreeValueEntry> Find( string path ) => _values.Find( path );
	public bool Has( string path ) => _values.TryGetFirst( path, out _ );

	public string String( string path, string fallback = null ) => Try( path, out TypeTreeValue value ) && value.Kind == TypeTreeValueKind.String ? value.AsString() : fallback;
	public bool Boolean( string path, bool fallback = false ) => Try( path, out TypeTreeValue value ) && value.Kind == TypeTreeValueKind.Boolean ? value.AsBoolean() : fallback;

	public long Integer( string path, long fallback = 0 )
	{
		if ( !Try( path, out TypeTreeValue value ) ) return fallback;
		return value.Kind switch
		{
			TypeTreeValueKind.SignedInteger => value.AsInt64(),
			TypeTreeValueKind.UnsignedInteger when value.AsUInt64() <= long.MaxValue => (long)value.AsUInt64(),
			_ => fallback
		};
	}

	public ulong Unsigned( string path, ulong fallback = 0 )
	{
		if ( !Try( path, out TypeTreeValue value ) ) return fallback;
		return value.Kind switch
		{
			TypeTreeValueKind.UnsignedInteger => value.AsUInt64(),
			TypeTreeValueKind.SignedInteger when value.AsInt64() >= 0 => (ulong)value.AsInt64(),
			_ => fallback
		};
	}

	public float Float( string path, float fallback = 0 ) => Try( path, out TypeTreeValue value ) && value.Kind == TypeTreeValueKind.FloatingPoint
		? checked((float)value.AsDouble())
		: fallback;

	public byte[] Bytes( string path ) => Try( path, out TypeTreeValue value ) && value.Kind == TypeTreeValueKind.Bytes ? value.AsBytes() : [];
	public PPtr Pointer( string path ) => Try( path, out TypeTreeValue value ) && value.Kind == TypeTreeValueKind.Pointer ? value.AsPPtr() : default;

	public Vector2 Vector2( string path ) => new( Float( $"{path}.x" ), Float( $"{path}.y" ) );
	public Vector3 Vector3( string path ) => new( Float( $"{path}.x" ), Float( $"{path}.y" ), Float( $"{path}.z" ) );
	public Vector4 Vector4( string path ) => new( Float( $"{path}.x" ), Float( $"{path}.y" ), Float( $"{path}.z" ), Float( $"{path}.w" ) );
	public Color Color( string path ) => new( Float( $"{path}.r" ), Float( $"{path}.g" ), Float( $"{path}.b" ), Float( $"{path}.a", 1 ) );
	public Rotation Rotation( string path ) => new( Float( $"{path}.x" ), Float( $"{path}.y" ), Float( $"{path}.z" ), Float( $"{path}.w", 1 ) );

	public static int ArrayIndex( string actualPath, string arrayPath )
	{
		string prefix = arrayPath + "[";
		int start = actualPath.IndexOf( prefix, StringComparison.Ordinal );
		if ( start < 0 ) return -1;
		start += prefix.Length;
		int end = actualPath.IndexOf( ']', start );
		return end > start && int.TryParse( actualPath.AsSpan( start, end - start ), out int value ) ? value : -1;
	}

	public Dictionary<int, TypeTreeValue> Indexed( string normalizedPath, string arrayPath )
	{
		var result = new Dictionary<int, TypeTreeValue>();
		foreach ( TypeTreeValueEntry entry in Find( normalizedPath ) )
		{
			int index = ArrayIndex( entry.Path, arrayPath );
			if ( index >= 0 ) result[index] = entry.Value;
		}
		return result;
	}

	private bool Try( string path, out TypeTreeValue value ) => _values.TryGetFirst( path, out value );
}
