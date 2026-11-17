namespace FishAgent;

// 保存宿主启动、通道、插件及本地路径配置。
public sealed class Settings {
	public int WebPort { get; init; } = 18765;
	public string? WebPublicHost { get; init; }
	public string? NapCatConfig { get; init; }
	public PluginSettings Plugins { get; init; } = new();
	public required string DshExecutable { get; init; }
	public required string[] DshArguments { get; init; }
	public required string FilesystemNode { get; init; }
	public required string FilesystemServer { get; init; }
	public required string TerritoryRoot { get; init; }
	public required string StateDirectory { get; init; }
	public required Uri NapCatEndpoint { get; init; }
	public required string OwnerId { get; init; }
	public required string BotId { get; init; }
	public bool ElectronLauncher { get; init; }
	public string[] ImageCacheRoots { get; init; } = [];
	public string[] ComponentAssemblies { get; init; } = [];
	public ExternalMcp[] McpServers { get; init; } = [];
	public string[] QqAttachmentRoots { get; init; } = [];
}

// 描述外部 MCP 服务的名称、启动命令和参数。
public sealed record ExternalMcp(string Name, string Command, string[] Args);
