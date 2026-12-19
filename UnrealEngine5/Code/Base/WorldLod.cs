namespace UnrealEngine5.Base;

/// <summary>Separate mount resources let distant visuals and physics load
/// without making the full-resolution render model resident.</summary>
internal enum WorldLod
{
	Near,
	Mid,
	Far,
	Proxy,
	Collision,
	Native
}
