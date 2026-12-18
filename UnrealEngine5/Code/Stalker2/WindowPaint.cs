using System;

namespace UnrealEngine5.Stalker2;

/// <summary>Decode color variation from a packed instanced-mesh array.</summary>
internal static class WindowPaint
{
	const string Prefix = "/Game/_Stalker_2/architecture/windows/village/SM_vil_window_";
	const int Floats = 21, Stride = Floats * sizeof( float );

	// The 19-float layout contains only actor-pack data. The extended
	// layout prepends two primitive values, including ColorVariationID
	// at index 1. Require both the property and the native array to agree.
	internal static ReadOnlySpan<byte> Records( string mesh, ReadOnlySpan<byte> properties,
		ReadOnlySpan<byte> tail, int instances ) => mesh.StartsWith( Prefix, StringComparison.OrdinalIgnoreCase )
		? PackedRows( properties, tail, instances ) : default;

	internal static ReadOnlySpan<byte> PackedRows( ReadOnlySpan<byte> properties, ReadOnlySpan<byte> tail, int instances )
	{
		if ( properties.Length < 4 || BitConverter.ToInt32( properties ) != Floats ||
			instances < 1 || tail.Length != 12 + (long)instances * Stride ||
			BitConverter.ToInt32( tail ) != sizeof( float ) ||
			BitConverter.ToInt32( tail[4..] ) != instances * Floats ||
			BitConverter.ToInt32( tail[^4..] ) != 0 ) return default;
		return tail[8..^4];
	}

	internal static byte? Index( ReadOnlySpan<byte> records, int instance )
	{
		if ( (uint)instance >= records.Length / Stride ) return null;
		var row = records.Slice( instance * Stride, Stride );
		// The pack data ends in a homogeneous transform. Losing alignment
		// could otherwise make an arbitrary zero look like a valid color.
		if ( BitConverter.ToSingle( row[16..] ) != 0 || BitConverter.ToSingle( row[^4..] ) != 1 ) return null;
		float id = BitConverter.ToSingle( row[4..] );
		return id is >= 0 and <= 7 && id == (byte)id ? (byte)id : null;
	}
}

internal static class PipePaint
{
	internal const string Root = "/Game/_Stalker_2/props/modular/pipes/";
	const string Three = Root + "Pipes_3/SM_mod_pipe_3_";
	const string Five = Root + "Pipes_5/SM_mod_pipe_5_";
	const string Gauge = Root + "Measuring_Instruments/SM_mod_pipe_pressure_gauge_";
	internal const string Material = Root + "Materials/MI_mod_pipe_small_paintrust";

	// These three families all use the traced permutation in slot zero.
	// Restrict partial overrides to the measured dual-slot models. Never
	// read a mesh just to decide whether an actor pack carries a paint ID.
	internal static bool Applies( string mesh, bool hasOverrides, ulong[] slots, Func<string, ulong> lookup )
	{
		bool five = mesh.StartsWith( Five, StringComparison.OrdinalIgnoreCase );
		if ( !five && !mesh.StartsWith( Three, StringComparison.OrdinalIgnoreCase ) &&
			!mesh.StartsWith( Gauge, StringComparison.OrdinalIgnoreCase ) ) return false;
		if ( slots is not { Length: > 0 } ) return !hasOverrides;
		if ( lookup == null ) return false;
		ulong target = lookup( Material );
		if ( target == 0 ) return false;
		// A serialized null slot (including the common [0] array) preserves
		// the source material, just as Catalog.ApplyOverrides does.
		if ( slots[0] == 0 || slots[0] == target ) return true;
		if ( !five || mesh[Five.Length..] is not ("025m" or "050m" or "050m_2" or "075m" or "1m" or "2m" or
			"3m" or "3m_3" or "to_10_transition" or "bend_025m_round" or "bend_01m" or "tee") ) return false;
		if ( slots.Length > 1 && slots[1] != 0 ) return slots[1] == target;
		// Only the outer slot was repainted. Slot one retains the original shader.
		return slots[0] == lookup( Root + "Materials/MI_mod_pipe_01_paint" ) ||
			slots[0] == lookup( Root + "Materials/MI_mod_pipe_01_paintrust" ) ||
			slots[0] == lookup( "/Game/_Stalker_2/architecture/Pripyat/House/generic/Geometries/metal/Materials/MI_mod_pipe_01_int_color" );
	}
}
