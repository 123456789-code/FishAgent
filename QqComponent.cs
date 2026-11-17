using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace FishAgent;

// 通过命名管道向 MCP 客户端提供已登录账号的 QQ 工具。
internal sealed class QqComponent(NapCat channel, string state, string domain, bool diagnostic=false) : IInput {
	internal string Owner { get; set; } = "";
	internal ConversationWork? Work {get;set;}
	internal RuntimeStatus? Status { get; set; }
	internal Initiative? Activities { get; set; }
	internal QqOutbox Outbox { get; } = new(channel,state);
	internal PluginSettings Plugins { get; set; } = new();
	internal int VerifiedReads { get; private set; }
	internal string[] AttachmentRoots { get; set; } = [];
	private readonly string PipeName = $"fish-qq-{Guid.NewGuid():N}";
	internal SchedulerPlugin Scheduler { get; } = new(state);
	private readonly Dictionary<string,JsonElement> Catalog = JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"qq-actions.json")))!;
	public string Name => "qq-tools";

	// 构造 QQ MCP 子进程的启动参数。
	public object Mount() {
		var exe = Environment.ProcessPath!;
		var args = new List<string>();
		if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet",StringComparison.OrdinalIgnoreCase)) args.Add(Assembly.GetExecutingAssembly().Location);
		args.AddRange(["qq-mcp",PipeName,(Scheduler.Enabled!=null || Plugins.Scheduler).ToString(),Plugins.QqMedia.ToString()]);
		return new {name="fish-qq",command=exe,args,env=Array.Empty<object>()};
	}

	// 启动 QQ 工具请求的管道监听。
	public Task ListenAsync(Func<Observation,Task> accept,CancellationToken stop) => ServePipeAsync(stop);

	// 接收本机管道请求并返回工具执行结果。
	private async Task ServePipeAsync(CancellationToken stop) {
		while (!stop.IsCancellationRequested) {
			using var pipe = new NamedPipeServerStream(PipeName,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
			await pipe.WaitForConnectionAsync(stop);
			using var reader = new StreamReader(pipe,Encoding.UTF8,leaveOpen:true);
			using var writer = new StreamWriter(pipe,new UTF8Encoding(false),leaveOpen:true){AutoFlush=true};
			try {
				var packet = JsonSerializer.Deserialize<JsonElement>(await reader.ReadLineAsync(stop) ?? throw new IOException("Disconnected"));
				object value;
				using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
				deadline.CancelAfter(TimeSpan.FromSeconds(90));
				try { value = new {ok=true,data=await HandleAsync(packet.GetProperty("name").GetString()!,packet.GetProperty("arguments"),deadline.Token)}; }
				catch (Exception error) when (!stop.IsCancellationRequested) { value = new {ok=false,error=error.Message}; }
				await writer.WriteLineAsync(JsonSerializer.Serialize(value).AsMemory(),stop);
			} catch (IOException) when (!stop.IsCancellationRequested) { }
			catch (JsonException) { }
		}
	}

	// 按工具名分派 QQ 查询、发送、附件及定时操作。
	internal async Task<object> HandleAsync(string name, JsonElement args,CancellationToken stop) {
		if(name=="turn_status")return Work?.Budget()??throw new InvalidOperationException("当前没有进行中的工作");
		if(name is "send_message" or "event" or "checkpoint" or "finish" or "note")return await (Work??throw new InvalidOperationException("当前模式未启用工作工具")).CallAsync(name,args,stop);
		if (name is "runtime_status" or "runtime_reconnect_qq") {
			if(Status==null) throw new InvalidOperationException("运行状态服务尚未就绪");
			var level=TurnIdentity().Level;
			if(level<0 || level>(name=="runtime_status"?3:1)) throw new UnauthorizedAccessException("当前消息权限不足");
			if(name=="runtime_status") return await Status.SnapshotAsync(stop);
			if(Status.ReconnectQq==null) throw new InvalidOperationException("QQ 通道未启用");
			Status.ReconnectQq(); return new {requested=true};
		}
		if (name=="qq_help") {
			var query = args.TryGetProperty("query",out var q) ? q.GetString() ?? "" : "";
			if (Catalog.TryGetValue(query,out var details)) return details;
			return Catalog.Where(pair=>pair.Key.Contains(query,StringComparison.OrdinalIgnoreCase) || pair.Value.GetProperty("description").ToString().Contains(query)).Select(pair=>new { action=pair.Key,description=pair.Value.GetProperty("description") }).ToArray();
		}
		if(name=="qq_wake" && !(Scheduler.Enabled?.Invoke()??Plugins.Scheduler) || (name is "qq_save_media" or "qq_save_file") && !Plugins.QqMedia) throw new InvalidOperationException("Plugin disabled.");
		if(name=="qq_save_media") {
			if(diagnostic) throw new InvalidOperationException("Read-only diagnostic");
			var payload=await ReadEventAsync(args,stop);
			return await QqMediaPlugin.SaveAsync(payload,args.GetProperty("index").GetInt32(),args.GetProperty("destination").GetString()!,domain,AttachmentRoots,channel.InvokeAsync,stop);
		}
		if(name=="qq_save_file") {
			if(diagnostic) throw new InvalidOperationException("Read-only diagnostic");
			var id=args.GetProperty("file_id").GetString() ?? "";
			if(!System.Text.RegularExpressions.Regex.IsMatch(id,@"\A[A-Za-z0-9_-]{10,4096}\z")) throw new ArgumentException("Supply the QQ file_id.");
			var message=JsonSerializer.SerializeToElement(new{message=new[]{new{type="file",data=new{file_id=id}}}});
			return await QqMediaPlugin.SaveAsync(message,0,args.GetProperty("destination").GetString()!,domain,AttachmentRoots,channel.InvokeAsync,stop);
		}
		if (name=="qq_event") return await ReadEventAsync(args,stop);
		// 根据会话和事件编号从活动或归档日志读取原始载荷。
		async Task<JsonElement> ReadEventAsync(JsonElement args,CancellationToken stop) {
			var conversation=args.GetProperty("conversation").GetString()!;
			var id=args.GetProperty("id").GetString()!;
			var key = Entry.KeyFor(new Address("napcat", conversation), id);
			var file=Path.Combine(state,"journal",$"{key}.json");
			if(!File.Exists(file)) file=Path.Combine(state,"journal","completed",$"{key}.json");
			var entry=JsonSerializer.Deserialize<Entry>(await File.ReadAllTextAsync(file,stop))!;
			return entry.Event.Payload;
		}
		var free_time = File.Exists(Path.Combine(state,"exploring.json"));
		if (free_time && name is "qq_wake" or "qq_call") throw new InvalidOperationException("自由活动使用 send_message，或通过 qq_send_text 主动联系主人。");
		if(name=="qq_wake" && args.TryGetProperty("purpose",out var purpose) && purpose.GetString()=="personal") {
			if(!Plugins.Initiative) throw new InvalidOperationException("自主探索未启用。");
			var route = ActiveRoute();
			if(route is not ["local-chat","owner",_] && (route is not ["napcat", var conversation, _] || conversation!=$"private:{Owner}")) throw new InvalidOperationException("个人活动从主人私聊安排");
		}
		if(name=="qq_wake") {
			if (diagnostic) throw new InvalidOperationException("Read-only diagnostic");
			var route = ActiveRoute();
			var target = route is ["napcat",var origin,_] && origin!="event:0" ? new Address("napcat",origin) :
				route is ["local-chat",var chat,_] ? new Address("local-chat",chat) : new Address("local-chat","owner");
			var current=TurnIdentity();
			return await Scheduler.ScheduleAsync(args,stop,target.Module=="napcat"?target.Conversation:null,target,current.Level,current.Name);
		}
		if (name=="qq_send_text") {
			var target = args.GetProperty("target").GetString() ?? "";
			var text = args.GetProperty("text").GetString();
			var route = target.Split(':',2);
			if (route.Length!=2 || route[0] is not ("private" or "group") || !long.TryParse(route[1],out var peer) || peer<=0 || string.IsNullOrWhiteSpace(text))
				throw new ArgumentException("指定 private:QQ号 或 group:群号 和非空 text。");
			if (diagnostic) throw new InvalidOperationException("Read-only diagnostic");
			if(Work?.Active is {} turn && turn.Item.ReplyTo==new Address("napcat",target))
				return await Work.CallAsync("send_message",JsonSerializer.SerializeToElement(new{text}),stop);
			if (free_time && (route[0]!="private" || peer.ToString()!=Owner || Activities?.ReserveShare(DateTimeOffset.Now)!=true))
				throw new InvalidOperationException("本次主动分享不在主人的接收时段或已达限额。");
			if(Work?.Active is {} active)return await Outbox.TextAsync(active.Key,new("napcat",target),text,false,stop);
			var envelope = new Dictionary<string,object> {
				[route[0]=="private"?"user_id":"group_id"]=peer, ["message"]=new[]{new{type="text",data=new{text}}}
			};
			return await Outbox.SubmitAsync("send_"+route[0]+"_msg",JsonSerializer.SerializeToElement(envelope),stop);
		}
		if (name!="qq_call") throw new ArgumentException("Unknown tool");
		var action = args.GetProperty("action").GetString() ?? "";
		if (diagnostic && action!="get_login_info") throw new InvalidOperationException("Read-only QQ diagnostic.");
		if (!Catalog.ContainsKey(action)) throw new ArgumentException("Unknown QQ action. Use qq_help.");
		var parameters = args.GetProperty("parameters");
		if (parameters.ValueKind!=JsonValueKind.Object) throw new ArgumentException("parameters must be an object");
		if ((Plugins.ChatFlow || Work!=null) && action is "send_msg" or "send_private_msg" or "send_group_msg") {
			var route = ActiveRoute();
			var target = parameters.TryGetProperty("group_id",out var group) ? "group:"+group : parameters.TryGetProperty("user_id",out var user) ? "private:"+user : "";
			if(Work?.Active!=null && parameters.TryGetProperty("message",out var body) && body.ValueKind==JsonValueKind.Array && body.GetArrayLength()==1 && body[0].TryGetProperty("type",out var kind) && kind.GetString()=="text")
				return await HandleAsync("qq_send_text",JsonSerializer.SerializeToElement(new {target,text=body[0].GetProperty("data").GetProperty("text").GetString()}),stop);
			if (Work==null && route is ["napcat",var conversation,_] && conversation==target) throw new InvalidOperationException("当前会话请调用 send_message，以获得去重投递回执。");
		}
		ValidateMedia(parameters,domain);
		if (action is "send_msg" or "send_private_msg" or "send_group_msg" or "send_forward_msg" or "send_group_forward_msg" or "send_private_forward_msg")
			return await Outbox.SubmitAsync(action, parameters, stop);
		var response = await channel.InvokeAsync(action,parameters,stop);
		if (action=="get_login_info") VerifiedReads++;
		return response;
	}

	// 读取当前模型回合绑定的事件路由。
	private AccessControl.Identity TurnIdentity() {
		var file=Path.Combine(state,"turn-access.json");
		if(!File.Exists(file))return new("unknown",5);
		using var doc=JsonDocument.Parse(File.ReadAllText(file));
		var level=doc.RootElement.GetProperty("level").GetInt32();
		return new(doc.RootElement.GetProperty("principal").GetString()??"unknown",level is >=0 and <=5?level:5);
	}

	private string[]? ActiveRoute() {
		var file = Path.Combine(state,"memory-event.json");
		if (!File.Exists(file)) return null;
		var value = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file));
		var route = value.ValueKind == JsonValueKind.String
			? JsonSerializer.Deserialize<string[]>(value.GetString()!)
			: value.Deserialize<string[]>();
		return route is [string,string,string] ? route : throw new InvalidDataException("无法读取本轮的来源和回信地址。");
	}

	// QQ's media actions can open a local path with NapCat's filesystem authority.
	// 递归检查媒体参数中的文件引用是否符合领地限制。
	private static void ValidateMedia(JsonElement value,string root,string key="") {
		if (value.ValueKind==JsonValueKind.Array) {foreach(var item in value.EnumerateArray()) ValidateMedia(item,root,key);return;}
		if (value.ValueKind==JsonValueKind.Object) {foreach(var prop in value.EnumerateObject()) ValidateMedia(prop.Value,root,prop.Name);return;}
		if (value.ValueKind!=JsonValueKind.String) return;
		var text=value.GetString()!;
		if (text.Contains("[CQ:",StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Use structured OneBot segments for rich messages.");
		if (key is "text" or "message" or "content" or "comment" or "remark") return;
		if (Uri.TryCreate(text,UriKind.Absolute,out var uri) && uri.IsFile) text=uri.LocalPath;
		if (!Path.IsPathFullyQualified(text)) {
			if ((key is "file" or "path" or "image" or "folder") && (text.Contains("..") || (!text.Contains("://") && (text.Contains('/') || text.Contains('\\'))))) throw new ArgumentException("Use a Fish absolute path, QQ resource ID or URL.");
			return;
		}
		var path=Path.GetFullPath(text);
		var relative=Path.GetRelativePath(root,path);
		if (Path.IsPathRooted(relative) || relative==".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}")) throw new ArgumentException("Local attachments belong in the Fish territory.");
		for (var current=path;current!=null;current=Path.GetDirectoryName(current)) {
			if ((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0) throw new ArgumentException("Linked local attachment refused.");
			if (string.Equals(current,root,StringComparison.OrdinalIgnoreCase)) break;
		}
	}

	// 处理标准输入输出上的 MCP 请求，并转发给宿主管道。
	internal static async Task<int> McpAsync(string pipe_name,bool scheduler,bool media) {
		Console.InputEncoding=Encoding.UTF8;
		Console.OutputEncoding=new UTF8Encoding(false);
		var pages=new Dictionary<string,string>();
		// 将较长的查询结果按偏移分段返回。
		object Page(string key,string data,int offset) {
			if (offset<0 || offset>data.Length) throw new ArgumentException("Invalid offset");
			var count=Math.Min(10000,data.Length-offset);
			if (offset+count<data.Length && char.IsHighSurrogate(data[offset+count-1])) count--;
			return new {result_id=key,offset,total=data.Length,content=data.Substring(offset,count),next=offset+count<data.Length?(int?)(offset+count):null};
		}
		// 构造 QQ 工具的名称、说明和输入参数定义。
		JsonElement Tool(string name,string description,Dictionary<string,object> props,params string[] required) =>
			JsonSerializer.SerializeToElement(new {name,description,inputSchema=new{type="object",properties=props,required,additionalProperties=false}});
		var s=new {type="string"};
		var tools=new[]{
			Tool("turn_status","读取本项工作的模型调用次数和宿主步数上限。",new()),
			Tool("send_message","向当前事件的 ReplyTo 立即发送一条独立消息，收集回执后可继续工作。",new(){["text"]=s},"text"),
			Tool("checkpoint","保存本项工作进展和下一步，供插话或重启后恢复。",new(){["doing"]=s,["next"]=s,["blocked"]=s},"doing"),
			Tool("event","记录工作进度，800 毫秒内的连续进度更新合并。",new(){["text"]=s},"text"),
			Tool("note","只记入本项工作日志。",new(){["text"]=s},"text"),
			Tool("finish","自主结束本项工作：done、waiting 或 blocked。需要对外说话时先 send_message。",new(){["reason"]=s},"reason"),
			Tool("runtime_reconnect_qq","请求宿主重连 QQ 通道。限权限 0–1 的回合。",new()),
			Tool("runtime_status","读取宿主、模型最近活动、QQ 连接、队列和发件箱计数。无需 QQ 登录。",new()),
			Tool("qq_send_text","主动发送 QQ 纯文本。target 为 private:QQ号 或 group:群号。以返回的 message_id 或发件箱状态确认结果。",new(){["target"]=s,["text"]=s},"target","text"),
			Tool("qq_help","按关键词枚举 QQ 接口。传准确 action 名查看当前安装版参数。",new(){["query"]=s}),
			Tool("qq_event","按会话和事件 ID 查看本宿主收到的完整 QQ 原事件，可继续分页。",new(){["conversation"]=s,["id"]=s},"conversation","id"),
			Tool("qq_save_media","保存来自专用号一个 QQ 事件的群/私聊图片或文件到 Fish，不覆盖。用事件 Source.Conversation、Id 和完整 message 数组的下标（从 0 起；群上传通知为 0）。",new(){["conversation"]=s,["id"]=s,["index"]=new{type="integer",minimum=0},["destination"]=s},"conversation","id","index","destination"),
			Tool("qq_save_file","按 QQ file_id 获取文件并导入领地中自行选择的新文件。目标父目录须存在。",new(){["file_id"]=s,["destination"]=s},"file_id","destination"),
			Tool("qq_call","调用专用号的 QQ 接口。可查好友、群、记录、文件与动态，主动向自行选择的 user_id 或 group_id 发消息及执行管理操作。超时后先核实结果。",new(){["action"]=s,["parameters"]=new{type="object",additionalProperties=true}},"action","parameters"),
			Tool("qq_result","分页继续读取上次 QQ 操作返回的完整结果。",new(){["result_id"]=s,["offset"]=new{type="integer"}},"result_id","offset"),
			Tool("qq_wake","创建或更新一次唤醒，须传 at 和 topic。id 可用任务名，省略时自动生成并返回。同 id 更新。取消只传 id 和 cancel=true。",new(){
				["id"]=new{type="string",minLength=1,maxLength=128,description="任务名或已有回执的 id"},
				["at"]=new{type="string",description="如 10m、2h，或 ISO 8601 带时区；yyyy-MM-dd HH:mm[:ss] 按北京时间"},
				["purpose"]=new{type="string",description="主人约定提醒用 reminder；个人探索用 personal，仅自主探索已启用时使用"},["topic"]=new{type="string",maxLength=2000},["cancel"]=new{type="boolean"}})
		}.Where(t=> (t.GetProperty("name").GetString()!="qq_wake" || scheduler) && (t.GetProperty("name").GetString() is not ("qq_save_file" or "qq_save_media") || media)).ToArray();
		while (await Console.In.ReadLineAsync() is {} line) {
			using var doc=JsonDocument.Parse(line);
			var request=doc.RootElement;
			if (!request.TryGetProperty("id",out var id)) continue;
			object result;
			switch(request.GetProperty("method").GetString()) {
			case "initialize": result=new {protocolVersion=request.GetProperty("params").GetProperty("protocolVersion").GetString(),capabilities=new{tools=new{}},serverInfo=new{name="fish-qq",version="1.0"}};break;
			case "tools/list": result=new {tools};break;
			case "tools/call":
				try {
					var call=request.GetProperty("params");
					if(!tools.Any(t=>t.GetProperty("name").GetString()==call.GetProperty("name").GetString())) throw new InvalidOperationException("Unknown or disabled tool.");
					var args=call.GetProperty("arguments");
					object output;
					if (call.GetProperty("name").GetString()=="qq_result") {
						var key=args.GetProperty("result_id").GetString()!;
						output=Page(key,pages[key],args.GetProperty("offset").GetInt32());
					} else {
						using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(95));
						using var pipe=new NamedPipeClientStream(".",pipe_name,PipeDirection.InOut,PipeOptions.Asynchronous);
						await pipe.ConnectAsync(timeout.Token);
						using var writer=new StreamWriter(pipe,new UTF8Encoding(false),leaveOpen:true){AutoFlush=true};
						using var reader=new StreamReader(pipe,Encoding.UTF8,leaveOpen:true);
						await writer.WriteLineAsync(call.GetRawText().AsMemory(),timeout.Token);
						using var response=JsonDocument.Parse(await reader.ReadLineAsync(timeout.Token) ?? throw new IOException("Host disconnected"));
						var root=response.RootElement;
						if (!root.GetProperty("ok").GetBoolean()) throw new IOException(root.GetProperty("error").GetString());
						var data=root.GetProperty("data");
						var raw=JsonSerializer.Serialize(data,MemoryStore.JSON);
						if (raw.Length<=10000 || call.GetProperty("name").GetString()=="runtime_status") output=data.Clone();
						else {
							var key=Guid.NewGuid().ToString("N");
							if(pages.Count>=8) pages.Remove(pages.Keys.First());
							pages[key]=raw;output=Page(key,raw,0);
						}
					}
					result=new {content=new[]{new{type="text",text=JsonSerializer.Serialize(output,MemoryStore.JSON)}}};
				} catch(Exception error) {result=new{isError=true,content=new[]{new{type="text",text=error.Message}}};}
				break;
			case "ping":result=new{};break;
			default:await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new{jsonrpc="2.0",id,error=new{code=-32601,message="Unknown method"}}));continue;
			}
			await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new{jsonrpc="2.0",id,result}));
		}
		return 0;
	}
}
