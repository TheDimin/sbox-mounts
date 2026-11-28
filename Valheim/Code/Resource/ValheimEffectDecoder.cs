using Sandbox.Mounting.Valheim.Unity;
using Sandbox.Mounting.Valheim.Unity.Serialized;

namespace Sandbox.Mounting.Valheim;

internal static class ValheimEffectDecoder
{
	private const int GameObjectClassId = 1;
	private const int TransformClassId = 4;
	private const int AudioSourceClassId = 82;
	private const int LightClassId = 108;
	private const int ParticleSystemClassId = 198;
	private const int ParticleRendererClassId = 199;

	public static ValheimEffectData Decode( ValheimAssetSet asset )
	{
		ArgumentNullException.ThrowIfNull( asset );
		ValheimObjectHandle root = asset.Main.Info.ClassId == GameObjectClassId ? asset.Main : FindRootGameObject( asset );
		if ( root is null )
		{
			return new ValheimEffectData
			{
				Name = Path.GetFileNameWithoutExtension( asset.Location.SourcePath ),
				Root = new ValheimEffectNode { Name = Path.GetFileNameWithoutExtension( asset.Location.SourcePath ) }
			};
		}

		var visited = new HashSet<(string, long)>();
		return new ValheimEffectData
		{
			Name = Path.GetFileNameWithoutExtension( asset.Location.SourcePath ),
			Root = ReadGameObject( root, visited, 0 )
		};
	}

	private static ValheimObjectHandle FindRootGameObject( ValheimAssetSet asset )
	{
		foreach ( ValheimObjectHandle gameObject in asset.OfClass( GameObjectClassId ) )
		{
			ValheimObjectHandle transform = Components( gameObject ).FirstOrDefault( x => x.Info.ClassId == TransformClassId );
			if ( transform is null ) continue;
			var fields = new UnityFieldSet( transform.Read( "m_Father" ) );
			if ( fields.Pointer( "m_Father" ).IsNull ) return gameObject;
		}
		return asset.OfClass( GameObjectClassId ).FirstOrDefault();
	}

	private static ValheimEffectNode ReadGameObject( ValheimObjectHandle gameObject, HashSet<(string, long)> visited, int depth )
	{
		if ( depth > 256 || !visited.Add( (gameObject.File.Identity, gameObject.Info.PathId) ) )
			return new ValheimEffectNode { Name = "cycle" };

		ValheimObjectHandle[] components = Components( gameObject );
		ValheimObjectHandle transform = components.FirstOrDefault( x => x.Info.ClassId == TransformClassId );
		var gameObjectFields = new UnityFieldSet( gameObject.Read( "m_Name" ) );
		var node = new ValheimEffectNode
		{
			Name = gameObjectFields.String( "m_Name", $"effect_{gameObject.Info.PathId}" ),
			LocalTransform = transform is null ? Transform.Zero : ReadTransform( transform )
		};

		ValheimObjectHandle renderer = components.FirstOrDefault( x => x.Info.ClassId == ParticleRendererClassId );
		foreach ( ValheimObjectHandle component in components )
		{
			switch ( component.Info.ClassId )
			{
				case ParticleSystemClassId:
					node.ParticleSystems.Add( ReadParticleSystem( component, renderer ) );
					break;
				case AudioSourceClassId:
					if ( ReadAudioSource( component ) is { } audio ) node.AudioSources.Add( audio );
					break;
				case LightClassId:
					node.Lights.Add( ReadLight( component ) );
					break;
			}
		}

		if ( transform is not null )
		{
			var fields = new UnityFieldSet( transform.Read( "m_Children[]" ) );
			foreach ( ValheimObjectHandle childTransform in ReadPointerArray( transform, fields, "m_Children[]" ) )
			{
				if ( childTransform?.Info.ClassId != TransformClassId ) continue;
				var childFields = new UnityFieldSet( childTransform.Read( "m_GameObject" ) );
				ValheimObjectHandle child = childTransform.Resolve( childFields.Pointer( "m_GameObject" ) );
				if ( child?.Info.ClassId == GameObjectClassId ) node.Children.Add( ReadGameObject( child, visited, depth + 1 ) );
			}
		}
		return node;
	}

	private static Transform ReadTransform( ValheimObjectHandle transform )
	{
		var fields = new UnityFieldSet( transform.Read(
			"m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z",
			"m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w",
			"m_LocalScale.x", "m_LocalScale.y", "m_LocalScale.z" ) );
		return new Transform(
			UnitySpace.Position( fields.Vector3( "m_LocalPosition" ) ),
			UnitySpace.Rotation( fields.Rotation( "m_LocalRotation" ) ),
			UnitySpace.Scale( fields.Vector3( "m_LocalScale" ) ) );
	}

	private static ValheimParticleData ReadParticleSystem( ValheimObjectHandle particle, ValheimObjectHandle renderer )
	{
		var fields = new UnityFieldSet( particle.Read(
			"lengthInSec", "looping", "prewarm", "startDelay.scalar", "InitialModule.maxNumParticles",
			"InitialModule.startLifetime.scalar", "InitialModule.startLifetime.minScalar",
			"InitialModule.startSpeed.scalar", "InitialModule.startSpeed.minScalar",
			"InitialModule.startSize.scalar", "InitialModule.startSize.minScalar",
			"InitialModule.startRotation.scalar", "InitialModule.startRotation.minScalar",
			"InitialModule.startColor.maxColor.r", "InitialModule.startColor.maxColor.g", "InitialModule.startColor.maxColor.b", "InitialModule.startColor.maxColor.a",
			"ShapeModule.type", "ShapeModule.m_Scale.x", "ShapeModule.m_Scale.y", "ShapeModule.m_Scale.z", "ShapeModule.radius.scalar", "ShapeModule.angle.scalar",
			"EmissionModule.rateOverTime.scalar", "EmissionModule.m_Bursts[].time", "EmissionModule.m_Bursts[].countCurve.scalar", "EmissionModule.m_Bursts[].countCurve.minScalar",
			"ColorModule.enabled",
			"VelocityModule.enabled", "VelocityModule.x.minMaxState", "VelocityModule.x.scalar", "VelocityModule.x.minScalar",
			"VelocityModule.y.minMaxState", "VelocityModule.y.scalar", "VelocityModule.y.minScalar",
			"VelocityModule.z.minMaxState", "VelocityModule.z.scalar", "VelocityModule.z.minScalar", "VelocityModule.inWorldSpace",
			"ForceModule.enabled", "ForceModule.x.minMaxState", "ForceModule.x.scalar", "ForceModule.x.minScalar",
			"ForceModule.y.minMaxState", "ForceModule.y.scalar", "ForceModule.y.minScalar",
			"ForceModule.z.minMaxState", "ForceModule.z.scalar", "ForceModule.z.minScalar", "ForceModule.inWorldSpace",
			"CollisionModule.enabled", "CollisionModule.type", "CollisionModule.collisionMode",
			"CollisionModule.m_Bounce.minMaxState", "CollisionModule.m_Bounce.scalar", "CollisionModule.m_Bounce.minScalar",
			"TrailModule.enabled", "TrailModule.ratio", "TrailModule.lifetime.minMaxState", "TrailModule.lifetime.scalar", "TrailModule.lifetime.minScalar",
			"TrailModule.minVertexDistance" ) );

		ReadRenderer( renderer, out ValheimParticleRendererKind rendererKind, out string texture, out string model, out bool additive, out bool lit, out bool shadows, out float stretch );
		int shapeType = checked((int)fields.Integer( "ShapeModule.type" ));
		bool velocityEnabled = fields.Boolean( "VelocityModule.enabled" );
		Vector3 velocity = velocityEnabled
			? UnitySpace.Direction( new Vector3(
				ReadConstantCurveAverage( fields, "VelocityModule.x" ),
				ReadConstantCurveAverage( fields, "VelocityModule.y" ),
				ReadConstantCurveAverage( fields, "VelocityModule.z" ) ) )
			: Vector3.Zero;
		bool forceEnabled = fields.Boolean( "ForceModule.enabled" );
		Vector3 force = forceEnabled
			? UnitySpace.Direction( new Vector3(
				ReadConstantCurveAverage( fields, "ForceModule.x" ),
				ReadConstantCurveAverage( fields, "ForceModule.y" ),
				ReadConstantCurveAverage( fields, "ForceModule.z" ) ) )
			: Vector3.Zero;
		bool collision = fields.Boolean( "CollisionModule.enabled" ) &&
			fields.Integer( "CollisionModule.type", -1 ) == 1 &&
			fields.Integer( "CollisionModule.collisionMode", -1 ) == 0;
		bool trails = fields.Boolean( "TrailModule.enabled" ) && fields.Float( "TrailModule.ratio", 1 ) > 0;
		var result = new ValheimParticleData
		{
			Duration = Math.Max( 0.01f, fields.Float( "lengthInSec", 5 ) ),
			StartDelay = Math.Max( 0, fields.Float( "startDelay.scalar" ) ),
			Loop = fields.Boolean( "looping", true ),
			Prewarm = fields.Boolean( "prewarm" ),
			MaxParticles = Math.Clamp( checked((int)fields.Integer( "InitialModule.maxNumParticles", 1000 )), 1, 100_000 ),
			LifetimeMin = fields.Float( "InitialModule.startLifetime.minScalar", fields.Float( "InitialModule.startLifetime.scalar", 1 ) ),
			LifetimeMax = fields.Float( "InitialModule.startLifetime.scalar", 1 ),
			SpeedMin = fields.Float( "InitialModule.startSpeed.minScalar", fields.Float( "InitialModule.startSpeed.scalar" ) ),
			SpeedMax = fields.Float( "InitialModule.startSpeed.scalar" ),
			SizeMin = fields.Float( "InitialModule.startSize.minScalar", fields.Float( "InitialModule.startSize.scalar", 1 ) ),
			SizeMax = fields.Float( "InitialModule.startSize.scalar", 1 ),
			RotationMin = fields.Float( "InitialModule.startRotation.minScalar" ).RadianToDegree(),
			RotationMax = fields.Float( "InitialModule.startRotation.scalar" ).RadianToDegree(),
			StartColor = fields.Color( "InitialModule.startColor.maxColor" ),
			Velocity = velocity,
			VelocityWorldSpace = fields.Boolean( "VelocityModule.inWorldSpace" ),
			Force = force,
			ForceWorldSpace = fields.Boolean( "ForceModule.inWorldSpace" ),
			Collision = collision,
			Bounce = collision ? Math.Clamp( ReadConstantCurveAverage( fields, "CollisionModule.m_Bounce" ), 0, 1 ) : 0,
			Rate = Math.Max( 0, fields.Float( "EmissionModule.rateOverTime.scalar" ) ),
			Shape = shapeType switch { 4 => ValheimParticleShape.Cone, 5 or 7 => ValheimParticleShape.Box, 8 => ValheimParticleShape.Ring, _ => ValheimParticleShape.Sphere },
			ShapeSize = UnitySpace.Scale( fields.Vector3( "ShapeModule.m_Scale" ) ),
			ShapeRadius = Math.Max( 0, fields.Float( "ShapeModule.radius.scalar", 1 ) ),
			ShapeAngle = fields.Float( "ShapeModule.angle.scalar", 25 ).RadianToDegree(),
			Renderer = rendererKind,
			TexturePath = texture,
			ModelPath = model,
			Additive = additive,
			Lit = lit,
			CastShadows = shadows,
			Stretch = stretch,
			Trails = trails,
			TrailLifetime = trails ? Math.Max( 0.01f, ReadConstantCurveMaximum( fields, "TrailModule.lifetime", 1 ) ) : 1,
			TrailPointDistance = Math.Max( 0.01f, fields.Float( "TrailModule.minVertexDistance", 0.2f ) )
		};

		var times = Indexed( fields, "EmissionModule.m_Bursts[].time", "EmissionModule.m_Bursts" );
		var counts = Indexed( fields, "EmissionModule.m_Bursts[].countCurve.scalar", "EmissionModule.m_Bursts" );
		foreach ( var (index, time) in times.OrderBy( x => x.Key ) )
			result.Bursts.Add( new ValheimParticleBurst( Float( time ), counts.TryGetValue( index, out TypeTreeValue count ) ? Float( count ) : 0 ) );
		return result;
	}

	private static void ReadRenderer( ValheimObjectHandle renderer, out ValheimParticleRendererKind kind, out string texture, out string model, out bool additive, out bool lit, out bool shadows, out float stretch )
	{
		kind = ValheimParticleRendererKind.Billboard;
		texture = null;
		model = null;
		additive = false;
		lit = false;
		shadows = false;
		stretch = 0;
		if ( renderer is null ) return;
		var fields = new UnityFieldSet( renderer.Read( "m_RenderMode", "m_CastShadows", "m_LengthScale", "m_Materials[]", "m_Mesh" ) );
		kind = checked((int)fields.Integer( "m_RenderMode" )) switch
		{
			1 => ValheimParticleRendererKind.StretchedBillboard,
			4 => ValheimParticleRendererKind.Mesh,
			_ => ValheimParticleRendererKind.Billboard
		};
		stretch = fields.Float( "m_LengthScale" );
		shadows = fields.Integer( "m_CastShadows" ) != 0;

		ValheimObjectHandle material = ReadPointerArray( renderer, fields, "m_Materials[]" ).FirstOrDefault();
		if ( material?.Info.ClassId == ValheimMaterialDecoder.ClassId )
		{
			ValheimMaterialData data = ValheimMaterialDecoder.Decode( material );
			texture = data.Textures.GetValueOrDefault( "_MainTex" ) ?? data.Textures.GetValueOrDefault( "_BaseMap" );
			additive = data.ShaderName.Contains( "add", StringComparison.OrdinalIgnoreCase );
			lit = !data.ShaderName.Contains( "unlit", StringComparison.OrdinalIgnoreCase );
		}
		ValheimObjectHandle mesh = ResolveOptional( renderer, fields.Pointer( "m_Mesh" ) );
		model = mesh?.FindMountedPath( ValheimAssetKind.Model );
	}

	private static ValheimEffectAudioData? ReadAudioSource( ValheimObjectHandle source )
	{
		var fields = new UnityFieldSet( source.Read( "m_AudioClip", "m_Volume", "m_Pitch", "Loop", "m_Loop", "m_SpatialBlend", "m_MaxDistance" ) );
		ValheimObjectHandle clip = ResolveOptional( source, fields.Pointer( "m_AudioClip" ) );
		string path = clip?.FindMountedPath( ValheimAssetKind.Sound );
		if ( path is null ) return null;
		return new ValheimEffectAudioData(
			path,
			fields.Float( "m_Volume", 1 ),
			fields.Float( "m_Pitch", 1 ),
			fields.Boolean( "Loop", fields.Boolean( "m_Loop" ) ),
			fields.Float( "m_SpatialBlend", 1 ) > 0.01f,
			fields.Float( "m_MaxDistance", 500 ) );
	}

	private static ValheimEffectLightData ReadLight( ValheimObjectHandle light )
	{
		var fields = new UnityFieldSet( light.Read( "m_Color.r", "m_Color.g", "m_Color.b", "m_Color.a", "m_Intensity", "m_Range", "m_Shadows.m_Type" ) );
		return new ValheimEffectLightData( fields.Color( "m_Color" ), fields.Float( "m_Range", 10 ), fields.Float( "m_Intensity", 1 ), fields.Integer( "m_Shadows.m_Type" ) != 0 );
	}

	private static ValheimObjectHandle[] Components( ValheimObjectHandle gameObject )
	{
		var fields = new UnityFieldSet( gameObject.Read( "m_Component[].component" ) );
		return ReadPointerArray( gameObject, fields, "m_Component[].component" ).Where( x => x is not null ).ToArray();
	}

	private static ValheimObjectHandle[] ReadPointerArray( ValheimObjectHandle owner, UnityFieldSet fields, string path )
	{
		int marker = path.IndexOf( "[]", StringComparison.Ordinal );
		string arrayPath = marker < 0 ? path : path[..marker];
		return fields.Find( path )
			.Where( x => x.Value.Kind == TypeTreeValueKind.Pointer )
			.OrderBy( x => UnityFieldSet.ArrayIndex( x.Path, arrayPath ) )
			.Select( x => ResolveOptional( owner, x.Value.AsPPtr() ) )
			.ToArray();
	}

	private static ValheimObjectHandle ResolveOptional( ValheimObjectHandle owner, PPtr pointer )
	{
		try { return owner.Resolve( pointer ); }
		catch ( FileNotFoundException ) { return null; }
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

	private static float Float( TypeTreeValue value ) => value.Kind switch
	{
		TypeTreeValueKind.FloatingPoint => (float)value.AsDouble(),
		TypeTreeValueKind.SignedInteger => value.AsInt64(),
		TypeTreeValueKind.UnsignedInteger => value.AsUInt64(),
		_ => 0
	};

	/// <summary>
	/// Unity MinMaxCurve states 0 and 3 are constant and two-constant modes. Curve-backed modes
	/// require curve evaluation and are deliberately left at the supplied fallback.
	/// </summary>
	private static float ReadConstantCurveAverage( UnityFieldSet fields, string path, float fallback = 0 )
	{
		int state = checked((int)fields.Integer( $"{path}.minMaxState", -1 ));
		float maximum = fields.Float( $"{path}.scalar", fallback );
		float value = state switch
		{
			0 => maximum,
			3 => (maximum + fields.Float( $"{path}.minScalar", maximum )) * 0.5f,
			_ => fallback
		};
		return float.IsFinite( value ) ? value : fallback;
	}

	private static float ReadConstantCurveMaximum( UnityFieldSet fields, string path, float fallback )
	{
		int state = checked((int)fields.Integer( $"{path}.minMaxState", -1 ));
		float maximum = fields.Float( $"{path}.scalar", fallback );
		float value = state switch
		{
			0 => maximum,
			3 => Math.Max( maximum, fields.Float( $"{path}.minScalar", maximum ) ),
			_ => fallback
		};
		return float.IsFinite( value ) ? value : fallback;
	}
}
