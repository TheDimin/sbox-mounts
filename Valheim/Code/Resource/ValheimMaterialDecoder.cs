using Sandbox.Mounting.Valheim.Unity;
using Sandbox.Mounting.Valheim.Unity.Serialized;

namespace Sandbox.Mounting.Valheim;

internal static class ValheimMaterialDecoder
{
	public const int ClassId = 21;

	public static ValheimMaterialData Decode( ValheimObjectHandle handle )
	{
		if ( handle.Info.ClassId != ClassId )
			throw new InvalidDataException( $"Object {handle.Info.PathId} is not a Material." );

		var fields = new UnityFieldSet( handle.Read(
			"m_Name",
			"m_Shader",
			"m_ValidKeywords[]",
			"m_CustomRenderQueue",
			"m_DoubleSidedGI",
			"m_SavedProperties.m_TexEnvs[].first",
			"m_SavedProperties.m_TexEnvs[].second.m_Texture",
			"m_SavedProperties.m_Floats[].first",
			"m_SavedProperties.m_Floats[].second",
			"m_SavedProperties.m_Ints[].first",
			"m_SavedProperties.m_Ints[].second",
			"m_SavedProperties.m_Colors[].first",
			"m_SavedProperties.m_Colors[].second.r",
			"m_SavedProperties.m_Colors[].second.g",
			"m_SavedProperties.m_Colors[].second.b",
			"m_SavedProperties.m_Colors[].second.a" ) );

		var material = new ValheimMaterialData
		{
			Name = fields.String( "m_Name", $"material_{handle.Info.PathId}" ),
			ShaderName = ReadShaderName( handle, fields.Pointer( "m_Shader" ) ),
			RenderQueue = checked((int)fields.Integer( "m_CustomRenderQueue", -1 ))
		};
		if ( fields.Boolean( "m_DoubleSidedGI" ) ) material.Floats["_Cull"] = 0;

		foreach ( TypeTreeValueEntry entry in fields.Find( "m_ValidKeywords[]" ) )
			if ( entry.Value.Kind == TypeTreeValueKind.String ) material.Keywords.Add( entry.Value.AsString() );

		ReadFloats( fields, "m_SavedProperties.m_Floats", material.Floats );
		ReadFloats( fields, "m_SavedProperties.m_Ints", material.Floats );
		ReadColors( fields, material.Colors );
		ReadTextures( handle, fields, material.Textures );
		return material;
	}

	private static string ReadShaderName( ValheimObjectHandle owner, PPtr pointer )
	{
		ValheimObjectHandle shader;
		try { shader = owner.Resolve( pointer ); }
		catch ( FileNotFoundException ) { return string.Empty; }
		if ( shader is null ) return string.Empty;
		return shader.ReadLeadingString( "m_Name" );
	}

	private static void ReadFloats( UnityFieldSet fields, string arrayPath, Dictionary<string, float> target )
	{
		var names = Indexed( fields, $"{arrayPath}[].first", arrayPath );
		var values = Indexed( fields, $"{arrayPath}[].second", arrayPath );
		foreach ( var (index, nameValue) in names )
		{
			if ( nameValue.Kind != TypeTreeValueKind.String || !values.TryGetValue( index, out TypeTreeValue value ) ) continue;
			float number = value.Kind switch
			{
				TypeTreeValueKind.FloatingPoint => (float)value.AsDouble(),
				TypeTreeValueKind.SignedInteger => value.AsInt64(),
				TypeTreeValueKind.UnsignedInteger => value.AsUInt64(),
				_ => 0
			};
			target[nameValue.AsString()] = number;
		}
	}

	private static void ReadColors( UnityFieldSet fields, Dictionary<string, Color> target )
	{
		const string arrayPath = "m_SavedProperties.m_Colors";
		var names = Indexed( fields, $"{arrayPath}[].first", arrayPath );
		var red = Indexed( fields, $"{arrayPath}[].second.r", arrayPath );
		var green = Indexed( fields, $"{arrayPath}[].second.g", arrayPath );
		var blue = Indexed( fields, $"{arrayPath}[].second.b", arrayPath );
		var alpha = Indexed( fields, $"{arrayPath}[].second.a", arrayPath );
		foreach ( var (index, nameValue) in names )
		{
			if ( nameValue.Kind != TypeTreeValueKind.String ) continue;
			target[nameValue.AsString()] = new Color(
				Float( red, index ),
				Float( green, index ),
				Float( blue, index ),
				Float( alpha, index, 1 ) );
		}
	}

	private static void ReadTextures( ValheimObjectHandle owner, UnityFieldSet fields, Dictionary<string, string> target )
	{
		const string arrayPath = "m_SavedProperties.m_TexEnvs";
		var names = Indexed( fields, $"{arrayPath}[].first", arrayPath );
		var pointers = Indexed( fields, $"{arrayPath}[].second.m_Texture", arrayPath );
		foreach ( var (index, nameValue) in names )
		{
			if ( nameValue.Kind != TypeTreeValueKind.String || !pointers.TryGetValue( index, out TypeTreeValue pointerValue ) || pointerValue.Kind != TypeTreeValueKind.Pointer ) continue;
			ValheimObjectHandle texture;
			try { texture = owner.Resolve( pointerValue.AsPPtr() ); }
			catch ( FileNotFoundException ) { continue; }
			string mountedPath = texture?.FindMountedPath( ValheimAssetKind.Texture );
			if ( mountedPath is not null ) target[nameValue.AsString()] = mountedPath;
		}
	}

	private static Dictionary<int, TypeTreeValue> Indexed( UnityFieldSet fields, string normalizedPath, string arrayPath )
	{
		var result = new Dictionary<int, TypeTreeValue>();
		foreach ( TypeTreeValueEntry entry in fields.Find( normalizedPath ) )
		{
			int index = UnityFieldSet.ArrayIndex( entry.Path, arrayPath );
			if ( index >= 0 ) result[index] = entry.Value;
		}
		return result;
	}

	private static float Float( Dictionary<int, TypeTreeValue> values, int index, float fallback = 0 )
	{
		return values.TryGetValue( index, out TypeTreeValue value ) && value.Kind == TypeTreeValueKind.FloatingPoint
			? (float)value.AsDouble()
			: fallback;
	}
}
