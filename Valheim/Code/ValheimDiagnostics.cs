using Sandbox.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Sandbox.Mounting.Valheim;

/// <summary>
/// Opt-in diagnostics for the local Valheim mount. Detailed logging is deliberately
/// disabled by default because browsing a mount can touch thousands of resources.
/// </summary>
internal static class ValheimDiagnostics
{
	private const string GoldenBarrelPath = "mount://valheim/models/static/world/props/hildirwagon/marketprops/model/hildirbarrel.vmdl";
	private static readonly Logger Log = new( "valheim" );
	private static readonly ConcurrentDictionary<string, byte> Warned = new( StringComparer.Ordinal );
	private static long _nextLoadId;

	public static bool Enabled => false;

	public static long NextLoadId() => Interlocked.Increment( ref _nextLoadId );

	public static bool RequiresCompleteVisualChain( string path ) =>
		string.Equals( path, GoldenBarrelPath, StringComparison.OrdinalIgnoreCase );

	public static void Trace( long loadId, string stage, string message )
	{
		if ( !Enabled ) return;
		Log.Info( $"[load:{loadId:D6}] [{stage}] {message}" );
	}

	public static void Trace( string stage, string message )
	{
		if ( !Enabled ) return;
		Log.Info( $"[{stage}] {message}" );
	}

	public static void Summary( long loadId, string message ) =>
		Log.Info( $"[load:{loadId:D6}] {message}" );

	public static void WarningOnce( string key, Exception exception, string message )
	{
		if ( !Warned.TryAdd( key, 0 ) ) return;
		Log.Warning( exception, message );
	}

	public static IDisposable Measure( long loadId, string stage, string detail = null ) =>
		new TimingScope( loadId, stage, detail );

	private sealed class TimingScope : IDisposable
	{
		private readonly long _loadId;
		private readonly string _stage;
		private readonly Stopwatch _watch = Stopwatch.StartNew();

		public TimingScope( long loadId, string stage, string detail )
		{
			_loadId = loadId;
			_stage = stage;
			Trace( loadId, stage, string.IsNullOrWhiteSpace( detail ) ? "begin" : $"begin; {detail}" );
		}

		public void Dispose()
		{
			_watch.Stop();
			Trace( _loadId, _stage, $"end; elapsed_ms={_watch.Elapsed.TotalMilliseconds:F2}" );
		}
	}
}
