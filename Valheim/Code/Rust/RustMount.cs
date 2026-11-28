namespace Sandbox.Mounting.Rust;

using Sandbox.Mounting.Valheim;

/// <summary>
/// Mount for assets from a locally installed Steam copy of Rust.
/// </summary>
public sealed class RustMount : BaseGameMount
{
	private const long AppId = 252490;
	private static long _nextGeneration;
	internal BaseFileSystem Files { get; private set; }
	private volatile ValheimAssetStore _store;
	private CancellationTokenSource _mountCancellation;
	private CancellationToken _generationToken;

	public override string Ident => "rust";
	public override string Title => "Rust";
	public override long? SteamAppId => AppId;
	internal RustCatalog Catalog { get; private set; }
	internal ValheimAssetStore Store => _store;
	internal CancellationToken GenerationToken => _generationToken;
	internal long Generation { get; private set; }

	protected override void Initialize( InitializeContext context )
	{
		Files = context.GetFileSystem( AppId );
		IsInstalled = Files is not null && Files.FileExists( "Bundles/shared/items.preload.bundle" );
	}

	protected override Task Mount( MountContext context )
	{
		_mountCancellation = new CancellationTokenSource();
		_generationToken = _mountCancellation.Token;
		Generation = Interlocked.Increment( ref _nextGeneration );
		try
		{
			Catalog = RustCatalog.Read( Files );
			string[] textureBundles = Files.FindFile( "Bundles/textures", "*.bundle" )
				.OrderBy( path => path, StringComparer.OrdinalIgnoreCase )
				.Select( path => $"textures/{path}" ).ToArray();
			ValheimManifest manifest = RustUnityIndex.Build( Files, ["shared/items.preload.bundle", .. textureBundles] );
			_store = new ValheimAssetStore( Files, "/", "Bundles", manifest, _generationToken, "rust" );
			foreach ( RustItemIcon icon in Catalog.ItemIcons )
				context.Add( ResourceType.Texture, icon.VirtualPath, new RustItemIconLoader( icon.FileName ) );
			foreach ( ValheimAssetLocation asset in manifest.Assets )
			{
				switch ( asset.Kind )
				{
					case ValheimAssetKind.Model:
						context.Add( ResourceType.Model, asset.VirtualPath, new RustModelLoader( asset ) );
						break;
					case ValheimAssetKind.Sound:
						context.Add( ResourceType.Sound, asset.VirtualPath, new RustSoundLoader( asset ) );
						break;
					case ValheimAssetKind.Texture:
						context.Add( ResourceType.Texture, asset.VirtualPath, new UnityTextureLoader<RustMount>( asset, _store, _generationToken ) );
						break;
				}
			}
			IsMounted = true;
			Log.Info( $"Registered {Catalog.ItemIconCount:N0} lazy item-icon textures, {manifest.Assets.Count:N0} lazy Unity assets across {textureBundles.Length + 1:N0} bundles; generation={Generation}." );
			return Task.CompletedTask;
		}
		catch
		{
			_mountCancellation.Cancel();
			Interlocked.Exchange( ref _store, null )?.Dispose();
			_mountCancellation.Dispose();
			_mountCancellation = null;
			_generationToken = new CancellationToken( canceled: true );
			throw;
		}
	}

	protected override void Shutdown()
	{
		CancellationTokenSource cancellation = _mountCancellation;
		cancellation?.Cancel();
		ValheimAssetStore store = Interlocked.Exchange( ref _store, null );
		store?.Dispose();
		Catalog = null;
		_mountCancellation = null;
		_generationToken = new CancellationToken( canceled: true );
		if ( cancellation is not null ) _ = DisposeGenerationWhenStoreCloses( cancellation, store );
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
