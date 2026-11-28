namespace Sandbox.Mounting.Valheim;

/// <summary>
/// The common two-phase execution boundary for Valheim resources: serialized data is
/// decoded on a worker and native engine resources are created only after returning
/// to the main thread.
/// </summary>
internal static class ValheimAsyncExecution
{
	public static async Task<T> DecodeAsync<T>( Func<T> decode, CancellationToken cancellation )
	{
		ArgumentNullException.ThrowIfNull( decode );
		await GameTask.WorkerThread( cancellation );
		cancellation.ThrowIfCancellationRequested();
		return decode();
	}

	public static async Task SwitchToMainThread( CancellationToken cancellation )
	{
		await GameTask.MainThread( cancellation );
		cancellation.ThrowIfCancellationRequested();
		ThreadSafe.AssertIsMainThread();
	}
}
