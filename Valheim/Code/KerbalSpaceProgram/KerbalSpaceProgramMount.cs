using Sandbox.Mounting.Valheim;

namespace Sandbox.Mounting.KerbalSpaceProgram;

/// <summary>
/// Mounts supported textures from UnityFS bundles installed under KSP's GameData folder.
/// </summary>
public sealed class KerbalSpaceProgramMount : BaseGameMount
{
	private const long AppId = 220200;
	private const string GameData = "GameData";
	private BaseFileSystem _files;
	private ValheimAssetStore _store;
	private CancellationTokenSource _lifetime;

	internal BaseFileSystem Files => _files;

	public override string Ident => "kerbalspaceprogram";
	public override string Title => "Kerbal Space Program";
	public override long? SteamAppId => AppId;

	protected override void Initialize( InitializeContext context )
	{
		_files = context.GetFileSystem( AppId );
		IsInstalled = _files is not null && _files.DirectoryExists( GameData );
	}

	protected override Task Mount( MountContext context )
	{
		ValheimManifest manifest = BuildManifest( _files );

		_lifetime = new CancellationTokenSource();
		try
		{
			_store = new ValheimAssetStore( _files, GameData, GameData, manifest, _lifetime.Token, Ident );
			foreach ( ValheimAssetLocation asset in manifest.Assets )
				context.Add( ResourceType.Texture, asset.VirtualPath,
					new UnityTextureLoader<KerbalSpaceProgramMount>( asset, _store, _lifetime.Token ) );
			foreach ( KspPart part in KspPart.Supported )
			{
				if ( !_files.FileExists( $"{part.Source}/model.mu" ) || !_files.FileExists( $"{part.Source}/{part.Config}" ) ) continue;
				context.Add( ResourceType.Model, part.VirtualPath, new KspPartModelLoader( part, _lifetime.Token ) );
				context.Add( ResourceType.PrefabFile, part.VirtualPath, new KspPartPrefabLoader( part, _lifetime.Token ) );
			}
			IsMounted = true;
			return Task.CompletedTask;
		}
		catch
		{
			Shutdown();
			throw;
		}
	}

	protected override void Shutdown()
	{
		IsMounted = false;
		var lifetime = Interlocked.Exchange( ref _lifetime, null );
		var store = Interlocked.Exchange( ref _store, null );
		lifetime?.Cancel();
		store?.Dispose();
		if ( lifetime is not null ) _ = DisposeWhenClosed( store, lifetime );
	}

	private static async Task DisposeWhenClosed( ValheimAssetStore store, CancellationTokenSource lifetime )
	{
		try
		{
			if ( store is not null ) await store.WhenClosed;
		}
		finally
		{
			lifetime.Dispose();
		}
	}

	internal static ValheimManifest BuildManifest( BaseFileSystem files )
	{
		string[] bundles = files.FindFile( GameData, recursive: true )
			.Where( path => IsUnityBundle( files, path ) ).OrderBy( path => path, StringComparer.OrdinalIgnoreCase ).ToArray();
		using var index = UnityBundleAssetIndex.Build( files, GameData, bundles,
			static ( _, classId ) => classId == ValheimTextureDecoder.ClassId ? ValheimAssetKind.Texture : null );
		return new ValheimManifest
		{
			Version = 1,
			BundlesDirectory = ".",
			Dependencies = new Dictionary<string, IReadOnlyList<string>>( StringComparer.OrdinalIgnoreCase ),
			Assets = index.Assets
		};
	}

	private static bool IsUnityBundle( BaseFileSystem files, string path )
	{
		string extension = Path.GetExtension( path ).ToLowerInvariant();
		if ( extension is not ("" or ".unity3d" or ".bundle" or ".assetbundle" or ".ab") ) return false;

		try
		{
			using Stream stream = files.OpenRead( $"{GameData}/{path}" );
			Span<byte> signature = stackalloc byte[8];
			return stream.ReadAtLeast( signature, signature.Length, throwOnEndOfStream: false ) == signature.Length
				&& signature.SequenceEqual( "UnityFS\0"u8 );
		}
		catch ( IOException )
		{
			return false;
		}
	}
}
