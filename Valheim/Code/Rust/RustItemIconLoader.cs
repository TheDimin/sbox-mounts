using Sandbox.Mounting.Valheim;

namespace Sandbox.Mounting.Rust;

/// <summary>
/// Lazily converts Rust's loose item PNGs into native runtime textures. Image decoding and GPU
/// construction are separated so disk I/O never runs on the engine main thread.
/// </summary>
internal sealed class RustItemIconLoader( string fileName ) : ResourceLoader<RustMount>
{
	private const int MaximumIconBytes = 16 * 1024 * 1024;
	private readonly string _sourcePath = $"Bundles/items/{fileName}";

	protected override async Task<object> LoadAsync()
	{
		try
		{
			CancellationToken cancellation = Host.GenerationToken;
			byte[] source = await ValheimAsyncExecution.DecodeAsync( ReadSource, cancellation );
			await GameTask.MainThread( cancellation );
			if ( !Host.IsMounted ) return null;
			ThreadSafe.AssertIsMainThread();
			using Bitmap bitmap = Bitmap.CreateFromBytes( source );
			Texture texture = bitmap?.ToTexture();
			if ( texture is null || !texture.IsValid || texture.IsError )
				throw new InvalidDataException( $"Rust icon '{_sourcePath}' could not be decoded as an image." );
			return texture;
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or InvalidDataException )
		{
			Log.Warning( exception, $"Rust item icon '{_sourcePath}' could not be loaded." );
			return Texture.Invalid;
		}
	}

	private byte[] ReadSource()
	{
		using Stream stream = Host.Files.OpenRead( _sourcePath );
		if ( stream.Length <= 0 || stream.Length > MaximumIconBytes )
			throw new InvalidDataException( $"Rust item icon size {stream.Length:N0} is outside the supported range." );
		byte[] data = new byte[checked((int)stream.Length)];
		stream.ReadExactly( data );
		return data;
	}
}
