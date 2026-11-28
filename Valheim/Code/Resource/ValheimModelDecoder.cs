using Sandbox.Mounting.Valheim.Unity;
using Sandbox.Mounting.Valheim.Unity.Serialized;

namespace Sandbox.Mounting.Valheim;

internal static class ValheimModelDecoder
{
	private const int GameObjectClassId = 1;
	private const int TransformClassId = 4;
	private const int AvatarClassId = 90;
	private const int MeshRendererClassId = 23;
	private const int MeshFilterClassId = 33;
	private const int MeshColliderClassId = 64;
	private const int BoxColliderClassId = 65;
	private const int SphereColliderClassId = 135;
	private const int CapsuleColliderClassId = 136;
	private const int SkinnedMeshRendererClassId = 137;
	private const int LodGroupClassId = 205;

	public static ValheimModelData Decode( ValheimAssetSet asset, CancellationToken cancellation = default, long diagnosticId = 0 )
	{
		ArgumentNullException.ThrowIfNull( asset );
		cancellation.ThrowIfCancellationRequested();
		ValheimDiagnostics.Trace( diagnosticId, "asset",
			$"bundle='{asset.Location.BundleName}', serialized='{asset.Main.File.Identity}', main_path_id={asset.Main.Info.PathId}, main_class={asset.Main.Info.ClassId}, objects={asset.Objects.Count}" );
		var state = new DecodeState( asset, cancellation, diagnosticId );
		state.ReadLods();
		state.ReadMeshFilters();
		state.ReadRenderers();
		state.ReadSkinnedRenderers();
		ValheimDiagnostics.Trace( diagnosticId, "renderers",
			$"filters={state.FilterCount}, static={state.RendererCount}, skinned={state.SkinnedRendererCount}" );
		state.DecodeMeshes();
		state.ReadColliders();
		state.ReadAnimations();
		ValheimDiagnostics.Trace( diagnosticId, "model-data",
			$"meshes={state.Model.Meshes.Count}, vertices={state.Model.Meshes.Sum( x => x.Vertices.Length )}, indices={state.Model.Meshes.Sum( x => x.Submeshes.Sum( y => y.Indices.Length ) )}, colliders={state.Model.Colliders.Count}, bones={state.Model.Bones.Count}, animations={state.Model.Animations.Count}" );
		return state.Model;
	}

	private sealed class DecodeState
	{
		private readonly ValheimAssetSet _asset;
		private readonly CancellationToken _cancellation;
		private readonly long _diagnosticId;
		private readonly Dictionary<ObjectKey, ValheimObjectHandle[]> _components = [];
		private readonly Dictionary<ObjectKey, TransformInfo> _transforms = [];
		private readonly Dictionary<ObjectKey, MeshFilterInfo> _filters = [];
		private readonly Dictionary<ObjectKey, RendererInfo> _renderers = [];
		private readonly List<SkinnedRendererInfo> _skinned = [];
		private readonly Dictionary<ObjectKey, int> _lodByRenderer = [];
		private readonly Dictionary<ObjectKey, int> _boneIndices = [];
		private readonly List<TransformInfo> _boneTransforms = [];
		private readonly HashSet<string> _boneNames = new( StringComparer.OrdinalIgnoreCase );

		public ValheimModelData Model { get; }
		public int FilterCount => _filters.Count;
		public int RendererCount => _renderers.Count;
		public int SkinnedRendererCount => _skinned.Count;

		public DecodeState( ValheimAssetSet asset, CancellationToken cancellation, long diagnosticId )
		{
			_asset = asset;
			_cancellation = cancellation;
			_diagnosticId = diagnosticId;
			Model = new ValheimModelData { Name = Path.GetFileNameWithoutExtension( asset.Location.SourcePath ) };
		}

		public void ReadMeshFilters()
		{
			foreach ( ValheimObjectHandle filter in _asset.OfClass( MeshFilterClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				var fields = new UnityFieldSet( filter.Read( "m_GameObject", "m_Mesh" ) );
				ValheimObjectHandle gameObject = filter.Resolve( fields.Pointer( "m_GameObject" ) );
				ValheimObjectHandle mesh = filter.Resolve( fields.Pointer( "m_Mesh" ) );
				if ( gameObject is not null && mesh?.Info.ClassId == ValheimMeshDecoder.ClassId )
					_filters[Key( gameObject )] = new MeshFilterInfo( mesh, FindTransform( gameObject ) );
			}
		}

		public void ReadRenderers()
		{
			foreach ( ValheimObjectHandle renderer in _asset.OfClass( MeshRendererClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				var fields = new UnityFieldSet( renderer.Read( "m_GameObject", "m_Enabled", "m_Materials[]" ) );
				ValheimObjectHandle gameObject = renderer.Resolve( fields.Pointer( "m_GameObject" ) );
				if ( gameObject is null || !IsEnabled( fields ) || !IsGameObjectActive( gameObject ) ) continue;
				_renderers[Key( gameObject )] = new RendererInfo( renderer, ReadMaterials( renderer, fields, "m_Materials[]" ) );
			}
		}

		public void ReadSkinnedRenderers()
		{
			foreach ( ValheimObjectHandle renderer in _asset.OfClass( SkinnedMeshRendererClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				var fields = new UnityFieldSet( renderer.Read( "m_GameObject", "m_Enabled", "m_Mesh", "m_Materials[]", "m_Bones[]", "m_RootBone" ) );
				ValheimObjectHandle gameObject = renderer.Resolve( fields.Pointer( "m_GameObject" ) );
				if ( gameObject is null || !IsEnabled( fields ) || !IsGameObjectActive( gameObject ) ) continue;
				ValheimObjectHandle mesh = renderer.Resolve( fields.Pointer( "m_Mesh" ) );
				if ( mesh?.Info.ClassId != ValheimMeshDecoder.ClassId ) continue;
				ValheimObjectHandle[] bones = ReadPointerArray( renderer, fields, "m_Bones[]" ).Where( x => x?.Info.ClassId == TransformClassId ).ToArray();
				_skinned.Add( new SkinnedRendererInfo(
					renderer,
					mesh,
					ReadMaterials( renderer, fields, "m_Materials[]" ),
					bones ) );
			}
		}

		public void ReadLods()
		{
			foreach ( ValheimObjectHandle lodGroup in _asset.OfClass( LodGroupClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				var values = lodGroup.Read( "m_LODs[].screenRelativeHeight", "m_LODs[].renderers[]" );
				foreach ( TypeTreeValueEntry entry in values.Find( "m_LODs[].renderers[]" ) )
				{
					if ( entry.Value.Kind != TypeTreeValueKind.Pointer ) continue;
					int lod = UnityFieldSet.ArrayIndex( entry.Path, "m_LODs" );
					ValheimObjectHandle renderer = lodGroup.Resolve( entry.Value.AsPPtr() );
					if ( lod >= 0 && renderer is not null ) _lodByRenderer[Key( renderer )] = Math.Min( lod, 7 );
				}

				foreach ( TypeTreeValueEntry entry in values.Find( "m_LODs[].screenRelativeHeight" ) )
				{
					int lod = UnityFieldSet.ArrayIndex( entry.Path, "m_LODs" );
					if ( lod < 0 || lod >= 8 || entry.Value.Kind != TypeTreeValueKind.FloatingPoint ) continue;
					float relativeHeight = Math.Max( 0.001f, (float)entry.Value.AsDouble() );
					Model.LodDistances[lod] = Math.Clamp( 50.0f / relativeHeight, 1.0f, 100_000.0f );
				}
			}
		}

		public void DecodeMeshes()
		{
			foreach ( SkinnedRendererInfo renderer in _skinned )
			{
				_cancellation.ThrowIfCancellationRequested();
				var remap = new int[renderer.Bones.Length];
				bool valid = true;
				for ( int i = 0; i < remap.Length; ++i )
				{
					remap[i] = AddBone( renderer.Bones[i], 0 );
					valid &= remap[i] is >= 0 and <= 255;
				}
				if ( !valid ) continue;
				Model.Meshes.Add( ValheimMeshDecoder.Decode(
					renderer.Mesh,
					renderer.Materials,
					_lodByRenderer.GetValueOrDefault( Key( renderer.Renderer ) ),
					remap,
					cancellation: _cancellation,
					diagnosticId: _diagnosticId ) );
			}

			// A Unity Mesh is reusable; preserve each renderer/filter instance and its distinct
			// world transform instead of deduplicating by the referenced Mesh object.
			foreach ( var (gameObjectKey, renderer) in _renderers )
			{
				_cancellation.ThrowIfCancellationRequested();
				if ( !_filters.TryGetValue( gameObjectKey, out MeshFilterInfo filter ) ) continue;
				Matrix? world = filter.Transform is null ? null : GetWorldMatrix( filter.Transform, 0 );
				Model.Meshes.Add( ValheimMeshDecoder.Decode(
					filter.Mesh,
					renderer.Materials,
					_lodByRenderer.GetValueOrDefault( Key( renderer.Renderer ) ),
					null,
					world,
					_cancellation,
					_diagnosticId ) );
			}

			// Some bundle entries directly expose a Mesh without a GameObject hierarchy. Only
			// use that explicit main object as a fallback; preload/collider meshes are not visual.
			if ( Model.Meshes.Count == 0 && _asset.Main.Info.ClassId == ValheimMeshDecoder.ClassId )
				Model.Meshes.Add( ValheimMeshDecoder.Decode( _asset.Main, [], cancellation: _cancellation, diagnosticId: _diagnosticId ) );
		}

		private int AddBone( ValheimObjectHandle transform, int depth )
		{
			if ( transform is null || depth > 256 ) return -1;
			ObjectKey key = Key( transform );
			if ( _boneIndices.TryGetValue( key, out int existing ) ) return existing;
			TransformInfo info = ReadTransform( transform );
			int parent = info.Parent is null ? -1 : AddBone( info.Parent, depth + 1 );
			if ( Model.Bones.Count >= 255 ) return -1;
			string name = UniqueBoneName( info.Name );
			int index = Model.Bones.Count;
			_boneIndices.Add( key, index );
			Model.Bones.Add( new ValheimBoneData( name, parent, info.Local.Position, info.Local.Rotation, info.Local.Scale ) );
			_boneTransforms.Add( info );
			return index;
		}

		private string UniqueBoneName( string requested )
		{
			string name = string.IsNullOrWhiteSpace( requested ) ? "bone" : requested;
			if ( _boneNames.Add( name ) ) return name;
			for ( int suffix = 1; ; ++suffix ) if ( _boneNames.Add( $"{name}_{suffix}" ) ) return $"{name}_{suffix}";
		}

		private TransformInfo FindTransform( ValheimObjectHandle gameObject ) => Components( gameObject ).FirstOrDefault( x => x.Info.ClassId == TransformClassId ) is { } transform ? ReadTransform( transform ) : null;

		private TransformInfo ReadTransform( ValheimObjectHandle handle )
		{
			ObjectKey key = Key( handle );
			if ( _transforms.TryGetValue( key, out TransformInfo existing ) ) return existing;
			var fields = new UnityFieldSet( handle.Read( "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z", "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w", "m_LocalScale.x", "m_LocalScale.y", "m_LocalScale.z", "m_Father", "m_GameObject" ) );
			ValheimObjectHandle gameObject = handle.Resolve( fields.Pointer( "m_GameObject" ) );
			string name = gameObject is null ? $"bone_{handle.Info.PathId}" : new UnityFieldSet( gameObject.Read( "m_Name" ) ).String( "m_Name", $"bone_{handle.Info.PathId}" );
			ValheimObjectHandle parent = handle.Resolve( fields.Pointer( "m_Father" ) );
			var local = new Transform(
				UnitySpace.Position( fields.Vector3( "m_LocalPosition" ) ),
				UnitySpace.Rotation( fields.Rotation( "m_LocalRotation" ) ),
				UnitySpace.Scale( fields.Vector3( "m_LocalScale" ) ) );
			var result = new TransformInfo( handle, name, local, parent?.Info.ClassId == TransformClassId ? parent : null );
			_transforms.Add( key, result );
			return result;
		}

		private Transform GetWorldTransform( TransformInfo info, int depth )
		{
			if ( info is null || depth > 256 ) return Transform.Zero;
			return info.Parent is null ? info.Local : GetWorldTransform( ReadTransform( info.Parent ), depth + 1 ).ToWorld( info.Local );
		}

		private Matrix GetWorldMatrix( TransformInfo info, int depth )
		{
			if ( info is null || depth > 256 ) return Matrix.Identity;
			Matrix local = Matrix.CreateScale( info.Local.Scale )
				* Matrix.CreateRotation( info.Local.Rotation )
				* Matrix.CreateTranslation( info.Local.Position );
			return info.Parent is null ? local : local * GetWorldMatrix( ReadTransform( info.Parent ), depth + 1 );
		}

		private ValheimObjectHandle[] Components( ValheimObjectHandle gameObject )
		{
			ObjectKey key = Key( gameObject );
			if ( _components.TryGetValue( key, out ValheimObjectHandle[] cached ) ) return cached;
			var fields = new UnityFieldSet( gameObject.Read( "m_Component[].component" ) );
			var result = ReadPointerArray( gameObject, fields, "m_Component[].component" ).Where( x => x is not null ).ToArray();
			_components.Add( key, result );
			return result;
		}

		private static ValheimMaterialBinding[] ReadMaterials( ValheimObjectHandle owner, UnityFieldSet fields, string path )
		{
			return ReadPointerArray( owner, fields, path )
				.Select( CreateMaterialBinding )
				.ToArray();
		}

		private static ValheimMaterialBinding CreateMaterialBinding( ValheimObjectHandle material )
		{
			if ( material?.Info.ClassId != ValheimMaterialDecoder.ClassId ) return null;
			string mountedPath = material.FindMountedPath( ValheimAssetKind.Material );
			if ( !string.IsNullOrWhiteSpace( mountedPath ) )
				return new ValheimMaterialBinding( mountedPath, null, null );

			string identity = $"{material.File.Identity}:{material.Info.PathId}";
			return new ValheimMaterialBinding( null, identity, ValheimMaterialDecoder.Decode( material ) );
		}

		private static bool IsGameObjectActive( ValheimObjectHandle gameObject )
		{
			var fields = new UnityFieldSet( gameObject.Read( "m_IsActive" ) );
			return !fields.Has( "m_IsActive" ) || fields.Boolean( "m_IsActive", true );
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

		private static ObjectKey Key( ValheimObjectHandle handle ) => new( handle.File.Identity, handle.Info.PathId );

		public void ReadColliders()
		{
			foreach ( ValheimObjectHandle collider in _asset.OfClass( BoxColliderClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				try
				{
					var fields = new UnityFieldSet( collider.Read(
						"m_GameObject", "m_Enabled",
						"m_Center.x", "m_Center.y", "m_Center.z",
						"m_Size.x", "m_Size.y", "m_Size.z" ) );
					if ( !IsEnabled( fields ) || !TryGetColliderWorld( collider, fields, out Transform world ) ) continue;

					Vector3 size = UnitySpace.Position( fields.Vector3( "m_Size" ) ) * 0.5f;
					Vector3 extents = Abs( size * world.Scale );
					Vector3 center = world.PointToWorld( UnitySpace.Position( fields.Vector3( "m_Center" ) ) );
					if ( extents.LengthSquared > 0 ) Model.Colliders.Add( new ValheimBoxColliderData( extents, center, world.Rotation ) );
				}
				catch ( InvalidDataException ) { }
				catch ( NotSupportedException ) { }
			}

			foreach ( ValheimObjectHandle collider in _asset.OfClass( SphereColliderClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				try
				{
					var fields = new UnityFieldSet( collider.Read(
						"m_GameObject", "m_Enabled",
						"m_Center.x", "m_Center.y", "m_Center.z", "m_Radius" ) );
					if ( !IsEnabled( fields ) || !TryGetColliderWorld( collider, fields, out Transform world ) ) continue;

					float radius = MathF.Abs( fields.Float( "m_Radius" ) * UnitySpace.MetresToInches ) * MaxAbs( world.Scale );
					Vector3 center = world.PointToWorld( UnitySpace.Position( fields.Vector3( "m_Center" ) ) );
					if ( radius > 0 && float.IsFinite( radius ) ) Model.Colliders.Add( new ValheimSphereColliderData( radius, center ) );
				}
				catch ( InvalidDataException ) { }
				catch ( NotSupportedException ) { }
			}

			foreach ( ValheimObjectHandle collider in _asset.OfClass( CapsuleColliderClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				try
				{
					var fields = new UnityFieldSet( collider.Read(
						"m_GameObject", "m_Enabled",
						"m_Center.x", "m_Center.y", "m_Center.z",
						"m_Radius", "m_Height", "m_Direction" ) );
					if ( !IsEnabled( fields ) || !TryGetColliderWorld( collider, fields, out Transform world ) ) continue;

					int direction = Math.Clamp( checked((int)fields.Integer( "m_Direction", 1 )), 0, 2 );
					Vector3 unityAxis = direction switch { 0 => new Vector3( 1, 0, 0 ), 2 => new Vector3( 0, 0, 1 ), _ => new Vector3( 0, 1, 0 ) };
					Vector3 localAxis = UnitySpace.Direction( unityAxis );
					Vector3 scaledAxis = localAxis * world.Scale;
					float axisScale = scaledAxis.Length;
					float radiusScale = CapsuleRadiusScale( world.Scale, localAxis );
					float radius = MathF.Abs( fields.Float( "m_Radius" ) * UnitySpace.MetresToInches ) * radiusScale;
					float halfSegment = Math.Max( 0.0f, fields.Float( "m_Height" ) * 0.5f - fields.Float( "m_Radius" ) ) * UnitySpace.MetresToInches * axisScale;
					Vector3 center = world.PointToWorld( UnitySpace.Position( fields.Vector3( "m_Center" ) ) );
					Vector3 axis = world.NormalToWorld( localAxis );
					if ( radius > 0 && axis.LengthSquared > 0 ) Model.Colliders.Add( new ValheimCapsuleColliderData( center - axis * halfSegment, center + axis * halfSegment, radius ) );
				}
				catch ( InvalidDataException ) { }
				catch ( NotSupportedException ) { }
			}

			foreach ( ValheimObjectHandle collider in _asset.OfClass( MeshColliderClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				try
				{
					var fields = new UnityFieldSet( collider.Read( "m_GameObject", "m_Enabled", "m_Mesh", "m_Convex" ) );
					if ( !IsEnabled( fields ) || !TryGetColliderWorld( collider, fields, out Transform world ) ) continue;
					ValheimObjectHandle meshHandle = collider.Resolve( fields.Pointer( "m_Mesh" ) );
					if ( meshHandle?.Info.ClassId != ValheimMeshDecoder.ClassId ) continue;

					Matrix worldMatrix = Matrix.CreateScale( world.Scale )
						* Matrix.CreateRotation( world.Rotation )
						* Matrix.CreateTranslation( world.Position );
					ValheimMeshData mesh = ValheimMeshDecoder.Decode( meshHandle, [], meshTransform: worldMatrix, cancellation: _cancellation, diagnosticId: _diagnosticId );
					Vector3[] vertices = mesh.Vertices.Select( x => x.Position ).ToArray();
					int[] indices = mesh.Submeshes.SelectMany( x => x.Indices ).ToArray();
					if ( vertices.Length >= 3 && indices.Length >= 3 )
						Model.Colliders.Add( new ValheimMeshColliderData( vertices, indices, fields.Boolean( "m_Convex" ) ) );
				}
				catch ( FileNotFoundException ) { }
				catch ( InvalidDataException ) { }
				catch ( NotSupportedException ) { }
			}
		}

		private bool TryGetColliderWorld( ValheimObjectHandle collider, UnityFieldSet fields, out Transform world )
		{
			ValheimObjectHandle gameObject = collider.Resolve( fields.Pointer( "m_GameObject" ) );
			TransformInfo transform = gameObject is null ? null : FindTransform( gameObject );
			world = transform is null ? Transform.Zero : GetWorldTransform( transform, 0 );
			return gameObject is not null && transform is not null;
		}

		private static bool IsEnabled( UnityFieldSet fields ) => !fields.Has( "m_Enabled" ) || fields.Boolean( "m_Enabled", true );
		private static Vector3 Abs( Vector3 value ) => new( MathF.Abs( value.x ), MathF.Abs( value.y ), MathF.Abs( value.z ) );
		private static float MaxAbs( Vector3 value ) => Math.Max( MathF.Abs( value.x ), Math.Max( MathF.Abs( value.y ), MathF.Abs( value.z ) ) );

		private static float CapsuleRadiusScale( Vector3 scale, Vector3 axis )
		{
			Vector3 absolute = Abs( scale );
			if ( MathF.Abs( axis.x ) > 0.5f ) return Math.Max( absolute.y, absolute.z );
			if ( MathF.Abs( axis.y ) > 0.5f ) return Math.Max( absolute.x, absolute.z );
			return Math.Max( absolute.x, absolute.y );
		}

		public void ReadAnimations()
		{
			ValheimObjectHandle[] clips = _asset.OfClass( ValheimAnimationClipDecoder.ClassId ).ToArray();
			if ( clips.Length == 0 ) return;

			// Animation-only FBX assets do not necessarily contain a skinned renderer. Their Transform
			// hierarchy is still a useful skeleton carrier, so include it before resolving bindings.
			foreach ( ValheimObjectHandle transform in _asset.OfClass( TransformClassId ) )
			{
				_cancellation.ThrowIfCancellationRequested();
				AddBone( transform, 0 );
			}
			if ( Model.Bones.Count == 0 ) return;

			IReadOnlyDictionary<uint, int> bindingMap = BuildAnimationBindingMap();
			var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			long totalFrameTransforms = 0;
			foreach ( ValheimObjectHandle clip in clips )
			{
				_cancellation.ThrowIfCancellationRequested();
				try
				{
					ValheimAnimationData animation = ValheimAnimationClipDecoder.Decode( clip, bindingMap, Model.Bones );
					long frameTransforms = checked((long)animation.Frames.Count * Model.Bones.Count);
					if ( totalFrameTransforms + frameTransforms > 4_000_000 ) continue;
					totalFrameTransforms += frameTransforms;
					animation.Name = UniqueAnimationName( animation.Name, names );
					Model.Animations.Add( animation );
				}
				catch ( Exception exception ) when ( IsAnimationDecodeFailure( exception ) )
				{
					// A malformed or unsupported clip must not prevent the model and its other clips loading.
				}
			}
		}

		private static bool IsAnimationDecodeFailure( Exception exception ) =>
			exception is InvalidDataException or NotSupportedException or KeyNotFoundException or ArithmeticException or EndOfStreamException;

		private IReadOnlyDictionary<uint, int> BuildAnimationBindingMap()
		{
			var paths = new Dictionary<string, int>( StringComparer.Ordinal );
			var ambiguousPaths = new HashSet<string>( StringComparer.Ordinal );
			for ( int bone = 0; bone < _boneTransforms.Count; ++bone )
			{
				string[] hierarchy = TransformHierarchyNames( _boneTransforms[bone] );
				for ( int first = 0; first < hierarchy.Length; ++first )
					AddUnique( paths, ambiguousPaths, string.Join( "/", hierarchy, first, hierarchy.Length - first ), bone );
			}

			var result = new Dictionary<uint, int>();
			var ambiguousHashes = new HashSet<uint>();
			foreach ( var (path, bone) in paths )
				AddUnique( result, ambiguousHashes, UnityAnimationPathHash.Compute( path ), bone );

			int[] roots = Enumerable.Range( 0, _boneTransforms.Count )
				.Where( index => _boneTransforms[index].Parent is null || !_boneIndices.ContainsKey( Key( _boneTransforms[index].Parent ) ) )
				.ToArray();
			if ( roots.Length == 1 ) AddUnique( result, ambiguousHashes, (uint)0, roots[0] );

			// Avatar.m_TOS is Unity's authoritative path-hash table. Prefer its exact paths where the
			// matching hierarchy suffix is present; the computed hashes above are a safe fallback for
			// generic clips that omit an Avatar object.
			foreach ( ValheimObjectHandle avatar in _asset.OfClass( AvatarClassId ) )
			{
				try
				{
					var fields = new UnityFieldSet( avatar.Read( "m_TOS[].first", "m_TOS[].second" ) );
					Dictionary<int, TypeTreeValue> hashes = fields.Indexed( "m_TOS[].first", "m_TOS" );
					Dictionary<int, TypeTreeValue> avatarPaths = fields.Indexed( "m_TOS[].second", "m_TOS" );
					foreach ( var (index, hashValue) in hashes )
					{
						if ( !avatarPaths.TryGetValue( index, out TypeTreeValue pathValue ) || pathValue.Kind != TypeTreeValueKind.String ) continue;
						string path = NormalizeAnimationPath( pathValue.AsString() );
						if ( !paths.TryGetValue( path, out int bone ) ) continue;
						ulong rawHash = hashValue.Kind switch
						{
							TypeTreeValueKind.UnsignedInteger => hashValue.AsUInt64(),
							TypeTreeValueKind.SignedInteger when hashValue.AsInt64() >= 0 => (ulong)hashValue.AsInt64(),
							_ => ulong.MaxValue
						};
						if ( rawHash <= uint.MaxValue ) AddUnique( result, ambiguousHashes, (uint)rawHash, bone );
					}
				}
				catch ( InvalidDataException ) { }
				catch ( NotSupportedException ) { }
			}

			return result;
		}

		private string[] TransformHierarchyNames( TransformInfo transform )
		{
			var names = new List<string>();
			var seen = new HashSet<ObjectKey>();
			TransformInfo current = transform;
			while ( current is not null && names.Count <= 256 && seen.Add( Key( current.Handle ) ) )
			{
				names.Add( NormalizeAnimationPath( current.Name ) );
				current = current.Parent is null ? null : ReadTransform( current.Parent );
			}
			names.Reverse();
			return names.Where( static name => name.Length != 0 ).ToArray();
		}

		private static string UniqueAnimationName( string requested, HashSet<string> names )
		{
			string name = string.IsNullOrWhiteSpace( requested ) ? "animation" : requested;
			if ( names.Add( name ) ) return name;
			for ( int suffix = 1; ; ++suffix ) if ( names.Add( $"{name}_{suffix}" ) ) return $"{name}_{suffix}";
		}

		private static string NormalizeAnimationPath( string path ) => (path ?? string.Empty).Replace( '\\', '/' ).Trim( '/' );

		private static void AddUnique<TKey>( Dictionary<TKey, int> values, HashSet<TKey> ambiguous, TKey key, int bone ) where TKey : notnull
		{
			if ( ambiguous.Contains( key ) ) return;
			if ( values.TryGetValue( key, out int existing ) && existing != bone )
			{
				values.Remove( key );
				ambiguous.Add( key );
				return;
			}
			values[key] = bone;
		}
	}

	private readonly record struct ObjectKey( string File, long PathId );
	private sealed record TransformInfo( ValheimObjectHandle Handle, string Name, Transform Local, ValheimObjectHandle Parent );
	private sealed record MeshFilterInfo( ValheimObjectHandle Mesh, TransformInfo Transform );
	private sealed record RendererInfo( ValheimObjectHandle Renderer, ValheimMaterialBinding[] Materials );
	private sealed record SkinnedRendererInfo( ValheimObjectHandle Renderer, ValheimObjectHandle Mesh, ValheimMaterialBinding[] Materials, ValheimObjectHandle[] Bones );
}
