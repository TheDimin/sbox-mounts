using Sandbox.Mounting.Valheim;

namespace Sandbox.Mounting.Rust;

internal sealed class RustModelLoader( ValheimAssetLocation location ) : ResourceLoader<RustMount>
{
	protected override async Task<object> LoadAsync()
	{
		ValheimAssetStore store = Host.Store;
		if ( store is null || !Host.IsMounted ) return null;
		CancellationToken cancellation = Host.GenerationToken;
		try
		{
			ValheimModelData data = await ValheimAsyncExecution.DecodeAsync( () => store.ReadAsset( location,
				asset => ValheimModelDecoder.Decode( asset, cancellation ), cancellation ), cancellation );
			await GameTask.MainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( Host.Store, store ) ) return null;
			ThreadSafe.AssertIsMainThread();
			Model model = ValheimModelConverter.Create( Path, data );
			if ( model is null || !model.IsValid || model.IsError || model.MeshCount == 0 ) return Model.Error;
			Log.Info( $"Rust model loaded '{location.SourcePath}' meshes={data.Meshes.Count} bones={data.Bones.Count} animations={data.Animations.Count}." );
			return model;
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested ) { return null; }
		catch ( Exception exception ) when ( exception is InvalidDataException or NotSupportedException or IOException )
		{
			Log.Warning( exception, $"Rust model '{location.SourcePath}' could not be decoded." );
			return Model.Error;
		}
	}
}

internal sealed class RustSoundLoader( ValheimAssetLocation location ) : ResourceLoader<RustMount>
{
	protected override async Task<object> LoadAsync()
	{
		ValheimAssetStore store = Host.Store;
		if ( store is null || !Host.IsMounted ) return null;
		CancellationToken cancellation = Host.GenerationToken;
		try
		{
			ValheimSoundData data = await ValheimAsyncExecution.DecodeAsync( () => store.ReadAsset( location, asset =>
			{
				ValheimObjectHandle clip = asset.Main.Info.ClassId == ValheimAudioClipDecoder.ClassId
					? asset.Main : asset.OfClass( ValheimAudioClipDecoder.ClassId ).FirstOrDefault();
				if ( clip is null ) throw new InvalidDataException( "Unity asset has no AudioClip object." );
				return ValheimAudioClipDecoder.Decode( clip, false );
			}, cancellation ), cancellation );
			await GameTask.MainThread( cancellation );
			if ( !Host.IsMounted || !ReferenceEquals( Host.Store, store ) ) return null;
			ThreadSafe.AssertIsMainThread();
			SoundFile sound = ValheimSoundConverter.Create( Path, data );
			Log.Info( $"Rust sound loaded '{location.SourcePath}'." );
			return sound;
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested ) { return null; }
		catch ( Exception exception ) when ( exception is InvalidDataException or NotSupportedException or IOException )
		{
			Log.Warning( exception, $"Rust sound '{location.SourcePath}' could not be decoded." );
			return SoundFile.FromPcm( Path, new byte[2], new SoundFile.PcmOptions { Channels = 1, Rate = 48_000, Bits = 16 } );
		}
	}
}
