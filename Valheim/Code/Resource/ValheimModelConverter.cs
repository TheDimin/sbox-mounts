namespace Sandbox.Mounting.Valheim;

internal static class ValheimModelConverter
{
	private static Material FallbackMaterial
	{
		get
		{
			Material material = Material.Load( "materials/dev/primary_white.vmat" );
			if ( material is null || !material.IsValid || material.IsError )
				throw new InvalidOperationException( "The Valheim fallback material is unavailable or invalid." );

			return material;
		}
	}

	public static Model Create( string resourcePath, ValheimModelData data, Action<Material> ownMaterial = null, Action<string> reportIssue = null )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( data );
		ValheimDiagnostics.Trace( "model-builder", $"path='{resourcePath}', meshes={data.Meshes.Count}, bones={data.Bones.Count}, animations={data.Animations.Count}, colliders={data.Colliders.Count}" );
		var builder = new ModelBuilder().WithName( resourcePath );
		var embeddedMaterials = new Dictionary<string, Material>( StringComparer.Ordinal );

		for ( int i = 0; i < data.Bones.Count; ++i )
		{
			ValheimBoneData bone = data.Bones[i];
			string parentName = bone.Parent >= 0 && bone.Parent < data.Bones.Count ? data.Bones[bone.Parent].Name : null;
			builder.AddBone( bone.Name, bone.Position, bone.Rotation, parentName );
		}

		foreach ( var (lod, distance) in data.LodDistances )
		{
			if ( lod is >= 0 and < 8 ) builder.WithLodDistance( lod, distance );
		}

		foreach ( ValheimMeshData sourceMesh in data.Meshes )
		{
			if ( sourceMesh.Vertices.Length == 0 ) continue;
			foreach ( ValheimSubmeshData submesh in sourceMesh.Submeshes )
			{
				if ( submesh.Indices.Length < 3 ) continue;
				Material material = ResolveMaterial( resourcePath, submesh.Material, embeddedMaterials, ownMaterial, reportIssue );
				var mesh = new Mesh( sourceMesh.Name, material );
				mesh.CreateVertexBuffer( sourceMesh.Vertices.Length, sourceMesh.Vertices );
				mesh.CreateIndexBuffer( submesh.Indices.Length, submesh.Indices );
				mesh.Bounds = BBox.FromPoints( sourceMesh.Vertices.Select( static vertex => vertex.Position ) );
				foreach ( var (name, deltas) in sourceMesh.MorphTargets )
				{
					if ( deltas.Length != 0 ) mesh.AddMorph( name, deltas );
				}
				builder.AddMesh( mesh, Math.Clamp( sourceMesh.Lod, 0, 7 ) );
			}
		}

		foreach ( ValheimColliderData collider in data.Colliders )
		{
			switch ( collider )
			{
				case ValheimBoxColliderData box:
					builder.AddCollisionBox( box.Extents, box.Center, box.Rotation );
					break;
				case ValheimSphereColliderData sphere:
					builder.AddCollisionSphere( sphere.Radius, sphere.Center );
					break;
				case ValheimCapsuleColliderData capsule:
					builder.AddCollisionCapsule( capsule.Start, capsule.End, capsule.Radius );
					break;
				case ValheimMeshColliderData { Convex: true } convex:
					builder.AddCollisionHull( convex.Vertices );
					break;
				case ValheimMeshColliderData mesh:
					builder.AddCollisionMesh( mesh.Vertices, mesh.Indices );
					break;
			}
		}

		foreach ( ValheimAnimationData sourceAnimation in data.Animations )
		{
			if ( sourceAnimation.Frames.Count == 0 ) continue;
			var animation = builder.AddAnimation( sourceAnimation.Name, Math.Clamp( sourceAnimation.FrameRate, 1.0f, 60.0f ) );
			animation.WithLooping( sourceAnimation.Looping );
			foreach ( Transform[] frame in sourceAnimation.Frames )
			{
				if ( frame.Length == data.Bones.Count ) animation.AddFrame( frame );
			}
		}

		return builder.Create();
	}

	private static Material ResolveMaterial(
		string modelPath,
		ValheimMaterialBinding binding,
		Dictionary<string, Material> embeddedMaterials,
		Action<Material> ownMaterial,
		Action<string> reportIssue )
	{
		if ( binding is null )
		{
			reportIssue?.Invoke( "The renderer has no material binding and used primary_white." );
			ValheimDiagnostics.Trace( "material", $"model='{modelPath}', binding=fallback(null)" );
			return FallbackMaterial;
		}
		if ( !string.IsNullOrWhiteSpace( binding.MountedPath ) )
		{
			Material mounted = Material.Load( binding.MountedPath );
			ValheimDiagnostics.Trace( "material", $"model='{modelPath}', mounted='{binding.MountedPath}', valid={mounted?.IsValid}, error={mounted?.IsError}" );
			if ( mounted is null || mounted.IsError )
			{
				reportIssue?.Invoke( $"Mounted material '{binding.MountedPath}' failed to load and used primary_white." );
				return FallbackMaterial;
			}
			return mounted;
		}
		if ( !binding.IsEmbedded || string.IsNullOrWhiteSpace( binding.SourceIdentity ) )
		{
			reportIssue?.Invoke( "The renderer material binding is incomplete and used primary_white." );
			ValheimDiagnostics.Trace( "material", $"model='{modelPath}', binding=fallback(invalid)" );
			return FallbackMaterial;
		}
		if ( embeddedMaterials.TryGetValue( binding.SourceIdentity, out Material cached ) ) return cached;

		byte[] identityBytes = System.Text.Encoding.UTF8.GetBytes( $"{modelPath}\n{binding.SourceIdentity}" );
		string hash = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( identityBytes ) )[..24].ToLowerInvariant();
		string materialPath = $"mount://valheim/materials/_embedded/{hash}.vmat";
		Material material = ValheimMaterialConverter.Create( materialPath, binding.EmbeddedMaterial, reportIssue );
		if ( material is null || material.IsError )
		{
			reportIssue?.Invoke( $"Embedded material '{binding.SourceIdentity}' failed to convert and used primary_white." );
			return FallbackMaterial;
		}
		ValheimDiagnostics.Trace( "material", $"model='{modelPath}', embedded='{binding.SourceIdentity}', generated='{materialPath}', shader='{binding.EmbeddedMaterial.ShaderName}'" );
		embeddedMaterials.Add( binding.SourceIdentity, material );
		ownMaterial?.Invoke( material );
		return material;
	}
}
