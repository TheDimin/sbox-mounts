HEADER
{
	Description = "Valheim translated surface";
}

FEATURES
{
	#include "common/features.hlsl"
	Feature( F_ALPHA_TEST, 0..1, "Rendering" );
	Feature( F_VALHEIM_WIND, 0..1, "Valheim" );
}

MODES
{
	Forward();
	Depth( S_MODE_DEPTH );
	ToolsShadingComplexity( "tools_shading_complexity.shader" );
}

COMMON
{
	#include "common/shared.hlsl"
	#define CUSTOM_MATERIAL_INPUTS
}

struct VertexInput
{
	#include "common/vertexinput.hlsl"
	float4 vColor : COLOR0 < Semantic( Color ); >;
};

struct PixelInput
{
	#include "common/pixelinput.hlsl"
	float4 vColor : COLOR0;
};

VS
{
	#include "common/vertex.hlsl"
	StaticCombo( S_VALHEIM_WIND, F_VALHEIM_WIND, Sys( ALL ) );

	float g_flWindStrength < Default( 0.0 ); Range( 0.0, 10.0 ); >;
	float g_flWindFrequency < Default( 1.0 ); Range( 0.0, 10.0 ); >;

	PixelInput MainVs( VertexInput v )
	{
		#if S_VALHEIM_WIND
			float weight = saturate( v.vColor.r );
			float phase = dot( v.vPositionOs.xy, float2( 0.037, 0.061 ) );
			v.vPositionOs.xy += g_vWindDirection.xy * sin( phase + g_flTime * g_flWindFrequency ) * g_flWindStrength * weight;
		#endif

		PixelInput i = ProcessVertex( v );
		i.vColor = v.vColor;
		return FinalizeVertex( i );
	}
}

PS
{
	#include "common/pixel.hlsl"
	StaticCombo( S_ALPHA_TEST, F_ALPHA_TEST, Sys( ALL ) );
	RenderState( CullMode, F_RENDER_BACKFACES ? NONE : DEFAULT );

	SamplerState g_sValheimSampler < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;

	CreateInputTexture2D( Albedo, Srgb, 8, "None", "_color", "Valheim,10/10", Default4( 1, 1, 1, 1 ) );
	CreateInputTexture2D( Normal, Linear, 8, "NormalizeNormals", "_normal", "Valheim,10/20", Default3( 0.5, 0.5, 1 ) );
	CreateInputTexture2D( MetallicGloss, Linear, 8, "None", "_mask", "Valheim,10/30", Default4( 0, 0, 0, 0.5 ) );
	CreateInputTexture2D( Occlusion, Linear, 8, "None", "_mask", "Valheim,10/40", Default1( 1 ) );
	CreateInputTexture2D( Emission, Srgb, 8, "None", "_color", "Valheim,10/50", Default3( 0, 0, 0 ) );

	Texture2D g_tAlbedo < Channel( RGBA, Box( Albedo ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tNormal < Channel( RGBA, Box( Normal ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
	Texture2D g_tMetallicGloss < Channel( RGBA, Box( MetallicGloss ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
	Texture2D g_tOcclusion < Channel( R, Box( Occlusion ), Linear ); OutputFormat( ATI1N ); SrgbRead( false ); >;
	Texture2D g_tEmission < Channel( RGB, Box( Emission ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;

	float4 g_vColorTint < Default4( 1, 1, 1, 1 ); >;
	float4 g_vEmissionColor < Default4( 0, 0, 0, 1 ); >;
	float g_flMetallic < Default( 0.0 ); Range( 0.0, 1.0 ); >;
	float g_flSmoothness < Default( 0.5 ); Range( 0.0, 1.0 ); >;
	float g_flNormalScale < Default( 1.0 ); Range( 0.0, 4.0 ); >;
	float g_flAlphaCutoff < Default( 0.5 ); Range( 0.0, 1.0 ); >;
	float g_flEmissionScale < Default( 1.0 ); Range( 0.0, 100.0 ); >;
	bool g_bDxt5Normal < Default( 0 ); >;

	float4 MainPs( PixelInput i ) : SV_Target0
	{
		float4 albedo = Tex2DS( g_tAlbedo, g_sValheimSampler, i.vTextureCoords.xy ) * g_vColorTint * i.vColor;
		#if S_ALPHA_TEST
			clip( albedo.a - g_flAlphaCutoff );
		#endif

		float4 packedNormal = Tex2DS( g_tNormal, g_sValheimSampler, i.vTextureCoords.xy );
		float3 normal = packedNormal.xyz;
		if ( g_bDxt5Normal )
		{
			normal.xy = float2( packedNormal.a, packedNormal.g );
			normal.z = sqrt( saturate( 1.0 - dot( normal.xy * 2.0 - 1.0, normal.xy * 2.0 - 1.0 ) ) ) * 0.5 + 0.5;
		}
		normal.xy = lerp( float2( 0.5, 0.5 ), normal.xy, g_flNormalScale );

		float4 metalGloss = Tex2DS( g_tMetallicGloss, g_sValheimSampler, i.vTextureCoords.xy );
		Material m = Material::Init();
		m.Albedo = albedo.rgb;
		m.Opacity = albedo.a;
		m.Normal = TransformNormal( normal, i.vNormalWs, i.vTangentUWs, i.vTangentVWs );
		m.Metalness = saturate( metalGloss.r * g_flMetallic );
		m.Roughness = 1.0 - saturate( metalGloss.a * g_flSmoothness );
		m.AmbientOcclusion = Tex2DS( g_tOcclusion, g_sValheimSampler, i.vTextureCoords.xy ).r;
		m.Emission = Tex2DS( g_tEmission, g_sValheimSampler, i.vTextureCoords.xy ).rgb * g_vEmissionColor.rgb * g_flEmissionScale;
		m.TintMask = 1;
		m.Transmission = 0;
		m.WorldTangentU = i.vTangentUWs;
		m.WorldTangentV = i.vTangentVWs;
		m.TextureCoords = i.vTextureCoords.xy;
		return ShadingModelStandard::Shade( i, m );
	}
}
