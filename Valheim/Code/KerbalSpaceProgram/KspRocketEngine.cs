using Sandbox.Mounting.Valheim;

namespace Sandbox.Mounting.KerbalSpaceProgram;

[Title( "KSP Fuel Tank" ), Category( "KSP" )]
public sealed class KspFuelTank : Component
{
	internal const float KilogramsPerUnit = 5;
	private float _dryMass;

	[Property, Sync] public float LiquidFuel { get; set; }
	[Property, Sync] public float Oxidizer { get; set; }

	protected override void OnStart()
	{
		_dryMass = GetComponent<Rigidbody>()?.MassOverride ?? 0;
		UpdateMass();
	}

	internal void Draw( float fuel, float oxidizer )
	{
		LiquidFuel = Math.Max( 0, LiquidFuel - fuel );
		Oxidizer = Math.Max( 0, Oxidizer - oxidizer );
		UpdateMass();
	}

	private void UpdateMass()
	{
		if ( _dryMass > 0 && GetComponent<Rigidbody>() is { } body )
			body.MassOverride = _dryMass + KilogramsPerUnit * (Math.Max( 0, LiquidFuel ) + Math.Max( 0, Oxidizer ));
	}
}

[Title( "KSP Rocket Engine" ), Category( "KSP" )]
public sealed class KspRocketEngine : Component
{
	private const float StandardGravity = 9.80665f;
	private readonly Queue<Rigidbody> _pending = new();
	private readonly HashSet<Rigidbody> _visited = [];
	private readonly List<KspFuelTank> _tanks = [];

	[Property, Range( 0, 1 ), Sync] public float Throttle { get; set; }
	[Property, ReadOnly] public Transform Nozzle { get; set; }
	[Property, ReadOnly] public float ThrustKilonewtons { get; set; }
	[Property, ReadOnly] public float VacuumSpecificImpulse { get; set; }
	[Property, ReadOnly] public float LiquidFuelRatio { get; set; }
	[Property, ReadOnly] public float OxidizerRatio { get; set; }
	public float AppliedThrustKilonewtons { get; private set; }

	protected override void OnFixedUpdate()
	{
		AppliedThrustKilonewtons = 0;
		if ( IsProxy || Throttle <= 0 || GetComponent<Rigidbody>() is not { MotionEnabled: true } body ) return;
		if ( !body.PhysicsBody.IsValid() || ThrustKilonewtons <= 0 || VacuumSpecificImpulse <= 0 ||
			LiquidFuelRatio <= 0 || OxidizerRatio <= 0 ) return;

		float requestedThrust = ThrustKilonewtons * Math.Clamp( Throttle, 0, 1 );
		float units = requestedThrust * 1000 * Time.Delta /
			(VacuumSpecificImpulse * StandardGravity * KspFuelTank.KilogramsPerUnit);
		float requestedFuel = units * LiquidFuelRatio / (LiquidFuelRatio + OxidizerRatio);
		float requestedOxidizer = units - requestedFuel;
		if ( !(requestedFuel > 0 && requestedOxidizer > 0) ) return;

		FindWeldedTanks( body );
		float availableFuel = 0, availableOxidizer = 0;
		foreach ( var tank in _tanks )
		{
			availableFuel += Math.Max( tank.LiquidFuel, 0 );
			availableOxidizer += Math.Max( tank.Oxidizer, 0 );
		}

		float delivered = Math.Min( 1, Math.Min( availableFuel / requestedFuel, availableOxidizer / requestedOxidizer ) );
		if ( !(delivered > 0) ) return;
		float fuel = requestedFuel * delivered;
		float oxidizer = requestedOxidizer * delivered;
		foreach ( var tank in _tanks )
		{
			float drawFuel = Math.Min( fuel, Math.Max( tank.LiquidFuel, 0 ) );
			float drawOxidizer = Math.Min( oxidizer, Math.Max( tank.Oxidizer, 0 ) );
			tank.Draw( drawFuel, drawOxidizer );
			fuel -= drawFuel;
			oxidizer -= drawOxidizer;
		}
		AppliedThrustKilonewtons = requestedThrust * delivered;
		Transform nozzle = WorldTransform.ToWorld( Nozzle );
		body.ApplyForceAt( nozzle.Position, -nozzle.Rotation.Forward *
			(AppliedThrustKilonewtons * 1000 * UnitySpace.MetresToInches) );
	}

	protected override void OnDisabled() => AppliedThrustKilonewtons = 0;

	private void FindWeldedTanks( Rigidbody engine )
	{
		_pending.Clear();
		_visited.Clear();
		_tanks.Clear();
		_visited.Add( engine );
		_pending.Enqueue( engine );
		while ( _pending.TryDequeue( out var body ) )
		{
			if ( body.GetComponent<KspFuelTank>() is { Active: true, IsProxy: false } tank )
				_tanks.Add( tank );

			foreach ( var joint in body.Joints )
			{
				if ( joint is not FixedJoint { Active: true, IsBroken: false } weld ) continue;
				var neighbour = weld.Object1 == body.GameObject ? weld.Object2 : weld.Object1;
				if ( neighbour?.GetComponent<Rigidbody>() is { Active: true } next && _visited.Add( next ) )
					_pending.Enqueue( next );
			}
		}
	}
}
