using Sandbox;
using System;
using System.IO;
using System.Linq;
using UnrealEngine5.Archives;
using UnrealEngine5.Formats;

namespace UnrealEngine5.Stalker2;

/// <summary>Sample UE rich curves into a linear floating-point lookup texture for materials and effects.</summary>
internal static class CurveTexture
{
	internal readonly record struct Key( byte Mode, float Time, float Value, float Arrive, float Leave,
		byte WeightMode = 0, float ArriveWeight = 0, float LeaveWeight = 0 );

	internal readonly record struct Track( Key[] Keys, byte Before = 4, byte After = 4, float? Default = null )
	{
		internal float Evaluate( float time, float fallback )
		{
			if ( Keys == null || Keys.Length == 0 ) return Default ?? fallback;
			var a = Keys[0];
			var b = Keys[^1];
			if ( time >= a.Time && time <= b.Time ) return Sample( Keys, time, fallback );
			bool left = time < a.Time;
			var edge = left ? a : b;
			int mode = left ? Before : After;
			float span = b.Time - a.Time;
			if ( mode >= 4 || span <= 0 ) return edge.Value;
			if ( mode == 3 )
			{
				var next = left ? Keys[1] : Keys[^2];
				float dt = next.Time - edge.Time;
				return dt == 0 ? edge.Value : edge.Value + (time - edge.Time) * (next.Value - edge.Value) / dt;
			}
			// Cycle, cycle with offset and oscillate. Keep the terminal key
			// at exact positive multiples of the period.
			float cycles = left ? MathF.Floor( (time - a.Time) / span ) : MathF.Ceiling( (time - b.Time) / span );
			time -= cycles * span;
			if ( mode == 2 && cycles % 2 != 0 ) time = a.Time + b.Time - time;
			return Sample( Keys, time, fallback ) + (mode == 1 ? cycles * (b.Value - a.Value) : 0);
		}
	}

	static double Bezier( double a, double b, double c, double d, double t )
	{
		double u = 1 - t;
		return u * u * u * a + 3 * u * u * t * b + 3 * u * t * t * c + t * t * t * d;
	}

	// FRichCurveKey weights are lengths in (time, value) space. Time is
	// itself a cubic, so solve it before evaluating the value component.
	static float Weighted( Key a, Key b, float dt, float target )
	{
		static double Dx( float tangent, float weight ) => weight / Math.Sqrt( 1 + (double)tangent * tangent );
		double left = (a.WeightMode & 2) != 0 ? Dx( a.Leave, a.LeaveWeight ) : dt / 3.0;
		double right = (b.WeightMode & 1) != 0 ? Dx( b.Arrive, b.ArriveWeight ) : dt / 3.0;
		double x = left / dt, y = 1 - right / dt;
		// If handles cross, the last increasing branch may contain a second
		// solution. Prefer its largest root, as in Unreal's weighted evaluation.
		double low = 0, high = 1, qa = 3 * x - 3 * y + 1, qb = y - 2 * x;
		double disc = qb * qb - qa * x;
		if ( qa > 0 && disc > 0 )
		{
			double min = (-qb + Math.Sqrt( disc )) / qa;
			if ( min > 0 && min < 1 && Bezier( 0, x, y, 1, min ) <= target ) low = min;
		}
		for ( int i = 0; i < 32; i++ )
		{
			double mid = (low + high) * 0.5;
			if ( Bezier( 0, x, y, 1, mid ) < target ) low = mid;
			else high = mid;
		}
		return (float)Bezier( a.Value, a.Value + left * a.Leave, b.Value - right * b.Arrive, b.Value, (low + high) * 0.5 );
	}

	internal static float Sample( Key[] keys, float time, float fallback )
	{
		if ( keys.Length == 0 ) return fallback;
		if ( time <= keys[0].Time ) return keys[0].Value;
		if ( time >= keys[^1].Time ) return keys[^1].Value;
		int low = 0, high = keys.Length - 1;
		while ( low + 1 < high )
		{
			int mid = (low + high) / 2;
			if ( keys[mid].Time <= time ) low = mid;
			else high = mid;
		}
		var a = keys[low];
		var b = keys[high];
		float dt = b.Time - a.Time;
		if ( dt <= 0 || a.Mode == 1 ) return a.Value;
		float t = (time - a.Time) / dt;
		if ( a.Mode != 2 ) return a.Value + (b.Value - a.Value) * t;
		if ( (a.WeightMode & 2) != 0 || (b.WeightMode & 1) != 0 ) return Weighted( a, b, dt, t );
		// Cubic Hermite, using the unweighted tangent slopes.
		float u = 1 - t;
		return u * u * (1 + 2 * t) * a.Value + u * u * t * dt * a.Leave + t * t * (3 - 2 * t) * b.Value - t * t * u * dt * b.Arrive;
	}

	internal static Track ReadKeys( BinaryReader r )
	{
		var keys = Array.Empty<Key>();
		byte before = 4, after = 4;
		float? fallback = null;
		foreach ( var field in UnversionedProperties.ReadHeader( r ) )
		{
			if ( field.Index is 1 or 2 )
			{
				byte mode = field.IsZero ? (byte)0 : r.ReadByte();
				if ( mode > 5 ) throw new InvalidDataException( "Unknown rich curve extrapolation." );
				if ( field.Index == 1 ) before = mode;
				else after = mode;
				continue;
			}
			if ( field.Index == 3 )
			{
				float value = field.IsZero ? 0 : r.ReadSingle();
				if ( float.IsFinite( value ) && value != float.MaxValue ) fallback = value;
				continue;
			}
			if ( field.IsZero ) continue;
			if ( field.Index != 0 ) throw new InvalidDataException( "Unknown rich curve field." );
			int count = r.Count( 65536 );
			r.RequireBytes( count * 27L );
			keys = new Key[count];
			for ( int i = 0; i < count; i++ )
			{
				byte mode = r.ReadByte();
				r.ReadByte(); // tangent mode, slopes already baked
				byte weightMode = r.ReadByte();
				float time = r.ReadSingle(), value = r.ReadSingle(), arrive = r.ReadSingle();
				float arriveWeight = r.ReadSingle(), leave = r.ReadSingle(), leaveWeight = r.ReadSingle();
				if ( weightMode > 3 || !float.IsFinite( arriveWeight ) || !float.IsFinite( leaveWeight ) ||
					arriveWeight < 0 || leaveWeight < 0 ) throw new InvalidDataException( "Invalid curve weight." );
				if ( mode > 3 || !float.IsFinite( time ) || !float.IsFinite( value ) || !float.IsFinite( arrive ) ||
					!float.IsFinite( leave ) || i > 0 && time < keys[i - 1].Time ) throw new InvalidDataException( "Invalid rich curve key." );
				keys[i] = new( mode, time, value, arrive, leave, weightMode, arriveWeight, leaveWeight );
			}
		}
		return new( keys, before, after, fallback );
	}

	internal static Track[] ReadTracks( IoChunk chunk, out int channels )
	{
		var package = new ZenPackage( chunk.Read(), 5 );
		int index = Array.FindIndex( package.Exports, e => e.Outer == ulong.MaxValue &&
			e.Class is 0x730b96c9258c15cd or 0x77910d4ef647c41d or 0x65ef90b021053f97 );
		if ( index < 0 ) throw new InvalidDataException( "No curve export." );
		channels = package.Exports[index].Class switch { 0x730b96c9258c15cd => 1, 0x77910d4ef647c41d => 3, _ => 4 };
		using var r = package.OpenExport( index );
		var tracks = new Track[4];
		foreach ( var field in UnversionedProperties.ReadHeader( r ) )
		{
			if ( field.Index >= channels ) break;
			if ( !field.IsZero ) tracks[field.Index] = ReadKeys( r );
		}
		return tracks;
	}

	public static CookedTexture Read( IoChunk chunk )
	{
		var tracks = ReadTracks( chunk, out int channels );
		var active = tracks.Select( t => t.Keys ).Where( t => t is { Length: > 0 } ).ToArray();
		float start = active.Length == 0 ? 0 : active.Min( t => t[0].Time );
		float end = active.Length == 0 ? 1 : active.Max( t => t[^1].Time );
		const int width = 256;
		var pixels = new byte[width * 16];
		for ( int i = 0; i < width; i++ )
			for ( int c = 0; c < 4; c++ )
			{
				float t = start + (end - start) * i / (width - 1);
				float value = tracks[channels == 1 && c < 3 ? 0 : c].Evaluate( t, c == 3 ? 1 : 0 );
				BitConverter.TryWriteBytes( pixels.AsSpan( (i * 4 + c) * 4 ), value );
			}
		return new( width, 1, 1, ImageFormat.RGBA32323232F, pixels );
	}
}

