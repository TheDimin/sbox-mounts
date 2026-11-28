namespace Sandbox.Mounting.Valheim;

internal static class ValheimManifestParser
{
	private static readonly HashSet<string> ModelExtensions = new( StringComparer.OrdinalIgnoreCase )
	{
		".fbx", ".obj", ".dae"
	};

	private static readonly HashSet<string> TextureExtensions = new( StringComparer.OrdinalIgnoreCase )
	{
		".png", ".tga", ".jpg", ".jpeg", ".bmp", ".dds", ".psd", ".tif", ".tiff", ".exr", ".hdr"
	};

	private static readonly HashSet<string> SoundExtensions = new( StringComparer.OrdinalIgnoreCase )
	{
		".wav", ".mp3", ".ogg"
	};

	private static readonly HashSet<string> FoliageSegments = new( StringComparer.OrdinalIgnoreCase )
	{
		"vegetation", "foliage", "tree", "trees", "bush", "bushes", "grass", "plant", "plants", "flora"
	};

	public static ValheimManifest Parse( BaseFileSystem files, string manifestPath )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( manifestPath );

		var dependencies = new Dictionary<string, IReadOnlyList<string>>( StringComparer.OrdinalIgnoreCase );
		var rawAssets = new List<RawAsset>();
		using var reader = new StreamReader( files.OpenRead( manifestPath ) );
		var version = 0;
		var bundlesDirectory = "./Bundles";
		var inAssets = false;
		string bundle = null;
		List<string> bundleDependencies = null;
		string assetId = null;
		string assetBundle = null;

		while ( reader.ReadLine() is { } sourceLine )
		{
			var line = sourceLine.Trim();
			if ( line.Length == 0 || line.Equals( "SoftRef manifest - Text", StringComparison.Ordinal ) )
				continue;

			if ( line.StartsWith( "version:", StringComparison.Ordinal ) )
			{
				_ = int.TryParse( Value( line ), out version );
				continue;
			}

			if ( line.StartsWith( "bundles directory:", StringComparison.Ordinal ) )
			{
				bundlesDirectory = Value( line );
				continue;
			}

			if ( line.Equals( "asset locations:", StringComparison.Ordinal ) )
			{
				CommitDependency( dependencies, bundle, bundleDependencies );
				bundle = null;
				bundleDependencies = null;
				inAssets = true;
				continue;
			}

			if ( !inAssets )
			{
				if ( line.StartsWith( "- bundle:", StringComparison.Ordinal ) )
				{
					CommitDependency( dependencies, bundle, bundleDependencies );
					bundle = Value( line );
					bundleDependencies = [];
				}
				else if ( line.StartsWith( "- ", StringComparison.Ordinal ) && bundleDependencies is not null )
				{
					var dependency = line[2..].Trim();
					if ( dependency.Length != 0 ) bundleDependencies.Add( dependency );
				}

				continue;
			}

			if ( line.StartsWith( "- asset ID:", StringComparison.Ordinal ) )
			{
				assetId = Value( line );
				assetBundle = null;
			}
			else if ( line.StartsWith( "bundle:", StringComparison.Ordinal ) )
			{
				assetBundle = Value( line );
			}
			else if ( line.StartsWith( "path in bundle:", StringComparison.Ordinal ) )
			{
				var path = Value( line );
				if ( assetId is not null && assetBundle is not null && path.Length != 0 )
					rawAssets.Add( new RawAsset( assetId, assetBundle, path ) );
				assetId = null;
				assetBundle = null;
			}
		}

		CommitDependency( dependencies, bundle, bundleDependencies );

		if ( version != 2 )
			throw new InvalidDataException( $"Unsupported Valheim SoftRef manifest version {version}." );
		ValidateDependencyGraph( dependencies );
		return new ValheimManifest
		{
			Version = version,
			BundlesDirectory = bundlesDirectory,
			Dependencies = dependencies,
			Assets = BuildLocations( rawAssets ),
			AnimationAssets = BuildAnimationLocations( rawAssets )
		};
	}

	/// <summary>
	/// Combines Valheim's runtime manifest with its extended asset catalog. The former contains
	/// dependency edges for gameplay bundles while the latter supplies the bulk visual/audio inventory.
	/// </summary>
	public static ValheimManifest Parse( BaseFileSystem files, string manifestPath, string extendedManifestPath )
	{
		ValheimManifest runtime = Parse( files, manifestPath );
		ValheimManifest extended = Parse( files, extendedManifestPath );
		if ( runtime.Version != extended.Version )
			throw new InvalidDataException( $"Valheim manifest versions do not match ({runtime.Version} and {extended.Version})." );
		if ( !string.Equals( runtime.BundlesDirectory, extended.BundlesDirectory, StringComparison.OrdinalIgnoreCase ) )
			throw new InvalidDataException( "Valheim manifests specify different bundle directories." );

		var dependencies = new Dictionary<string, IReadOnlyList<string>>( StringComparer.OrdinalIgnoreCase );
		foreach ( ValheimManifest source in new[] { runtime, extended } )
		{
			foreach ( var (bundle, values) in source.Dependencies )
			{
				if ( dependencies.TryGetValue( bundle, out IReadOnlyList<string> existing ) )
					dependencies[bundle] = existing.Concat( values ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
				else
					dependencies.Add( bundle, values.ToArray() );
			}
		}

		var assets = new List<ValheimAssetLocation>( runtime.Assets.Count + extended.Assets.Count );
		var seenAssets = new HashSet<(string Id, string Bundle, string Source)>( new AssetIdentityComparer() );
		var usedPaths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( ValheimAssetLocation source in runtime.Assets.Concat( extended.Assets ) )
		{
			if ( !seenAssets.Add( (source.AssetId, source.BundleName, source.SourcePath) ) ) continue;
			string path = MakeUnique( source.VirtualPath, new RawAsset( source.AssetId, source.BundleName, source.SourcePath ), usedPaths );
			assets.Add( source with { VirtualPath = path } );
		}
		IReadOnlyList<ValheimAssetLocation> animationAssets = MergeAnimationLocations( runtime.AnimationAssets.Concat( extended.AnimationAssets ) );

		ValidateDependencyGraph( dependencies );
		return new ValheimManifest
		{
			Version = runtime.Version,
			BundlesDirectory = runtime.BundlesDirectory,
			Dependencies = dependencies,
			Assets = assets,
			AnimationAssets = animationAssets
		};
	}

	private static IReadOnlyList<ValheimAssetLocation> BuildAnimationLocations( IEnumerable<RawAsset> rawAssets )
	{
		var result = new List<ValheimAssetLocation>();
		var usedPaths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( RawAsset asset in rawAssets )
		{
			string normalized = asset.SourcePath.Replace( '\\', '/' ).Trim( '/' );
			string extension = Path.GetExtension( normalized );
			bool characterClip = normalized.StartsWith( "Assets/Characters/", StringComparison.OrdinalIgnoreCase ) &&
				extension.Equals( ".anim", StringComparison.OrdinalIgnoreCase );
			if ( !characterClip && !IsAnimationCarrier( normalized ) ) continue;
			string stem = normalized[7..^extension.Length];
			string path = MakeUnique( SanitizePath( $"animations/{stem}" ), asset, usedPaths );
			// Auxiliary clips and animation-only FBX carriers are deliberately not registered as
			// standalone model paths; compatible models fold them into their generated Model resource.
			result.Add( new ValheimAssetLocation( asset.AssetId, asset.BundleName, asset.SourcePath, path, ValheimAssetKind.Model ) );
		}
		return result;
	}

	private static IReadOnlyList<ValheimAssetLocation> MergeAnimationLocations( IEnumerable<ValheimAssetLocation> sources )
	{
		var result = new List<ValheimAssetLocation>();
		var seen = new HashSet<(string Id, string Bundle, string Source)>( new AssetIdentityComparer() );
		var paths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( ValheimAssetLocation source in sources )
		{
			if ( !seen.Add( (source.AssetId, source.BundleName, source.SourcePath) ) ) continue;
			string path = MakeUnique( source.VirtualPath, new RawAsset( source.AssetId, source.BundleName, source.SourcePath ), paths );
			result.Add( source with { VirtualPath = path } );
		}
		return result;
	}

	private static IReadOnlyList<ValheimAssetLocation> BuildLocations( List<RawAsset> rawAssets )
	{
		var result = new List<ValheimAssetLocation>( rawAssets.Count );
		var usedPaths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var asset in rawAssets )
		{
			if ( !TryClassify( asset.SourcePath, out var kind, out var basePath ) )
				continue;

			var virtualPath = MakeUnique( SanitizePath( basePath ), asset, usedPaths );
			result.Add( new ValheimAssetLocation( asset.AssetId, asset.BundleName, asset.SourcePath, virtualPath, kind ) );
		}

		return result;
	}

	private static bool TryClassify( string sourcePath, out ValheimAssetKind kind, out string virtualPath )
	{
		kind = default;
		virtualPath = null;

		var normalized = sourcePath.Replace( '\\', '/' ).Trim( '/' );
		if ( !normalized.StartsWith( "Assets/", StringComparison.OrdinalIgnoreCase ) )
			return false;

		var relative = normalized[7..];
		var extension = Path.GetExtension( relative );
		var stem = relative[..^extension.Length];

		if ( ModelExtensions.Contains( extension ) )
		{
			if ( IsAnimationCarrier( normalized ) ) return false;
			kind = ValheimAssetKind.Model;
			if ( relative.StartsWith( "Characters/", StringComparison.OrdinalIgnoreCase ) )
				virtualPath = $"models/characters/{stem[11..]}";
			else if ( relative.Split( '/', StringSplitOptions.RemoveEmptyEntries ).Any( FoliageSegments.Contains ) )
				virtualPath = $"models/foliage/{stem}";
			else
				virtualPath = $"models/static/{stem}";
			return true;
		}

		if ( TextureExtensions.Contains( extension ) )
		{
			kind = ValheimAssetKind.Texture;
			virtualPath = $"textures/{stem}";
			return true;
		}

		if ( extension.Equals( ".mat", StringComparison.OrdinalIgnoreCase ) )
		{
			kind = ValheimAssetKind.Material;
			virtualPath = $"materials/{stem}";
			return true;
		}

		if ( SoundExtensions.Contains( extension ) )
		{
			kind = ValheimAssetKind.Sound;
			var category = relative.StartsWith( "Audio/Music/", StringComparison.OrdinalIgnoreCase ) ? "music" : "sfx";
			virtualPath = $"sounds/{category}/{stem}";
			return true;
		}

		if ( extension.Equals( ".prefab", StringComparison.OrdinalIgnoreCase ) && IsEffectPath( relative ) )
		{
			kind = ValheimAssetKind.Effect;
			virtualPath = $"effects/{stem}";
			return true;
		}

		return false;
	}

	internal static bool IsAnimationCarrier( string sourcePath )
	{
		string normalized = sourcePath.Replace( '\\', '/' ).Trim( '/' );
		if ( !ModelExtensions.Contains( Path.GetExtension( normalized ) ) ) return false;
		string wrapped = $"/{normalized}/";
		return wrapped.Contains( "/animations/", StringComparison.OrdinalIgnoreCase ) ||
			Path.GetFileNameWithoutExtension( normalized ).Contains( "_anim", StringComparison.OrdinalIgnoreCase );
	}

	private static bool IsEffectPath( string relative )
	{
		if ( relative.StartsWith( "Effects/", StringComparison.OrdinalIgnoreCase ) ) return true;
		var segments = relative.Split( '/', StringSplitOptions.RemoveEmptyEntries );
		if ( segments.Any( x => x.Equals( "fx", StringComparison.OrdinalIgnoreCase ) || x.Equals( "vfx", StringComparison.OrdinalIgnoreCase ) ) ) return true;
		var name = Path.GetFileNameWithoutExtension( relative );
		return name.StartsWith( "fx_", StringComparison.OrdinalIgnoreCase ) || name.StartsWith( "vfx_", StringComparison.OrdinalIgnoreCase );
	}

	private static string MakeUnique( string basePath, RawAsset asset, HashSet<string> usedPaths )
	{
		if ( usedPaths.Add( basePath ) ) return basePath;
		var extension = Path.GetExtension( asset.SourcePath ).TrimStart( '.' ).ToLowerInvariant();
		var withExtension = $"{basePath}__{extension}";
		if ( usedPaths.Add( withExtension ) ) return withExtension;
		var withBundle = $"{withExtension}__{Prefix( asset.BundleName )}";
		if ( usedPaths.Add( withBundle ) ) return withBundle;
		var withAsset = $"{withBundle}__{Prefix( asset.AssetId )}";
		if ( usedPaths.Add( withAsset ) ) return withAsset;
		for ( int suffix = 2; ; ++suffix )
		{
			string numbered = $"{withAsset}__{suffix}";
			if ( usedPaths.Add( numbered ) ) return numbered;
		}
	}

	private static string SanitizePath( string value )
	{
		var output = new StringBuilder( value.Length );
		var previousSlash = false;
		foreach ( var c in value.Replace( '\\', '/' ).ToLowerInvariant() )
		{
			if ( c == '/' )
			{
				if ( !previousSlash ) output.Append( c );
				previousSlash = true;
				continue;
			}

			previousSlash = false;
			output.Append( char.IsLetterOrDigit( c ) || c is '_' or '-' or '.' ? c : '_' );
		}

		var path = output.ToString().Trim( '/', '.' );
		if ( path.Split( '/' ).Any( x => x is "." or ".." ) )
			throw new InvalidDataException( $"Unsafe asset path '{value}'." );
		return path;
	}

	private static void CommitDependency( Dictionary<string, IReadOnlyList<string>> result, string bundle, List<string> dependencies )
	{
		if ( string.IsNullOrWhiteSpace( bundle ) ) return;
		result[bundle] = dependencies?.Distinct( StringComparer.OrdinalIgnoreCase ).ToArray() ?? [];
	}

	private static void ValidateDependencyGraph( IReadOnlyDictionary<string, IReadOnlyList<string>> dependencies )
	{
		var state = new Dictionary<string, byte>( StringComparer.OrdinalIgnoreCase );
		var stack = new List<string>();

		void Visit( string bundle )
		{
			if ( state.TryGetValue( bundle, out byte current ) )
			{
				if ( current == 2 ) return;
				if ( current == 1 )
				{
					int start = stack.FindIndex( value => string.Equals( value, bundle, StringComparison.OrdinalIgnoreCase ) );
					string cycle = string.Join( " -> ", stack.Skip( Math.Max( 0, start ) ).Append( bundle ) );
					throw new InvalidDataException( $"Valheim bundle dependency cycle detected: {cycle}." );
				}
			}

			state[bundle] = 1;
			stack.Add( bundle );
			if ( dependencies.TryGetValue( bundle, out IReadOnlyList<string> children ) )
				foreach ( string child in children ) Visit( child );
			stack.RemoveAt( stack.Count - 1 );
			state[bundle] = 2;
		}

		foreach ( string bundle in dependencies.Keys ) Visit( bundle );
	}

	private static string Prefix( string value ) => value.Length <= 8 ? value : value[..8];
	private static string Value( string line ) => line[(line.IndexOf( ':' ) + 1)..].Trim();
	private sealed record RawAsset( string AssetId, string BundleName, string SourcePath );

	private sealed class AssetIdentityComparer : IEqualityComparer<(string Id, string Bundle, string Source)>
	{
		public bool Equals( (string Id, string Bundle, string Source) left, (string Id, string Bundle, string Source) right ) =>
			string.Equals( left.Id, right.Id, StringComparison.OrdinalIgnoreCase ) &&
			string.Equals( left.Bundle, right.Bundle, StringComparison.OrdinalIgnoreCase ) &&
			string.Equals( left.Source, right.Source, StringComparison.OrdinalIgnoreCase );

		public int GetHashCode( (string Id, string Bundle, string Source) value ) => HashCode.Combine(
			StringComparer.OrdinalIgnoreCase.GetHashCode( value.Id ),
			StringComparer.OrdinalIgnoreCase.GetHashCode( value.Bundle ),
			StringComparer.OrdinalIgnoreCase.GetHashCode( value.Source ) );
	}
}
