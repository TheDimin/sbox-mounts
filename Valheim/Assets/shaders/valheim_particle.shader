HEADER
{
	Description = "Valheim translated particle";
}

FEATURES
{
	#include "common/features.hlsl"
	Feature( F_ADDITIVE, 0..1, "Rendering" );
}

MODES
{
	Forward();
}

COMMON
{
	#define S_TRANSLUCENT 1
	#define CUSTOM_MATERIAL_INPUTS
	#include "common/shared.hlsl"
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
	PixelInput MainVs( VertexInput v )
	{
		PixelInput i = ProcessVertex( v );
		i.vColor = v.vColor;
		return FinalizeVertex( i );
	}
}

PS
{
	#include "common/pixel.hlsl"
	StaticCombo( S_ADDITIVE, F_ADDITIVE, Sys( ALL ) );
	RenderState( BlendEnable, true );
	#if S_ADDITIVE
		RenderState( SrcBlend, SRC_ALPHA );
		RenderState( DstBlend, ONE );
	#else
		RenderState( SrcBlend, SRC_ALPHA );
		RenderState( DstBlend, INV_SRC_ALPHA );
	#endif
	RenderState( DepthWriteEnable, false );
	RenderState( CullMode, NONE );

	SamplerState g_sValheimSampler < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;
	CreateInputTexture2D( Color, Srgb, 8, "None", "_color", "Valheim,10/10", Default4( 1, 1, 1, 1 ) );
	Texture2D g_tColor < Channel( RGBA, Box( Color ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	float4 g_vColorTint < Default4( 1, 1, 1, 1 ); >;
	float2 g_vUvScroll < Default2( 0, 0 ); >;
	float g_flEmissionScale < Default( 1.0 ); Range( 0.0, 100.0 ); >;

	float4 MainPs( PixelInput i ) : SV_Target0
	{
		float2 uv = i.vTextureCoords.xy + g_vUvScroll * g_flTime;
		float4 color = Tex2DS( g_tColor, g_sValheimSampler, uv ) * g_vColorTint * i.vColor;
		return float4( color.rgb * g_flEmissionScale, color.a );
	}
}
