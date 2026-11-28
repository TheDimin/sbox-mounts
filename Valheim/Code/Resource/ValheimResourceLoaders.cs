namespace Sandbox.Mounting.Valheim;

internal abstract class ValheimResourceLoader( ValheimAssetLocation location ) : ResourceLoader<ValheimMount>
{
	private readonly object _resourceGate = new();
	private readonly List<Resource> _ownedResources = [];
	private int _warned;
	private bool _closed;

	protected ValheimAssetLocation Location { get; } = location;

	protected T Own<T>( T resource ) where T : Resource
	{
		if ( resource is null ) return null;
		return OwnAll( [resource] ) ? resource : null;
	}

	protected bool OwnAll( IReadOnlyList<Resource> resources )
	{
		if ( resources is null || resources.Count == 0 ) return true;
		lock ( _resourceGate )
		{
			if ( _closed ) return false;
			foreach ( Resource resource in resources )
			{
				if ( resource is not null && !_ownedResources.Any( existing => ReferenceEquals( existing, resource ) ) )
					_ownedResources.Add( resource );
			}
		}
		return true;
	}

	protected void WarnOnce( Exception exception )
	{
		if ( Interlocked.Exchange( ref _warned, 1 ) != 0 ) return;
		Log.Warning( exception, $"Valheim asset '{Location.SourcePath}' could not be converted." );
	}

	protected override void Shutdown()
	{
		lock ( _resourceGate )
		{
			_closed = true;
			_ownedResources.Clear();
		}
	}
}

internal sealed class ValheimModelLoader( ValheimAssetLocation location ) : ValheimResourceLoader( location )
{
	protected override async Task<object> LoadAsync()
	{
		long loadId = ValheimDiagnostics.NextLoadId();
		ValheimAssetStore store = Host.Store;
		CancellationToken cancellation = Host.GenerationToken;
		var inlineMaterials = new List<Material>();
		var conversionIssues = new List<string>();
		Model model = null;

		try
		{
			if ( store is null || cancellation.IsCancellationRequested || !Host.IsMounted ) return null;
			ValheimDiagnostics.Trace( loadId, "request", $"virtual='{Path}', source='{Location.SourcePath}', bundle='{Location.BundleName}', generation={Host.Generation}, store={store.Identity}" );

			ValheimModelData data;
			using ( ValheimDiagnostics.Measure( loadId, "decode", $"source='{Location.SourcePath}'" ) )
			{
				data = await ValheimAsyncExecution.DecodeAsync( () => store.ReadAsset(
					Location,
					asset => ValheimModelDecoder.Decode( asset, cancellation, loadId ),
					cancellation ), cancellation );
			}
			if ( data.Meshes.Count == 0 )
			{
				WarnOnce( new InvalidDataException(
					$"Asset contains no enabled render meshes (bones={data.Bones.Count}, animations={data.Animations.Count}); animation-only carriers are not standalone preview models." ) );
				return Model.Error;
			}

			cancellation.ThrowIfCancellationRequested();
			ValheimDiagnostics.Trace( loadId, "handoff", $"decoded_meshes={data.Meshes.Count}, bones={data.Bones.Count}, animations={data.Animations.Count}; queueing main-thread conversion" );
			await ValheimAsyncExecution.SwitchToMainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;
			await PreloadDependencies( data, cancellation, loadId );
			await ValheimAsyncExecution.SwitchToMainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;

			ThreadSafe.AssertIsMainThread();
			using ( ValheimDiagnostics.Measure( loadId, "convert" ) )
			{
				model = ValheimModelConverter.Create( Path, data, inlineMaterials.Add, conversionIssues.Add );
			}

			if ( conversionIssues.Count != 0 )
			{
				ValheimDiagnostics.Trace( loadId, "conversion-issues", string.Join( " | ", conversionIssues ) );
				if ( ValheimDiagnostics.RequiresCompleteVisualChain( Path ) )
				{
					model = null;
					ReleaseInlineMaterials( inlineMaterials );
					WarnOnce( new InvalidDataException( $"Golden/diagnostic model dependency validation failed: {string.Join( " | ", conversionIssues )}" ) );
					return Model.Error;
				}
			}

			if ( !TryValidate( model, out string invalidReason ) )
			{
				model = null;
				ReleaseInlineMaterials( inlineMaterials );
				WarnOnce( new InvalidDataException( invalidReason ) );
				return Model.Error;
			}

			Resource[] generated = [.. inlineMaterials, model];
			if ( !OwnAll( generated ) )
			{
				model = null;
				ReleaseInlineMaterials( inlineMaterials );
				return null;
			}
			inlineMaterials.Clear();

			Model owned = model;
			BBox bounds = owned.Bounds;
			ValheimDiagnostics.Summary( loadId,
				$"Loaded '{Path}' into memory: procedural={owned.IsProcedural}, meshes={owned.MeshCount}, bounds_min={bounds.Mins}, bounds_max={bounds.Maxs}." );
			return owned;
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
		{
			model = null;
			ReleaseInlineMaterials( inlineMaterials );
			ValheimDiagnostics.Trace( loadId, "cancel", $"'{Path}' was cancelled by unmount or engine shutdown" );
			return null;
		}
		catch ( Exception exception )
		{
			model = null;
			ReleaseInlineMaterials( inlineMaterials );
			WarnOnce( exception );
			return Model.Error;
		}
	}

	private static bool TryValidate( Model model, out string reason )
	{
		if ( model is null ) { reason = "Model conversion returned null."; return false; }
		if ( ReferenceEquals( model, Model.Error ) || model.IsError || !model.IsValid ) { reason = "Model conversion returned an error or invalid model."; return false; }
		if ( !model.IsProcedural ) { reason = "Mounted model is not procedural/in-memory."; return false; }
		if ( model.MeshCount <= 0 ) { reason = "Mounted model contains no render meshes."; return false; }

		BBox bounds = model.Bounds;
		if ( !IsFinite( bounds.Mins ) || !IsFinite( bounds.Maxs ) || !IsFinite( bounds.Size ) || bounds.Size.LengthSquared <= 1e-6f )
		{
			reason = $"Mounted model has invalid or empty bounds ({bounds.Mins} to {bounds.Maxs}).";
			return false;
		}

		reason = null;
		return true;
	}

	private static bool IsFinite( Vector3 value ) =>
		float.IsFinite( value.x ) && float.IsFinite( value.y ) && float.IsFinite( value.z );

	private static void ReleaseInlineMaterials( List<Material> materials )
	{
		materials.Clear();
	}

	private async Task PreloadDependencies( ValheimModelData data, CancellationToken cancellation, long loadId )
	{
		string[] materialPaths = data.Meshes
			.SelectMany( static mesh => mesh.Submeshes )
			.Select( static submesh => submesh.Material?.MountedPath )
			.Where( static path => !string.IsNullOrWhiteSpace( path ) && path.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.ToArray();
		ValheimDiagnostics.Trace( loadId, "dependencies", $"preloading {materialPaths.Length} mounted material(s) asynchronously" );
		foreach ( string materialPath in materialPaths )
		{
			cancellation.ThrowIfCancellationRequested();
			ResourceLoader loader = MountUtility.FindLoader( materialPath );
			object loaded = loader is null ? null : await loader.GetOrCreate();
			cancellation.ThrowIfCancellationRequested();
			bool valid = loaded is Material material && material.IsValid && !material.IsError &&
				(loader is not ValheimMaterialLoader materialLoader || !materialLoader.UsedFallback);
			ValheimDiagnostics.Trace( loadId, "dependency-material", $"path='{materialPath}', loader={loader?.GetType().Name ?? "missing"}, valid={valid}" );
			if ( !valid && ValheimDiagnostics.RequiresCompleteVisualChain( Path ) )
				throw new InvalidDataException( $"Required material '{materialPath}' failed asynchronous preload." );
		}

		string[] texturePaths = data.Meshes
			.SelectMany( static mesh => mesh.Submeshes )
			.Select( static submesh => submesh.Material?.EmbeddedMaterial )
			.Where( static material => material is not null )
			.SelectMany( static material => material.Textures.Values )
			.Where( static path => !string.IsNullOrWhiteSpace( path ) && path.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.ToArray();
		ValheimDiagnostics.Trace( loadId, "dependencies", $"preloading {texturePaths.Length} embedded-material texture(s) asynchronously" );
		foreach ( string texturePath in texturePaths )
		{
			cancellation.ThrowIfCancellationRequested();
			ResourceLoader loader = MountUtility.FindLoader( texturePath );
			object loaded = loader is null ? null : await loader.GetOrCreate();
			cancellation.ThrowIfCancellationRequested();
			bool valid = loaded is Texture texture && texture.IsValid && !texture.IsError && !ReferenceEquals( texture, Texture.Invalid );
			ValheimDiagnostics.Trace( loadId, "dependency-texture", $"path='{texturePath}', loader={loader?.GetType().Name ?? "missing"}, valid={valid}" );
			if ( !valid && ValheimDiagnostics.RequiresCompleteVisualChain( Path ) )
				throw new InvalidDataException( $"Required texture '{texturePath}' failed asynchronous preload." );
		}
	}
}

internal sealed class ValheimTextureLoader( ValheimAssetLocation location ) : ValheimResourceLoader( location )
{
	protected override async Task<object> LoadAsync()
	{
		long loadId = ValheimDiagnostics.NextLoadId();
		ValheimAssetStore store = Host.Store;
		CancellationToken cancellation = Host.GenerationToken;
		try
		{
			if ( store is null || cancellation.IsCancellationRequested || !Host.IsMounted ) return null;
			ValheimTextureData data = await ValheimAsyncExecution.DecodeAsync( () => store.ReadAsset( Location, asset =>
				{
					ValheimObjectHandle texture = asset.Main.Info.ClassId == ValheimTextureDecoder.ClassId ? asset.Main : asset.OfClass( ValheimTextureDecoder.ClassId ).FirstOrDefault();
					if ( texture is null ) throw new InvalidDataException( "Asset has no Unity Texture2D object." );
					ValheimDiagnostics.Trace( loadId, "texture-object", $"source='{Location.SourcePath}', bundle='{Location.BundleName}', serialized='{texture.File.Identity}', path_id={texture.Info.PathId}" );
					return ValheimTextureDecoder.Decode( texture, loadId );
				}, cancellation ), cancellation );
			ValheimDiagnostics.Trace( loadId, "texture-data", $"name='{data.Name}', format={data.Format}, size={data.Width}x{data.Height}, mips={data.MipCount}, bytes={data.Data.Length}" );
			await ValheimAsyncExecution.SwitchToMainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;
			return Own( ValheimTextureConverter.Create( data ) );
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
		{
			ValheimDiagnostics.Trace( loadId, "cancel", $"Texture '{Path}' was cancelled by unmount or engine shutdown" );
			return null;
		}
		catch ( Exception exception )
		{
			WarnOnce( exception );
			return Texture.Invalid;
		}
	}
}

internal sealed class ValheimMaterialLoader( ValheimAssetLocation location ) : ValheimResourceLoader( location )
{
	private volatile int _usedFallback;
	internal bool UsedFallback => _usedFallback != 0;

	protected override async Task<object> LoadAsync()
	{
		long loadId = ValheimDiagnostics.NextLoadId();
		ValheimAssetStore store = Host.Store;
		CancellationToken cancellation = Host.GenerationToken;
		try
		{
			if ( store is null || cancellation.IsCancellationRequested || !Host.IsMounted ) return null;
			ValheimMaterialData data = await ValheimAsyncExecution.DecodeAsync( () => store.ReadAsset( Location, asset =>
				{
					ValheimObjectHandle material = asset.Main.Info.ClassId == ValheimMaterialDecoder.ClassId ? asset.Main : asset.OfClass( ValheimMaterialDecoder.ClassId ).FirstOrDefault();
					if ( material is null ) return null;
					ValheimMaterialData decoded = ValheimMaterialDecoder.Decode( material );
					ValheimDiagnostics.Trace( loadId, "material-data", $"source='{Location.SourcePath}', bundle='{Location.BundleName}', serialized='{material.File.Identity}', path_id={material.Info.PathId}, name='{decoded.Name}', shader='{decoded.ShaderName}', textures={string.Join( ",", decoded.Textures.Select( x => $"{x.Key}:{x.Value}" ) )}" );
					return decoded;
				}, cancellation ), cancellation );
			if ( data is null )
			{
				await ValheimAsyncExecution.SwitchToMainThread( cancellation );
				return LoadFallback();
			}

			await PreloadTextureDependencies( data, cancellation, loadId );
			await ValheimAsyncExecution.SwitchToMainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;

			Tags.Add( "valheim" );
			if ( !string.IsNullOrWhiteSpace( data.ShaderName ) ) Tags.Add( data.ShaderName );
			Material converted = ValheimMaterialConverter.Create( Path, data );
			if ( converted is { IsValid: true, IsError: false } ) Interlocked.Exchange( ref _usedFallback, 0 );
			return Own( converted );
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
		{
			ValheimDiagnostics.Trace( loadId, "cancel", $"Material '{Path}' was cancelled by unmount or engine shutdown" );
			return null;
		}
		catch ( Exception exception )
		{
			if ( cancellation.IsCancellationRequested || !Host.IsMounted || !ReferenceEquals( store, Host.Store ) )
				return null;
			WarnOnce( exception );
			await ValheimAsyncExecution.SwitchToMainThread( CancellationToken.None );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;
			return LoadFallback();
		}
	}

	private Material LoadFallback()
	{
		ThreadSafe.AssertIsMainThread();
		Interlocked.Exchange( ref _usedFallback, 1 );
		Material material = Material.Load( "materials/dev/primary_white.vmat" );
		return material is { IsValid: true, IsError: false } ? material : null;
	}

	private async Task PreloadTextureDependencies( ValheimMaterialData data, CancellationToken cancellation, long loadId )
	{
		string[] paths = data.Textures.Values
			.Where( static path => !string.IsNullOrWhiteSpace( path ) && path.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.ToArray();
		ValheimDiagnostics.Trace( loadId, "material-dependencies", $"preloading {paths.Length} mounted texture(s) asynchronously" );

		foreach ( string texturePath in paths )
		{
			cancellation.ThrowIfCancellationRequested();
			ResourceLoader loader = MountUtility.FindLoader( texturePath );
			object loaded = loader is null ? null : await loader.GetOrCreate();
			cancellation.ThrowIfCancellationRequested();
			bool valid = loaded is Texture texture && texture.IsValid && !texture.IsError && !ReferenceEquals( texture, Texture.Invalid );
			ValheimDiagnostics.Trace( loadId, "material-dependency-texture", $"path='{texturePath}', loader={loader?.GetType().Name ?? "missing"}, valid={valid}" );
		}
	}
}

internal sealed class ValheimSoundLoader( ValheimAssetLocation location ) : ValheimResourceLoader( location )
{
	protected override async Task<object> LoadAsync()
	{
		long loadId = ValheimDiagnostics.NextLoadId();
		ValheimAssetStore store = Host.Store;
		CancellationToken cancellation = Host.GenerationToken;
		try
		{
			if ( store is null || cancellation.IsCancellationRequested || !Host.IsMounted ) return null;
			bool music = Location.VirtualPath.StartsWith( "sounds/music/", StringComparison.OrdinalIgnoreCase );
			ValheimDiagnostics.Trace( loadId, "sound-request",
				$"virtual='{Path}', source='{Location.SourcePath}', bundle='{Location.BundleName}', music={music}, generation={Host.Generation}, store={store.Identity}" );

			ValheimDecodedSoundData data;
			using ( ValheimDiagnostics.Measure( loadId, "sound-decode", $"source='{Location.SourcePath}'" ) )
			{
				data = await ValheimAsyncExecution.DecodeAsync( () => store.ReadAsset( Location, asset =>
				{
					ValheimObjectHandle clip = asset.Main.Info.ClassId == ValheimAudioClipDecoder.ClassId
						? asset.Main
						: asset.OfClass( ValheimAudioClipDecoder.ClassId ).FirstOrDefault();
					if ( clip is null ) throw new InvalidDataException( "Asset has no Unity AudioClip object." );
					ValheimDiagnostics.Trace( loadId, "sound-object",
						$"serialized='{clip.File.Identity}', path_id={clip.Info.PathId}, class={clip.Info.ClassId}" );

					ValheimSoundData source = ValheimAudioClipDecoder.Decode( clip, music );
					cancellation.ThrowIfCancellationRequested();
					ValheimDiagnostics.Trace( loadId, "sound-source",
						$"name='{source.Name}', subsound={source.SubsoundIndex}, fsb_bytes={source.FsbData.Length}, loop_default={source.LoopByDefault}" );
					ValheimDecodedSoundData decoded = ValheimSoundConverter.Decode( source );
					cancellation.ThrowIfCancellationRequested();
					return decoded;
				}, cancellation ), cancellation );
			}

			string setupCrc = data.VorbisSetupCrc is uint crc ? $"0x{crc:X8}" : "none";
			ValheimDiagnostics.Trace( loadId, "sound-data",
				$"name='{data.Name}', fsb_version={data.BankVersion}, codec={data.Codec}, subsound={data.SubsoundIndex}, setup_crc={setupCrc}, format={data.Format}, channels={data.Channels}, rate={data.Frequency}, samples={data.SampleCount}, bits={data.BitsPerSample}, source_bytes={data.SourceByteCount}, decoded_bytes={data.Data.Length}" );

			cancellation.ThrowIfCancellationRequested();
			await ValheimAsyncExecution.SwitchToMainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;

			ThreadSafe.AssertIsMainThread();
			SoundFile sound;
			using ( ValheimDiagnostics.Measure( loadId, "sound-create" ) )
			{
				sound = ValheimSoundConverter.Create( Path, data );
			}

			SoundFile owned = Own( sound );
			if ( owned is null )
			{
				ValheimDiagnostics.Trace( loadId, "sound-complete", "creation returned null or completion was rejected by unmount" );
				return null;
			}

			ValheimDiagnostics.Summary( loadId,
				$"Loaded '{Path}' into memory: codec={data.Codec}, channels={data.Channels}, rate={data.Frequency}, samples={data.SampleCount}." );
			return owned;
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
		{
			ValheimDiagnostics.Trace( loadId, "sound-cancel", $"'{Path}' was cancelled by unmount or engine shutdown" );
			return null;
		}
		catch ( Exception exception )
		{
			if ( cancellation.IsCancellationRequested || !Host.IsMounted || !ReferenceEquals( store, Host.Store ) )
				return null;
			WarnOnce( exception );
			await ValheimAsyncExecution.SwitchToMainThread( CancellationToken.None );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;
			ValheimDiagnostics.Trace( loadId, "sound-fallback", $"creating silent fallback after {exception.GetType().Name}" );
			return Own( CreateSilentFallback() );
		}
	}

	private SoundFile CreateSilentFallback()
	{
		ThreadSafe.AssertIsMainThread();
		return SoundFile.FromPcm( Path, new byte[2], new SoundFile.PcmOptions
		{
			Channels = 1,
			Rate = 48_000,
			Bits = 16
		} );
	}
}

internal sealed class ValheimEffectLoader : ValheimResourceLoader
{
	private readonly object _prefabGate = new();
	private PrefabFile _prefab;
	private bool _prefabClosed;

	public ValheimEffectLoader( ValheimAssetLocation location ) : base( location )
	{
		Flags = ResourceFlags.Effect;
	}

	protected override async Task<object> LoadAsync()
	{
		long loadId = ValheimDiagnostics.NextLoadId();
		ValheimAssetStore store = Host.Store;
		CancellationToken cancellation = Host.GenerationToken;
		try
		{
			if ( store is null || cancellation.IsCancellationRequested || !Host.IsMounted ) return null;
			ValheimDiagnostics.Trace( loadId, "effect-request",
				$"virtual='{Path}', source='{Location.SourcePath}', bundle='{Location.BundleName}', generation={Host.Generation}, store={store.Identity}" );

			ValheimEffectData data;
			using ( ValheimDiagnostics.Measure( loadId, "effect-decode", $"source='{Location.SourcePath}'" ) )
			{
				data = await ValheimAsyncExecution.DecodeAsync( () => store.ReadAsset( Location, asset =>
				{
					ValheimDiagnostics.Trace( loadId, "effect-asset",
						$"serialized='{asset.Main.File.Identity}', path_id={asset.Main.Info.PathId}, class={asset.Main.Info.ClassId}, objects={asset.Objects.Count}" );
					return ValheimEffectDecoder.Decode( asset );
				}, cancellation ), cancellation );
			}

			EffectDependencies dependencies = CollectDependencies( data );
			ValheimDiagnostics.Trace( loadId, "effect-data",
				$"nodes={CountNodes( data.Root )}, particles={CountParticles( data.Root )}, textures={dependencies.Textures.Length}, models={dependencies.Models.Length}, sounds={dependencies.Sounds.Length}" );

			cancellation.ThrowIfCancellationRequested();
			await ValheimAsyncExecution.SwitchToMainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;
			await PreloadDependencies( dependencies, cancellation, loadId );
			await ValheimAsyncExecution.SwitchToMainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;

			ThreadSafe.AssertIsMainThread();
			PrefabFile prefab;
			using ( ValheimDiagnostics.Measure( loadId, "effect-convert" ) )
			{
				prefab = ValheimEffectConverter.Create( Path, data );
			}
			if ( prefab is null || !prefab.IsValid )
				throw new InvalidDataException( "Effect conversion returned a null or invalid prefab." );

			PrefabFile published = Publish( prefab );
			ValheimDiagnostics.Trace( loadId, "effect-complete",
				published is null ? "completion rejected by unmount" : $"prefab='{Path}' published in memory" );
			return published;
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
		{
			ValheimDiagnostics.Trace( loadId, "effect-cancel", $"'{Path}' was cancelled by unmount or engine shutdown" );
			return null;
		}
		catch ( Exception exception )
		{
			if ( cancellation.IsCancellationRequested || !Host.IsMounted || !ReferenceEquals( store, Host.Store ) )
				return null;
			WarnOnce( exception );
			await ValheimAsyncExecution.SwitchToMainThread( CancellationToken.None );
			if ( !Host.IsMounted || !ReferenceEquals( store, Host.Store ) ) return null;
			return Publish( ValheimEffectConverter.Create( Path, new ValheimEffectData
				{
					Name = Location.VirtualPath,
					Root = new ValheimEffectNode { Name = Location.VirtualPath }
				} ) );
		}
	}

	private async Task PreloadDependencies( EffectDependencies dependencies, CancellationToken cancellation, long loadId )
	{
		await Preload( dependencies.Textures, "texture", cancellation, loadId );
		await Preload( dependencies.Models, "model", cancellation, loadId );
		await Preload( dependencies.Sounds, "sound", cancellation, loadId );
	}

	private async Task Preload( string[] paths, string kind, CancellationToken cancellation, long loadId )
	{
		ValheimDiagnostics.Trace( loadId, "effect-dependencies", $"preloading {paths.Length} mounted {kind}(s) asynchronously" );
		foreach ( string path in paths )
		{
			cancellation.ThrowIfCancellationRequested();
			ResourceLoader loader = MountUtility.FindLoader( path );
			object loaded = loader is null ? null : await loader.GetOrCreate();
			cancellation.ThrowIfCancellationRequested();
			bool valid = loaded switch
			{
				Texture texture => texture.IsValid && !texture.IsError && !ReferenceEquals( texture, Texture.Invalid ),
				Model model => model.IsValid && !model.IsError && !ReferenceEquals( model, Model.Error ),
				SoundFile sound => sound.IsValid,
				_ => false
			};
			ValheimDiagnostics.Trace( loadId, "effect-dependency",
				$"kind={kind}, path='{path}', loader={loader?.GetType().Name ?? "missing"}, valid={valid}" );
		}
	}

	private PrefabFile Publish( PrefabFile prefab )
	{
		if ( prefab is null ) return null;
		lock ( _prefabGate )
		{
			if ( !_prefabClosed )
			{
				_prefab = prefab;
				return prefab;
			}
		}

		PrefabBuilder.Destroy( prefab );
		return null;
	}

	private static EffectDependencies CollectDependencies( ValheimEffectData data )
	{
		var textures = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var models = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var sounds = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		Visit( data.Root );
		return new EffectDependencies( [.. textures], [.. models], [.. sounds] );

		void Visit( ValheimEffectNode node )
		{
			foreach ( ValheimParticleData particle in node.ParticleSystems )
			{
				AddMounted( textures, particle.TexturePath );
				AddMounted( models, particle.ModelPath );
			}
			foreach ( ValheimEffectAudioData audio in node.AudioSources ) AddMounted( sounds, audio.SoundPath );
			foreach ( ValheimEffectNode child in node.Children ) Visit( child );
		}
	}

	private static void AddMounted( HashSet<string> paths, string path )
	{
		if ( !string.IsNullOrWhiteSpace( path ) && path.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) )
			paths.Add( path );
	}

	private static int CountNodes( ValheimEffectNode node ) => 1 + node.Children.Sum( CountNodes );
	private static int CountParticles( ValheimEffectNode node ) => node.ParticleSystems.Count + node.Children.Sum( CountParticles );
	private readonly record struct EffectDependencies( string[] Textures, string[] Models, string[] Sounds );

	protected override void Shutdown()
	{
		PrefabFile prefab;
		lock ( _prefabGate )
		{
			_prefabClosed = true;
			prefab = _prefab;
			_prefab = null;
		}
		PrefabBuilder.Destroy( prefab );
		base.Shutdown();
	}
}
