HEADER
{
	Description = "Valheim translated water";
}

FEATURES
{
	#include "common/features.hlsl"
}

MODES
{
	Forward();
	Depth();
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
};

struct PixelInput
{
	#include "common/pixelinput.hlsl"
};

VS
{
	#include "common/vertex.hlsl"
	PixelInput MainVs( VertexInput v )
	{
		return FinalizeVertex( ProcessVertex( v ) );
	}
}

PS
{
	#include "common/pixel.hlsl"
	RenderState( BlendEnable, true );
	RenderState( SrcBlend, SRC_ALPHA );
	RenderState( DstBlend, INV_SRC_ALPHA );
	RenderState( DepthWriteEnable, false );
	RenderState( CullMode, NONE );

	SamplerState g_sValheimSampler < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;
	CreateInputTexture2D( Color, Srgb, 8, "None", "_color", "Valheim,10/10", Default4( 0.08, 0.22, 0.28, 0.75 ) );
	CreateInputTexture2D( Normal, Linear, 8, "NormalizeNormals", "_normal", "Valheim,10/20", Default3( 0.5, 0.5, 1 ) );
	Texture2D g_tColor < Channel( RGBA, Box( Color ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
	Texture2D g_tNormal < Channel( RGBA, Box( Normal ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
	float4 g_vColorTint < Default4( 1, 1, 1, 1 ); >;
	float2 g_vFlowDirection < Default2( 0.03, 0.01 ); >;
	float g_flFlowSpeed < Default( 1.0 ); Range( 0.0, 10.0 ); >;
	float g_flSmoothness < Default( 0.9 ); Range( 0.0, 1.0 ); >;

	float4 MainPs( PixelInput i ) : SV_Target0
	{
		float2 flow = g_vFlowDirection * g_flTime * g_flFlowSpeed;
		float4 color = Tex2DS( g_tColor, g_sValheimSampler, i.vTextureCoords.xy + flow ) * g_vColorTint;
		float3 n0 = Tex2DS( g_tNormal, g_sValheimSampler, i.vTextureCoords.xy + flow ).xyz;
		float3 n1 = Tex2DS( g_tNormal, g_sValheimSampler, i.vTextureCoords.xy * 1.37 - flow * 0.73 ).xyz;
		Material m = Material::Init();
		m.Albedo = color.rgb;
		m.Opacity = color.a;
		m.Normal = TransformNormal( normalize( n0 + n1 - 1.0 ), i.vNormalWs, i.vTangentUWs, i.vTangentVWs );
		m.Roughness = 1.0 - g_flSmoothness;
		m.Metalness = 0;
		m.AmbientOcclusion = 1;
		m.Emission = 0;
		m.TintMask = 1;
		m.Transmission = 0;
		m.WorldTangentU = i.vTangentUWs;
		m.WorldTangentV = i.vTangentVWs;
		m.TextureCoords = i.vTextureCoords.xy;
		return ShadingModelStandard::Shade( i, m );
	}
}
