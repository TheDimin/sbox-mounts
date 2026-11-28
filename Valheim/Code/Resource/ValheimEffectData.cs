namespace Sandbox.Mounting.Valheim;

internal sealed class ValheimEffectData
{
	public required string Name { get; init; }
	public required ValheimEffectNode Root { get; init; }
}

internal sealed class ValheimEffectNode
{
	public required string Name { get; init; }
	public Transform LocalTransform { get; init; } = Transform.Zero;
	public List<ValheimEffectNode> Children { get; } = [];
	public List<ValheimParticleData> ParticleSystems { get; } = [];
	public List<ValheimEffectLightData> Lights { get; } = [];
	public List<ValheimEffectAudioData> AudioSources { get; } = [];
}

internal enum ValheimParticleShape { Box, Sphere, Cone, Ring }
internal enum ValheimParticleRendererKind { Billboard, StretchedBillboard, Mesh, Trail }

internal sealed class ValheimParticleData
{
	public float Duration { get; init; } = 5.0f;
	public float StartDelay { get; init; }
	public bool Loop { get; init; } = true;
	public bool Prewarm { get; init; }
	public int MaxParticles { get; init; } = 1000;
	public float LifetimeMin { get; init; } = 1.0f;
	public float LifetimeMax { get; init; } = 1.0f;
	public float SpeedMin { get; init; }
	public float SpeedMax { get; init; }
	public float SizeMin { get; init; } = 1.0f;
	public float SizeMax { get; init; } = 1.0f;
	public float RotationMin { get; init; }
	public float RotationMax { get; init; }
	public Color StartColor { get; init; } = Color.White;
	public Vector3 Velocity { get; init; }
	public bool VelocityWorldSpace { get; init; }
	public Vector3 Force { get; init; }
	public bool ForceWorldSpace { get; init; }
	public bool Collision { get; init; }
	public float Bounce { get; init; }
	public float Rate { get; init; }
	public List<ValheimParticleBurst> Bursts { get; } = [];
	public ValheimParticleShape Shape { get; init; }
	public Vector3 ShapeSize { get; init; } = Vector3.One;
	public float ShapeRadius { get; init; } = 1.0f;
	public float ShapeAngle { get; init; } = 25.0f;
	public ValheimParticleRendererKind Renderer { get; init; }
	public string TexturePath { get; init; }
	public string ModelPath { get; init; }
	public bool Additive { get; init; }
	public bool Lit { get; init; }
	public bool CastShadows { get; init; }
	public float Stretch { get; init; }
	public bool Trails { get; init; }
	public float TrailLifetime { get; init; } = 1.0f;
	public float TrailPointDistance { get; init; } = 0.2f;
}

internal readonly record struct ValheimParticleBurst( float Time, float Count );
internal readonly record struct ValheimEffectLightData( Color Color, float Range, float Intensity, bool Shadows );
internal readonly record struct ValheimEffectAudioData( string SoundPath, float Volume, float Pitch, bool Loop, bool Spatial, float Range );
