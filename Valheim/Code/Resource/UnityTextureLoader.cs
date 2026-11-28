namespace Sandbox.Mounting.Valheim;

internal sealed class UnityTextureLoader<TMount>( ValheimAssetLocation location, ValheimAssetStore store, CancellationToken cancellation ) : ResourceLoader<TMount>
	where TMount : BaseGameMount
{
	protected override async Task<object> LoadAsync()
	{
		if ( cancellation.IsCancellationRequested || !Host.IsMounted ) return null;

		try
		{
			ValheimTextureData data = await ValheimAsyncExecution.DecodeAsync(
				() => store.ReadAsset( location, asset => ValheimTextureDecoder.Decode( asset.Main ), cancellation ), cancellation );
			await ValheimAsyncExecution.SwitchToMainThread( cancellation );
			if ( !Host.IsMounted || cancellation.IsCancellationRequested ) return null;
			return ValheimTextureConverter.Create( data );
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
		{
			return null;
		}
		catch ( Exception exception ) when ( exception is InvalidDataException or NotSupportedException or IOException )
		{
			Log.Warning( exception, $"Unity texture '{location.SourcePath}' could not be decoded." );
			return Texture.Invalid;
		}
	}
}
