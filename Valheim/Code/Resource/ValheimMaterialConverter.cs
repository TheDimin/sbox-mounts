namespace Sandbox.Mounting.Valheim;

internal static class ValheimMaterialConverter
{
	private const string SurfaceShader = "shaders/valheim_surface.shader";
	private const string ParticleShader = "shaders/valheim_particle.shader";
	private const string WaterShader = "shaders/valheim_water.shader";
	private static Texture _normal;

	public static void Shutdown()
	{
		_normal = null;
	}

	public static Material Create( string resourcePath, ValheimMaterialData source, Action<string> reportIssue = null )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( source );
		MaterialFamily family = Classify( source );
		string shader = family switch
		{
			MaterialFamily.Water => WaterShader,
			MaterialFamily.Particle => ParticleShader,
			_ => SurfaceShader
		};

		Material material = Material.Create( resourcePath, shader );
		ValheimDiagnostics.Trace( "material-create", $"path='{resourcePath}', unity_shader='{source.ShaderName}', translated_shader='{shader}', family={family}, textures={source.Textures.Count}" );
		Color tint = ColorValue( source, Color.White, "_BaseColor", "_Color", "_TintColor" );
		material.Set( "g_vColorTint", tint );
		SetTexture( material, "g_tAlbedo", source, Texture.White, reportIssue, "_BaseMap", "_MainTex", "_MainTexture", "_Albedo" );

		if ( family == MaterialFamily.Water )
		{
			SetTexture( material, "g_tColor", source, Texture.White, reportIssue, "_BaseMap", "_MainTex", "_MainTexture" );
			SetTexture( material, "g_tNormal", source, DefaultNormal, reportIssue, "_BumpMap", "_NormalMap", "_Normal" );
			material.Set( "g_vColorTint", tint );
			material.Set( "g_vFlowDirection", Vector2Value( source, new Vector2( 0.03f, 0.01f ), "_FlowDirection", "_FlowDir", "_ScrollDirection" ) );
			material.Set( "g_flFlowSpeed", FloatValue( source, 1.0f, "_FlowSpeed", "_Speed" ) );
			material.Set( "g_flSmoothness", FloatValue( source, 0.9f, "_Glossiness", "_Smoothness" ) );
			return material;
		}

		if ( family == MaterialFamily.Particle )
		{
			SetTexture( material, "g_tColor", source, Texture.White, reportIssue, "_BaseMap", "_MainTex", "_MainTexture" );
			material.Set( "g_vColorTint", tint );
			material.Set( "g_vUvScroll", Vector2Value( source, Vector2.Zero, "_UVScroll", "_Scroll", "_ScrollSpeed" ) );
			material.Set( "g_flEmissionScale", FloatValue( source, 1.0f, "_EmissionStrength", "_Intensity" ) );
			bool additive = source.ShaderName.Contains( "add", StringComparison.OrdinalIgnoreCase )
				|| source.Keywords.Contains( "_ALPHAPREMULTIPLY_ON" );
			material.Set( "F_ADDITIVE", additive ? 1 : 0 );
			return material;
		}

		SetTexture( material, "g_tNormal", source, DefaultNormal, reportIssue, "_BumpMap", "_NormalMap", "_Normal" );
		SetTexture( material, "g_tMetallicGloss", source, Texture.Black, reportIssue, "_MetallicGlossMap", "_MetallicMap", "_MaskMap" );
		SetTexture( material, "g_tOcclusion", source, Texture.White, reportIssue, "_OcclusionMap", "_AOMap" );
		SetTexture( material, "g_tEmission", source, Texture.Black, reportIssue, "_EmissionMap", "_EmissiveMap" );
		material.Set( "g_flMetallic", FloatValue( source, source.Textures.ContainsKey( "_MetallicGlossMap" ) ? 1.0f : 0.0f, "_Metallic" ) );
		material.Set( "g_flSmoothness", FloatValue( source, 0.5f, "_Glossiness", "_Smoothness" ) );
		material.Set( "g_flNormalScale", FloatValue( source, 1.0f, "_BumpScale", "_NormalScale" ) );
		material.Set( "g_flAlphaCutoff", FloatValue( source, 0.5f, "_Cutoff", "_AlphaClip" ) );
		material.Set( "g_vEmissionColor", ColorValue( source, Color.White, "_EmissionColor", "_EmissiveColor" ) );
		material.Set( "g_flEmissionScale", FloatValue( source, 1.0f, "_EmissionStrength", "_EmissiveIntensity" ) );

		bool alphaTest = source.Keywords.Contains( "_ALPHATEST_ON" )
			|| source.RenderQueue is >= 2450 and < 3000
			|| source.Floats.TryGetValue( "_Cutoff", out _ );
		bool wind = ContainsAny( source.ShaderName, "vegetation", "grass", "plant", "leaf", "tree" );
		bool doubleSided = source.Floats.TryGetValue( "_Cull", out float cull ) && cull == 0
			|| ContainsAny( source.ShaderName, "vegetation", "grass", "particle" );
		material.Set( "F_ALPHA_TEST", alphaTest ? 1 : 0 );
		material.Set( "F_VALHEIM_WIND", wind ? 1 : 0 );
		material.Set( "F_RENDER_BACKFACES", doubleSided ? 1 : 0 );
		material.Set( "g_flWindStrength", FloatValue( source, wind ? 1.0f : 0.0f, "_WindStrength", "_Sway" ) );
		material.Set( "g_flWindFrequency", FloatValue( source, 1.0f, "_WindSpeed", "_SwaySpeed" ) );
		material.Set( "g_bDxt5Normal", HasTexture( source, "_BumpMap", "_NormalMap", "_Normal" ) ? 1 : 0 );
		return material;
	}

	private static MaterialFamily Classify( ValheimMaterialData source )
	{
		if ( ContainsAny( source.ShaderName, "water", "ocean" ) ) return MaterialFamily.Water;
		if ( source.RenderQueue >= 3000 || ContainsAny( source.ShaderName, "particle", "unlit", "distortion", "decal", "flow", "vfx" ) )
			return MaterialFamily.Particle;
		return MaterialFamily.Surface;
	}

	private static void SetTexture( Material material, string target, ValheimMaterialData source, Texture fallback, Action<string> reportIssue, params string[] aliases )
	{
		foreach ( string alias in aliases )
		{
			if ( !source.Textures.TryGetValue( alias, out string path ) || string.IsNullOrWhiteSpace( path ) ) continue;
			Texture texture = Texture.Load( path, false );
			bool useFallback = texture is null || !texture.IsValid || texture.IsError || ReferenceEquals( texture, Texture.Invalid );
			ValheimDiagnostics.Trace( "material-texture", $"material='{source.Name}', property='{alias}', target='{target}', path='{path}', valid={texture?.IsValid}, error={texture?.IsError}, fallback={useFallback}" );
			if ( useFallback ) reportIssue?.Invoke( $"Material '{source.Name}' texture '{alias}' at '{path}' failed to load and used a fallback." );
			material.Set( target, useFallback ? fallback : texture );
			return;
		}
		ValheimDiagnostics.Trace( "material-texture", $"material='{source.Name}', target='{target}', path=<missing>, fallback=true" );
		material.Set( target, fallback );
	}

	private static bool HasTexture( ValheimMaterialData source, params string[] aliases ) =>
		aliases.Any( alias => source.Textures.TryGetValue( alias, out string path ) && !string.IsNullOrWhiteSpace( path ) );

	private static float FloatValue( ValheimMaterialData source, float fallback, params string[] aliases )
	{
		foreach ( string alias in aliases ) if ( source.Floats.TryGetValue( alias, out float value ) ) return value;
		return fallback;
	}

	private static Color ColorValue( ValheimMaterialData source, Color fallback, params string[] aliases )
	{
		foreach ( string alias in aliases ) if ( source.Colors.TryGetValue( alias, out Color value ) ) return value;
		return fallback;
	}

	private static Vector2 Vector2Value( ValheimMaterialData source, Vector2 fallback, params string[] aliases )
	{
		foreach ( string alias in aliases )
		{
			if ( source.Colors.TryGetValue( alias, out Color value ) ) return new Vector2( value.r, value.g );
			bool hasX = source.Floats.TryGetValue( $"{alias}X", out float x );
			bool hasY = source.Floats.TryGetValue( $"{alias}Y", out float y );
			if ( hasX || hasY )
				return new Vector2( x, y );
		}
		return fallback;
	}

	private static bool ContainsAny( string value, params string[] values ) => values.Any( x => value.Contains( x, StringComparison.OrdinalIgnoreCase ) );

	private static Texture DefaultNormal => _normal ??= Texture.Create( 1, 1 ).WithData( new byte[] { 128, 128, 255, 255 } ).Finish();
	private enum MaterialFamily { Surface, Particle, Water }
}
