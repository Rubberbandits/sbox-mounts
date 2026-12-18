using Sandbox;
using Sandbox.Mounting;
using System.Threading.Tasks;

namespace UnrealEngine5.Base;

public abstract class GameMount : BaseGameMount
{
	protected abstract string PakDirectory { get; }
	protected BaseFileSystem GameFiles { get; private set; }

	protected override void Initialize( InitializeContext context )
	{
		GameFiles = SteamAppId is long appId ? context.GetFileSystem( appId ) : null;
		IsInstalled = GameFiles?.DirectoryExists( PakDirectory ) == true;
	}

	protected override Task Mount( MountContext context )
	{
		RegisterAssets( new AssetRegistry( context ) );
		IsMounted = true;
		return Task.CompletedTask;
	}

	// Game-specific package discovery plugs in here. Index paths only, then open data on demand.
	private protected virtual void RegisterAssets( AssetRegistry assets ) { }
}
