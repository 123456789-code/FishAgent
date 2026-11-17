using System.Text.Json;

namespace FishAgent;

// 用模块名和会话标识定位消息来源或目的地。
public sealed record Address(string Module, string Conversation);
// 保存输入事件的编号、路由、时间和原始载荷。
public sealed record Observation(string Id, Address Source, Address ReplyTo, DateTimeOffset Time, JsonElement Payload) {
	// 身份由接入通道填写；缺少身份的旧记录和新事件均使用最低权限。
	public int Permission { get; init; } = 5;
	public string Principal { get; init; } = "unknown";
	public string? BoundAccount { get; init; }
	public string? GroupAccount {get;init;}
	public int? GroupLevel {get;init;}
	public int? PersonalLevel {get;init;}
	internal string QuotaPrincipal => GroupAccount!=null ? "web:"+GroupAccount : BoundAccount!=null ? "web:"+BoundAccount : Principal;
	internal string? FallbackPrincipal => GroupAccount!=null && BoundAccount!=null && GroupAccount!=BoundAccount ? "web:"+BoundAccount : null;
	// 只根据宿主已识别的账号和路由生成来源标签，内容和显示名不参与判断。
	internal object SenderMetadata(string owner,string? workId=null) {
		var trust=Principal switch {
			"console" when Source.Module=="local-chat"=>"console",
			"mio"=>"agent",
			_ when Principal.StartsWith("web:",StringComparison.Ordinal)=>"web",
			_ when GroupAccount==null && !string.IsNullOrEmpty(owner) && Principal=="qq:"+owner=>"qq",
			_=>"third"
		};
		return new { workId, trust, channel=Source.Module, principal=Principal, quotaPrincipal=QuotaPrincipal, quotaLevel=GroupLevel??Permission, fallbackPrincipal=FallbackPrincipal, fallbackLevel=PersonalLevel, groupQuota=GroupAccount!=null, level=Principal=="unknown" || Permission is <0 or >5 ? 5:Permission, agentLevel=1 };
	}
}
// 保存一个回合的回复，允许静默结束。
public sealed record Decision(string? Reply) {
	// 宿主生成的回复始终代表澪自己的身份。
	public int Permission => 1;
}
// 表示输出通道离线，运行时可保留消息等待重试。
public sealed class OutputOfflineException(string message) : IOException(message);
// 定义向宿主提交事件的输入通道。
public interface IInput {
	string Name { get; }
	// 监听输入并把接收到的事件交给宿主。
	Task ListenAsync(Func<Observation, Task> accept, CancellationToken stop);
}
// 定义可按会话地址发送文本的输出通道。
public interface IOutput {
	string Name { get; }
	// 将文本投递到指定会话。
	Task SendAsync(Address address, string text, CancellationToken stop);
}
// 定义根据事件和上下文生成决定的代理。
public interface IAgent {
	// 处理一次事件并返回回复决定。
	Task<Decision> DecideAsync(Observation observation, string? context, CancellationToken stop);
}
// 向扩展提供宿主路径及账号标识。
public sealed record ComponentContext(string StateDirectory,string TerritoryRoot,string OwnerId,string BotId);
// 定义外部组件的注册入口。
public interface IFishComponent {
	// 将扩展提供的能力加入宿主注册表。
	void Register(Registry registry,ComponentContext context);
}
// 定义回合开始前的记忆召回和结束后的记录接口。
public interface IMemory {
	// 为当前事件查找可用的上下文。
	Task<string?> RecallAsync(Observation observation, CancellationToken stop);
	// 根据本次事件及其处理结果更新记忆。
	Task ObserveAsync(Observation observation, Decision decision, CancellationToken stop);
}
// 描述一处可挂载给模型的文件领地。
public sealed record Territory(string Name, string Root, string Node, string Server) {
	// 生成启动文件系统 MCP 服务所需的配置。
	public object Mount() => new { name = Name, command = Node, args = new[] { Server, Root }, env = Array.Empty<object>() };
}

// 按名称登记宿主可用的通道、领地和工具服务。
public sealed class Registry {
	public Dictionary<string,object> ToolServices { get; } = new();
	public Dictionary<string, IInput> Inputs { get; } = new();
	public Dictionary<string, IOutput> Outputs { get; } = new();
	public Dictionary<string, Territory> Territories { get; } = new();

	// 按模块名注册输入通道。
	public void RegisterInput(IInput module) => Inputs.Add(module.Name, module);
	// 按模块名注册输出通道。
	public void RegisterOutput(IOutput module) => Outputs.Add(module.Name, module);
	// 按名称注册文件领地。
	public void RegisterTerritory(Territory territory) => Territories.Add(territory.Name, territory);
}

