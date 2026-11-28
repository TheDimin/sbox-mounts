namespace Sandbox.Mounting.Valheim;

internal static class ValheimEffectConverter
{
	public static PrefabFile Create( string resourcePath, ValheimEffectData source )
	{
		ArgumentNullException.ThrowIfNull( source );
		var builder = new PrefabBuilder().WithName( resourcePath );
		using ( builder.Scope() )
		{
			BuildNode( source.Root, null );
		}
		return builder.Create();
	}

	private static GameObject BuildNode( ValheimEffectNode source, GameObject parent )
	{
		var gameObject = new GameObject( true, source.Name );
		if ( parent is not null ) gameObject.SetParent( parent, false );
		gameObject.LocalTransform = source.LocalTransform;

		for ( int i = 0; i < source.ParticleSystems.Count; ++i )
			BuildParticleSystem( gameObject, source.ParticleSystems[i], i );
		foreach ( ValheimEffectLightData light in source.Lights ) BuildLight( gameObject, light );
		foreach ( ValheimEffectAudioData audio in source.AudioSources ) BuildAudio( gameObject, audio );
		foreach ( ValheimEffectNode child in source.Children ) BuildNode( child, gameObject );
		return gameObject;
	}

	private static void BuildParticleSystem( GameObject parent, ValheimParticleData source, int index )
	{
		var go = new GameObject( true, $"particles_{index}" );
		go.SetParent( parent, false );
		var effect = go.Components.Create<ParticleEffect>( false );
		effect.MaxParticles = Math.Clamp( source.MaxParticles, 1, 100_000 );
		effect.Lifetime = Range( source.LifetimeMin, source.LifetimeMax );
		effect.PreWarm = source.Prewarm ? Math.Max( 0, source.Duration ) : 0;
		effect.StartDelay = Math.Max( 0, source.StartDelay );
		effect.InitialVelocity = source.Velocity * UnitySpace.MetresToInches;
		if ( !source.Velocity.IsNearZeroLength ) effect.LocalSpace = source.VelocityWorldSpace ? 0.0f : 1.0f;
		effect.StartVelocity = Range( source.SpeedMin * UnitySpace.MetresToInches, source.SpeedMax * UnitySpace.MetresToInches );
		effect.ApplyShape = true;
		effect.Scale = Range( source.SizeMin * UnitySpace.MetresToInches, source.SizeMax * UnitySpace.MetresToInches );
		effect.Stretch = Math.Max( 0, source.Stretch );
		effect.ApplyRotation = source.RotationMin != 0 || source.RotationMax != 0;
		effect.Roll = Range( source.RotationMin, source.RotationMax );
		effect.ApplyColor = true;
		effect.ApplyAlpha = true;
		effect.Tint = source.StartColor;
		effect.Force = !source.Force.IsNearZeroLength;
		effect.ForceDirection = source.Force.Normal;
		effect.ForceScale = source.Force.Length * UnitySpace.MetresToInches;
		effect.ForceSpace = source.ForceWorldSpace ? ParticleEffect.SimulationSpace.World : ParticleEffect.SimulationSpace.Local;
		effect.Collision = source.Collision;
		effect.Bounce = source.Bounce;

		var emitters = new List<ParticleEmitter>();
		float initialBurst = source.Bursts.Count == 0 ? 0 : source.Bursts[0].Count;
		emitters.Add( CreateEmitter( go, source, source.StartDelay + (source.Bursts.Count == 0 ? 0 : source.Bursts[0].Time), initialBurst, source.Rate ) );
		for ( int i = 1; i < source.Bursts.Count; ++i )
		{
			var burstGo = new GameObject( true, $"burst_{i}" );
			burstGo.SetParent( go, false );
			emitters.Add( CreateEmitter( burstGo, source, source.StartDelay + source.Bursts[i].Time, source.Bursts[i].Count, 0 ) );
		}

		effect.Enabled = true;
		BuildRenderer( go, source );
		foreach ( ParticleEmitter emitter in emitters ) emitter.Enabled = true;
	}

	private static ParticleEmitter CreateEmitter( GameObject go, ValheimParticleData source, float delay, float burst, float rate )
	{
		ParticleEmitter emitter = source.Shape switch
		{
			ValheimParticleShape.Sphere => go.Components.Create<ParticleSphereEmitter>( false ),
			ValheimParticleShape.Cone => go.Components.Create<ParticleConeEmitter>( false ),
			ValheimParticleShape.Ring => go.Components.Create<ParticleRingEmitter>( false ),
			_ => go.Components.Create<ParticleBoxEmitter>( false )
		};

		switch ( emitter )
		{
			case ParticleBoxEmitter box:
				box.Size = source.ShapeSize * UnitySpace.MetresToInches;
				break;
			case ParticleSphereEmitter sphere:
				sphere.Radius = source.ShapeRadius * UnitySpace.MetresToInches;
				sphere.Velocity = 0;
				break;
			case ParticleConeEmitter cone:
				cone.ConeAngle = source.ShapeAngle;
				cone.ConeNear = 0;
				cone.ConeFar = source.ShapeRadius * UnitySpace.MetresToInches;
				break;
			case ParticleRingEmitter ring:
				ring.Radius = source.ShapeRadius * UnitySpace.MetresToInches;
				ring.Thickness = Math.Min( source.ShapeSize.x, source.ShapeSize.y ) * UnitySpace.MetresToInches;
				break;
		}

		emitter.Loop = source.Loop;
		emitter.Duration = Math.Max( 0.01f, source.Duration );
		emitter.Delay = Math.Max( 0, delay );
		emitter.Burst = Math.Max( 0, burst );
		emitter.Rate = Math.Max( 0, rate );
		emitter.ResetEmitter();
		return emitter;
	}

	private static void BuildRenderer( GameObject go, ValheimParticleData source )
	{
		bool createdBaseRenderer = false;
		if ( source.Renderer == ValheimParticleRendererKind.Mesh && !string.IsNullOrWhiteSpace( source.ModelPath ) )
		{
			Model model = Model.Load( source.ModelPath );
			if ( model is not null && !model.IsError )
			{
				var renderer = go.Components.Create<ParticleModelRenderer>( false );
				renderer.Choices = [model];
				renderer.CastShadows = source.CastShadows;
				renderer.Enabled = true;
				createdBaseRenderer = true;
			}
		}

		if ( !createdBaseRenderer && source.Renderer != ValheimParticleRendererKind.Trail )
		{
			Texture texture = string.IsNullOrWhiteSpace( source.TexturePath ) ? Texture.White : Texture.Load( source.TexturePath, false );
			if ( texture is null || texture.IsError ) texture = Texture.White;
			Sprite spriteResource = Sprite.FromTexture( texture );
			spriteResource.EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" };
			var sprite = go.Components.Create<ParticleSpriteRenderer>( false );
			sprite.Sprite = spriteResource;
			sprite.Additive = source.Additive;
			sprite.Lighting = source.Lit;
			sprite.Shadows = source.CastShadows;
			sprite.FaceVelocity = source.Renderer == ValheimParticleRendererKind.StretchedBillboard;
			sprite.Enabled = true;
		}

		if ( source.Trails || source.Renderer == ValheimParticleRendererKind.Trail )
		{
			var trail = go.Components.Create<ParticleTrailRenderer>( false );
			trail.LifeTime = Math.Max( 0.01f, source.TrailLifetime );
			trail.PointDistance = Math.Max( 0.01f, source.TrailPointDistance * UnitySpace.MetresToInches );
			trail.Opaque = false;
			trail.CastShadows = source.CastShadows;
			trail.Enabled = true;
		}
	}

	private static void BuildLight( GameObject go, ValheimEffectLightData source )
	{
		var light = go.Components.Create<PointLight>( false );
		light.LightColor = source.Color * source.Intensity;
		light.Radius = source.Range * UnitySpace.MetresToInches;
		light.Shadows = source.Shadows;
		light.Enabled = true;
	}

	private static void BuildAudio( GameObject go, ValheimEffectAudioData source )
	{
		SoundFile file = SoundFile.Load( source.SoundPath );
		if ( file is null ) return;
		var soundEvent = new SoundEvent
		{
			Sounds = [file],
			Volume = source.Volume,
			DistanceAttenuation = source.Spatial,
			Distance = source.Range * UnitySpace.MetresToInches,
			OcclusionEnabled = false,
			ReverbEnabled = false
		};
		soundEvent.EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" };
		var sound = go.Components.Create<SoundPointComponent>( false );
		sound.SoundEvent = soundEvent;
		sound.PlayOnStart = true;
		sound.Repeat = source.Loop;
		sound.SoundOverride = true;
		sound.Volume = source.Volume;
		sound.Pitch = source.Pitch;
		sound.Enabled = true;
	}

	private static ParticleFloat Range( float minimum, float maximum ) => minimum.AlmostEqual( maximum ) ? minimum : new ParticleFloat( minimum, maximum );
}
