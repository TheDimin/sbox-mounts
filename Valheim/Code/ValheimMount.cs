namespace Sandbox.Mounting.Valheim;

/// <summary>
/// Lazily exposes assets from a locally installed Steam copy of Valheim.
/// </summary>
public sealed class ValheimMount : BaseGameMount
{
	private const long AppId = 892970;
	private static long _nextGeneration;
	private const string DataDirectory = "valheim_Data";
	private BaseFileSystem _files;
	private string _softReferenceDirectory;
	private CancellationTokenSource _mountCancellation;
	private CancellationToken _generationToken;
	private volatile ValheimAssetStore _store;

	internal ValheimAssetStore Store => _store;
	internal CancellationToken GenerationToken => _generationToken;
	internal long Generation { get; private set; }
	internal long StoreIdentity => Store?.Identity ?? 0;

	public override string Ident => "valheim";
	public override string Title => "Valheim";
	public override long? SteamAppId => AppId;

	protected override void Initialize( InitializeContext context )
	{
		_files = context.GetFileSystem( AppId );
		if ( _files is null ) return;
		_softReferenceDirectory = $"{DataDirectory}/StreamingAssets/SoftRef";
		IsInstalled = _files.DirectoryExists( $"{_softReferenceDirectory}/Bundles" )
			&& _files.FileExists( $"{_softReferenceDirectory}/manifest" )
			&& _files.FileExists( $"{_softReferenceDirectory}/manifest_extended" );
	}

	protected override Task Mount( MountContext context )
	{
		// Mounts persist across game/menu GlobalContext resets. TaskSource's token belongs
		// to the current game session, so linking to it poisons every uncached asset when
		// play mode or a project load resets that session while this mount stays enabled.
		_mountCancellation = new CancellationTokenSource();
		_generationToken = _mountCancellation.Token;
		Generation = Interlocked.Increment( ref _nextGeneration );
		try
		{
			ValheimManifest manifest = ValheimManifestParser.Parse( _files,
				Path.Combine( _softReferenceDirectory, "manifest" ),
				Path.Combine( _softReferenceDirectory, "manifest_extended" ) );
			_store = new ValheimAssetStore( _files, DataDirectory, _softReferenceDirectory, manifest, _generationToken );
			ValheimAssetStore store = _store;
			foreach ( ValheimAssetLocation asset in manifest.Assets )
			{
				ResourceLoader loader = asset.Kind switch
				{
					ValheimAssetKind.Model => new ValheimModelLoader( asset ),
					ValheimAssetKind.Texture => new ValheimTextureLoader( asset ),
					ValheimAssetKind.Material => new ValheimMaterialLoader( asset ),
					ValheimAssetKind.Sound => new ValheimSoundLoader( asset ),
					ValheimAssetKind.Effect => new ValheimEffectLoader( asset ),
					_ => null
				};
				if ( loader is null ) continue;
				ResourceType type = asset.Kind switch
				{
					ValheimAssetKind.Model => ResourceType.Model,
					ValheimAssetKind.Texture => ResourceType.Texture,
					ValheimAssetKind.Material => ResourceType.Material,
					ValheimAssetKind.Sound => ResourceType.Sound,
					ValheimAssetKind.Effect => ResourceType.PrefabFile,
					_ => ResourceType.None
				};
				context.Add( type, asset.VirtualPath, loader );
			}

			IsMounted = true;
			Log.Info( $"Registered {manifest.Assets.Count:N0} lazy Valheim resources." );
			return Task.CompletedTask;
		}
		catch
		{
			_mountCancellation.Cancel();
			Interlocked.Exchange( ref _store, null )?.Dispose();
			_mountCancellation.Dispose();
			_mountCancellation = null;
			throw;
		}
	}

	protected override void Shutdown()
	{
		CancellationTokenSource cancellation = _mountCancellation;
		cancellation?.Cancel();
		ValheimAssetStore store = Interlocked.Exchange( ref _store, null );
		store?.Dispose();
		_mountCancellation = null;
		_generationToken = new CancellationToken( canceled: true );
		if ( cancellation is not null ) _ = DisposeGenerationWhenStoreCloses( cancellation, store );
		ValheimMaterialConverter.Shutdown();
		IsMounted = false;
	}

	private static async Task DisposeGenerationWhenStoreCloses( CancellationTokenSource cancellation, ValheimAssetStore store )
	{
		try
		{
			if ( store is not null ) await store.WhenClosed;
		}
		finally
		{
			cancellation.Dispose();
		}
	}
}
