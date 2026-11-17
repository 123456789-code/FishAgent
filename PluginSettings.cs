using System.Text.Json.Serialization;

namespace FishAgent;

// 保存宿主启动时从领地外配置中读取的插件开关和活动时段。
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PluginSettings {
	public bool Qq { get; init; } = true;
	public bool ChatFlow { get; init; }
	public bool Initiative { get; init; }
	public int StartHour { get; init; } = 10;
	public int EndHour { get; init; } = 22;
	public bool Documents { get; init; }
	public bool Python { get; init; }
	public bool Web { get; init; } = true;
	public bool Scheduler { get; init; } = true;
	public bool QqMedia { get; init; } = true;
	public string? Interpreter { get; init; }

	// 生成供主人查看的插件开关和活动时段说明。
	internal string OwnerStatus(bool territory) => string.Join("\n", new[]{
		"FishAgent 插件配置（重启时加载）",
		$"自然对话：{State(ChatFlow)}；自主探索：{State(Initiative)} {StartHour}:00–{EndHour}:00",
		$"文档解析：{State(Documents && territory)}  document_read",
		$"Python：{State(Python && territory)}  python_run",
		$"网页：{State(Web)}  web_fetch；搜索取决于模型服务",
		$"定时唤醒：{State(Scheduler)}  qq_wake",
		$"QQ 附件保存：{State(QqMedia)}  qq_save_media"
	});
	// 将布尔开关转换成中文显示文字。
	private static string State(bool enabled) => enabled ? "开" : "关";

	// 生成宿主启动日志中的插件配置摘要。
	internal string Describe() => $"ChatFlow={ChatFlow}, Initiative={Initiative}, Documents={Documents}, Python={Python}, Web={Web}, Scheduler={Scheduler}, QqMedia={QqMedia}";
}
