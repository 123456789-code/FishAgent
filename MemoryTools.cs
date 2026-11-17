using System.Text;
using System.Text.Json;

namespace FishAgent;

// 通过 MCP 向模型提供记忆、人格及相关工具。
internal static class MemoryTools {
	// 生成带说明的字符串参数定义。
	private static object Text(string description) => new { type = "string", description };
	// 构造工具的对象参数定义并标记必填字段。
	private static object Schema(Dictionary<string,object> properties, params string[] required) =>
		new { type = "object", properties, required, additionalProperties = false };
	private static readonly object NUMBER = new { type = "integer", minimum = 0 };
	// 根据功能配置列出可用工具及其参数。
	private static IEnumerable<object> Tools(string image) {
		var change = Schema(new() {
			["id"] = Text("Stable ASCII ID"), ["expected"] = NUMBER, ["action"] = Text("write, block or purge"),
			["tier"] = Text("working, long or permanent"), ["kind"] = Text("owner, observed, reported, feeling, inferred or self"),
			["subject"] = Text("Who or what"), ["body"] = Text("Single claim or experience"), ["from"] = Text("ISO timestamp"),
			["until"] = Text("Optional expiry"), ["derived_from"] = new { type = "array", items = Text("Parent memory ID") }
		}, "id","expected","action");
		var tools = new object[] {
			new { name = "memory_search", description = "按主题检索当前或指定时间有效的记忆，提供记录 ID 供展开。", inputSchema = Schema(new(){["query"]=Text("Topic"),["limit"]=NUMBER,["as_of"]=Text("ISO timestamp for a historical question")},"query") },
			new { name = "memory_open", description = "读取当前版本或分页回看历史，persona 表示人格。历史结果仅用于回顾。", inputSchema = Schema(new(){["id"]=Text("Record ID"),["history"]=new{type="boolean"},["before"]=NUMBER},"id") },
			new { name = "memory_commit", description = "由你主动提交一批记忆。新建 expected=0，修订带当前版本。永久无自动到期。推测须标明。保留来源关系。block 停止使用，purge 清除本库内容，两者会刷新会话。", inputSchema = Schema(new(){["op"]=Text("Unique operation ID for this event"),["changes"]=new{type="array",items=change,minItems=1,maxItems=8}},"op","changes") },
			new { name = "persona_patch", description = "修改已由本人初始化的人格，find 唯一匹配段落，body 为替换文字，附变化理由。", inputSchema = Schema(new(){["op"]=Text("Operation ID"),["expected"]=NUMBER,["find"]=Text("Exact original passage"),["body"]=Text("Replacement"),["reason"]=Text("Trigger and reason"),["derived_from"]=new { type="array",items=Text("Related memory ID") }},"op","expected","find","body","reason") }
		};
		if (Environment.GetEnvironmentVariable("FISH_CHAT_FLOW") == "1" || Environment.GetEnvironmentVariable("FISH_INITIATIVE") == "1") {
			tools = tools.Append(new {name="thought_write", description="给当前会话留便签或兴趣问题。note 48小时，idea1～idea3 各30天。用空字符串清除。", inputSchema=Schema(new(){["slot"]=Text("note, idea1, idea2, idea3"),["body"]=Text("最多300字；下一步或要验证的具体问题"),["follow_up"]=new{type="boolean",description="主人私聊中有独立的新想法时，约15秒后再看是否接一句。"}},"slot","body")}).ToArray();
			tools = tools.Append(new {name="quiet_until", description="仅在主人私聊明确表示忙碌、睡觉或恢复时设置自主分享静音截止时间。约定提醒照常。",inputSchema=Schema(new(){["at"]=Text("带时区时间，或 clear")},"at")}).ToArray();
		}
		return !File.Exists(image) ? tools : tools.Append(new {
			name="persona_reference_image",description="按需查看用户提供的角色设定图鉴原图，用于外观及美术参考。人格文字以当前正文为准。",inputSchema=Schema(new())
		});
	}
	// 通过标准输入输出接收 MCP 请求并调用相应工具。
	internal static async Task<int> ServeAsync(string state) {
		Console.InputEncoding = Encoding.UTF8;
		Console.OutputEncoding = new UTF8Encoding(false);
		using var store = new MemoryStore(state);
		var image = Path.Combine(state,"memory-service","persona-reference.png");
		while (await Console.In.ReadLineAsync() is { } line) {
			using var doc = JsonDocument.Parse(line);
			var msg = doc.RootElement;
			if (!msg.TryGetProperty("id",out var id)) continue;
			object result;
			try {
				switch (msg.GetProperty("method").GetString()) {
				case "initialize":
					var version = msg.GetProperty("params").GetProperty("protocolVersion").GetString();
					result = new { protocolVersion = version is "2025-06-18" or "2025-11-25" or "2025-03-26" ? version : "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "fish-memory", version = "1.0" } };
					break;
				case "ping": result = new { }; break;
				case "tools/list": result = new { tools = Tools(image) }; break;
				case "tools/call":
					var parameters = msg.GetProperty("params");
					var args = parameters.GetProperty("arguments");
					if (parameters.GetProperty("name").GetString()=="persona_reference_image") {
						if (!File.Exists(image)) throw new FileNotFoundException("未导入角色图鉴。");
						var data = await File.ReadAllBytesAsync(image);
						result = new {content=new[]{new{type="image",mimeType="image/png",data=Convert.ToBase64String(data)}}};
						break;
					}
					string text;
					var is_error = false;
					try {
						var source = JsonSerializer.Deserialize<string>(File.ReadAllText(store.EventFile)) ?? throw new InvalidOperationException("No active event");
						switch (parameters.GetProperty("name").GetString()) {
						case "thought_write":
						case "quiet_until":
							if (Environment.GetEnvironmentVariable("FISH_CHAT_FLOW") != "1" && Environment.GetEnvironmentVariable("FISH_INITIATIVE") != "1") throw new InvalidOperationException("Plugin disabled");
							var route = JsonSerializer.Deserialize<string[]>(source)!;
							var owner = Environment.GetEnvironmentVariable("FISH_OWNER_ID")!;
							bool ownerChat = route[0]=="local-chat" && route[1]=="owner" || route[0]=="napcat" && route[1]==$"private:{owner}";
							var place = Initiative.Scope(new Address(route[0], route[1]), owner);
							if (File.Exists(Path.Combine(state,"exploring.json"))) place = $"private:{owner}";
							using (var cards = new ActivityStore(state)) {
								if (parameters.GetProperty("name").GetString()=="quiet_until") {
									if (!ownerChat) throw new InvalidOperationException("Owner conversation required");
									var deadline=args.GetProperty("at").GetString();
									long seconds=deadline=="clear"?0:DateTimeOffset.Parse(deadline!).ToUnixTimeSeconds();
									cards.Set("quiet-until",seconds);
									text="已保存";
								} else {
									bool follow = args.TryGetProperty("follow_up",out var flag) && flag.GetBoolean();
									if (follow && (Environment.GetEnvironmentVariable("FISH_INITIATIVE")!="1" || !ownerChat)) throw new InvalidOperationException("接话只能由正在进行的主人私聊发起");
									text=JsonSerializer.Serialize(cards.Write(place,args.GetProperty("slot").GetString()!,args.GetProperty("body").GetString()!));
									if (follow) cards.ScheduleContinuation(route[2]);
								}
							}
							break;
						case "memory_search":
							text = store.Search(MemoryStore.Field(args,"query",2048), Math.Clamp(args.TryGetProperty("limit",out var limit) ? limit.GetInt32() : 3,1,8), 2000, args.TryGetProperty("as_of",out var at) ? at.GetDateTimeOffset().ToUnixTimeSeconds() : null);
							break;
						case "memory_open":
							text = JsonSerializer.Serialize(store.Open(MemoryStore.Field(args,"id",72),args.TryGetProperty("history",out var history) && history.GetBoolean(),args.TryGetProperty("before",out var before) ? before.GetInt32() : int.MaxValue), MemoryStore.JSON);
							break;
						case "memory_commit":
							text = store.Commit(source,MemoryStore.Field(args,"op",100),args.GetProperty("changes"));
							break;
						case "persona_patch":
							var change = args.EnumerateObject().ToDictionary(prop => prop.Name, prop => (object)prop.Value);
							change["id"] = "persona"; change["action"] = "patch";
							text = store.Commit(source,MemoryStore.Field(args,"op",100),JsonSerializer.SerializeToElement(new[]{change}),persona_only:true);
							break;
						default: throw new ArgumentException("Unknown tool");
						}
					} catch (Exception error) {
						is_error = true; text = error.Message;
					}
					result = new { isError = is_error, content = new[]{new { type = "text", text }} };
					break;
				default:
					await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new {jsonrpc="2.0",id,error=new {code=-32601,message="Unsupported method"}}));
					continue;
				}
				await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc="2.0",id,result }));
			} catch (Exception error) {
				await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc="2.0",id,error=new {code=-32602,message=error.Message} }));
			}
		}
		return 0;
	}
}
