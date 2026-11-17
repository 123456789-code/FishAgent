using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FishAgent;

// 保留 ACP 错误码和详情，供宿主判断会话故障。
internal sealed class AcpFailure(string method, int code, string detail) : IOException($"ACP {method} ({code})") {
	internal string Method { get; } = method;
	internal int Code { get; } = code;
	internal string Detail { get; } = detail;
	internal bool SessionBusy => Method == "session/resume" && Detail.Contains("already owned by an active write handle", StringComparison.OrdinalIgnoreCase);
	internal string UserMessage => SessionBusy ? "澪的 DSH 会话被另一个写入者占用，本轮尚未送到模型。" : Message;
}

// 通过 ACP 管理 DSH 子进程、持久会话和模型回合。
public sealed class AcpAgent : IAgent, IDisposable {
	private readonly ProcessStartInfo Launch;
	private readonly string SessionFile;
	private readonly Territory Domain;
	private readonly Registry Modules;
	private Process? Host;
	private readonly SemaphoreSlim Kernel = new(1,1);
	internal bool KernelReady {
		get { try { return Host is {HasExited:false}; } catch(InvalidOperationException) {return false;} }
	}
	// 内核空闲时重启 DSH 并重新打开会话。
	internal async Task<bool> RestartAsync(CancellationToken stop) {
		if (!await Kernel.WaitAsync(0,stop)) return false;
		using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
		timeout.CancelAfter(TimeSpan.FromSeconds(90));
		try {
			Report?.Invoke("重启 DSH 会话");
			Dispose();
			await OpenAsync(timeout.Token);
			Report?.Invoke("空闲");
			return true;
		} catch {
			Report?.Invoke("DSH 重启失败");
			throw;
		} finally {Kernel.Release();}
	}
	private int RequestId;
	internal Action<string>? Report { get; set; }
	private string? Session;
	public NapCatImages? Media { get; set; }
	private MemoryStore? Memory;
	private string? LastRecall;
	private int RecallRepeats;
	internal PluginSettings Plugins { get; set; } = new();
	internal ConversationWork? Work {get;set;}
	internal string OwnerId { get; set; } = "";
	internal OwnerApproval? Approvals { get; set; }
	private Address? LastAddress;
	// 挂载当前宿主的记忆库。
	internal void EnableMemory(MemoryStore memory) => Memory = memory;

	// 保存启动参数、组件注册表和会话文件位置。
	public AcpAgent(ProcessStartInfo launch, Registry modules, Territory domain, string state_dir) {
		Launch = launch;
		Modules = modules;
		Domain = domain;
		SessionFile = Path.Combine(state_dir, "session.json");
	}

	// 启动 DSH，按工作目录和记忆重置状态恢复或新建会话。
	public async Task OpenAsync(CancellationToken stop) {
		var state = Path.GetDirectoryName(SessionFile)!;
		var rotate = Memory != null && File.Exists(Memory.ResetFile);
		if (rotate) Dispose();
		if (Host != null) return;
		try {
			Host = Process.Start(Launch) ?? throw new IOException("Could not start DSH.");
			var hello = await RequestAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { } }, null, stop);
			if (hello.GetProperty("protocolVersion").GetInt32() != 1) throw new IOException("Unsupported ACP version.");
			var mounts = Modules.Territories.Values.Where(territory => Directory.Exists(territory.Root)).Select(territory => territory.Mount()).ToList();
			mounts.AddRange(Modules.ToolServices.Values);
			var cwd = Domain.Root;
			if (Memory != null) {
				var executable = Environment.ProcessPath!;
				var arguments = new List<string>();
				if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) arguments.Add(typeof(Program).Assembly.Location);
				arguments.AddRange(["memory-mcp", state]);
				mounts.Add(new { name="fish-memory",command=executable,args=arguments,env=new[]{new{name="FISH_CHAT_FLOW",value=Plugins.ChatFlow?"1":"0"},new{name="FISH_INITIATIVE",value=Plugins.Initiative?"1":"0"},new{name="FISH_OWNER_ID",value=OwnerId}} });
				if (!Directory.Exists(cwd)) cwd = Directory.CreateDirectory(Path.Combine(state,"session-cwd")).FullName;
			}
			var binding = Path.Combine(state,"session-cwd.json");
			var previous_cwd = File.Exists(binding) ? JsonSerializer.Deserialize<string>(await File.ReadAllTextAsync(binding,stop)) : Domain.Root;
			if (File.Exists(SessionFile) && !rotate && previous_cwd == cwd) {
				Session = JsonSerializer.Deserialize<string>(await File.ReadAllTextAsync(SessionFile, stop)) ?? throw new InvalidDataException("Missing session ID.");
				await RequestAsync("session/resume", new { sessionId = Session, cwd, mcpServers = mounts }, null, stop);
			} else {
				var response = await RequestAsync("session/new", new { cwd, mcpServers = mounts }, null, stop);
				Session = response.GetProperty("sessionId").GetString() ?? throw new InvalidDataException("Missing session ID.");
				await Disk.WriteAsync(SessionFile, Session, stop);
				await Disk.WriteAsync(binding, cwd, stop);
				LastRecall = null;
				LastAddress = null;
				if (rotate) {
					ConversationWindow.Clear(state);
				if (Plugins.ChatFlow || Plugins.Initiative) { using var notes = new ActivityStore(state); notes.Clear(); }
					var legacy = Path.Combine(state,"legacy-context.json");
					if (File.Exists(legacy)) File.Move(legacy,$"{legacy}.excluded",true);
					File.Delete(Memory!.ResetFile);
				}
			}
		} catch {
			Dispose();
			throw;
		}
	}

	// 串行处理事件，避免多个回合同时写入 ACP 会话。
	public async Task<Decision> DecideAsync(Observation observation, string? context, CancellationToken stop) {
		await Kernel.WaitAsync(stop);
		try {return await DecideTurnAsync(observation,context,stop);}
		finally {Kernel.Release();}
	}

	// 组装事件、记忆和图片，执行一次模型回合并记录结果。
	private async Task<Decision> DecideTurnAsync(Observation observation, string? context, CancellationToken stop) {
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
		if(Work==null)timeout.CancelAfter(TimeSpan.FromMinutes(5));
		var started=DateTimeOffset.UtcNow;
		var work=Work?.Begin(observation);
		try {
			if(work?.Finish.Length>0)return new Decision(null);
			if(work!=null && Work!.Remaining(observation)==0){
				Work.Record(work.Key,"quota_blocked","可用额度已耗尽，这条消息未送到模型。","blocked");
				return new Decision(null);
			}
			Report?.Invoke("连接 DSH 会话");
			await OpenAsync(timeout.Token);
			await Disk.WriteAsync(Path.Combine(Path.GetDirectoryName(SessionFile)!, "turn-access.json"),
				observation.SenderMetadata(OwnerId,work?.Key), stop);
			var last_id = observation.Payload.TryGetProperty("messages",out var batch) && ChatTurns.IsChat(observation) && batch.ValueKind==JsonValueKind.Array && batch.GetArrayLength()>0
				? batch[batch.GetArrayLength()-1].GetProperty("Id").GetString() : observation.Id;
			var event_key = JsonSerializer.Serialize(new[]{observation.Source.Module,observation.Source.Conversation,last_id});
			if (Memory != null) {
				await Disk.WriteAsync(Memory.EventFile,event_key,stop);
				if (Initiative.IsBackground(observation) || observation.Source.Module=="chat-followup") await Disk.WriteAsync(Path.Combine(Path.GetDirectoryName(SessionFile)!, "exploring.json"), true, stop);
				var query = observation.Payload.TryGetProperty("message",out var segments) && segments.ValueKind == JsonValueKind.Array
					? string.Join(" ",segments.EnumerateArray().Where(x=>x.TryGetProperty("type",out var t) && t.GetString()=="text").Select(x=>x.GetProperty("data").GetProperty("text").GetString())) : "";
				if (observation.Source == new Address("napcat",$"private:{OwnerId}") && query.Trim()=="/插件") return new Decision(Plugins.OwnerStatus(Directory.Exists(Domain.Root)));
				if (observation.Source == new Address("napcat",$"private:{OwnerId}") && query.StartsWith("/人格初始化 ",StringComparison.Ordinal)) {
					var body = query["/人格初始化 ".Length..];
					if (string.IsNullOrWhiteSpace(body) || body.Length > MemoryStore.PersonaLimit) return new Decision($"人格初稿长度须为 1 至 {MemoryStore.PersonaLimit} 个字符。");
					if (Memory.Persona().Length != 0) return new Decision("已有生效的人格初稿。你可以要求 Fish 局部修改并说明理由。");
					var rev = Memory.PersonaRevision();
					Memory.Commit(event_key,"init",JsonSerializer.SerializeToElement(new[]{new {id="persona",expected=rev,action="patch",body,reason="本人初稿"}}),true,true);
					return new Decision($"人格初稿已保存，版本 {rev+1}。");
				}
				context = Memory.Search(query,3,400);
			}
			var input = JsonSerializer.Serialize(observation, MemoryStore.JSON);
			if (observation.Source.Module=="napcat" && input.Length>16000) input=JsonSerializer.Serialize(new {observation.Id,observation.Source,observation.ReplyTo,observation.Time,preview=input[..12000],notice="原始事件完整保留，可调用 qq_event，再用 qq_result 分页。"},MemoryStore.JSON);
			var state = Path.GetDirectoryName(SessionFile)!;
			if (Plugins.ChatFlow && observation.Payload.TryGetProperty("messages",out var originals)) input += "\n本批真实事件编号（按接收顺序，可用 qq_event 分别读取）：" + string.Join(", ", originals.EnumerateArray().Select(item=>item.GetProperty("Id").GetString()));
			if (LastAddress != observation.Source || ConversationWindow.Receipt(state, observation.Source) != null) input = await ConversationWindow.PrefixAsync(state,observation.Source,stop) + input;
			var answer = new StringBuilder();
			if (Plugins.ChatFlow || Plugins.Initiative) {
				using var activities = new ActivityStore(state);
				var scope = Initiative.Scope(observation.Source, OwnerId);
				if (Initiative.IsBackground(observation) || observation.Source.Module=="chat-followup") scope = $"private:{OwnerId}";
				
				var cards = activities.Read(scope);
				if (cards.Length > 0) input += "\n本场合可接续的便签和兴趣点（历史资料）：\n" + cards;
				if (Initiative.IsBackground(observation)) input += "\n本轮为自由活动。可选择工作、分享或静默结束。";
				if (observation.Source.Module == "qq-wakeup" && observation.Payload.TryGetProperty("privateScope", out var address) && address.ValueKind == JsonValueKind.String) {
					var origin = activities.Read(address.GetString()!);
					if (origin.Length > 0) input += "\n该提醒发起场合的便签（历史资料）：\n" + origin;
				}
				if (Plugins.ChatFlow && ChatTurns.IsChat(observation)) {
					input += "\n本轮是进行中的聊天。可只听，或借当前话题表达你自己的问题，不必每轮追问。主动用 thought_write 的 note 留下中断后的下一步，想继续研究的问题可放在 idea1～idea3；平常聊天无需写入。在主人私聊已冒出值得稍后接一句的想法时，可用 thought_write 的 follow_up=true。每次发言调用 send_message。";
					if (ConversationWindow.Receipt(state, observation.Source) is string sent)
						input += "\n发送回执：上一轮被新消息打断，实际已送达的文字为 " + JsonSerializer.Serialize(sent) + "。其余草稿未发送。保留已执行的工具结果，勿重复执行，结合用户的补充继续。";
				}
			}
			if(observation.Source == new Address("local-chat","owner")) input += "\n这是本人通过 Windows 本机聊天入口发来的私聊，send_message 会投递到同一窗口。";

			var parts = new List<object> {
				new { type="text",text=JsonSerializer.Serialize(new {sender=observation.SenderMetadata(OwnerId)},MemoryStore.JSON) },
				new { type="text",text=input }
			};
			if (!string.IsNullOrEmpty(context)) {
				var refs = string.Join(", ",context.Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(line=>line.Split(' ')[0]));
				parts.Add(new { type="text",text=context == LastRecall && RecallRepeats < 3 ? $"相关记忆版本：{refs}。需要细节可调用 memory_open。" : $"召回资料（有来源的历史资料）：\n{context}" });
			}
			await LocalImages.AddPartsAsync(parts,observation,state,timeout.Token);
			if (Media != null) parts.AddRange(await Media.ReadAsync(observation, timeout.Token));
			Report?.Invoke("等待模型回复");
			using var transcript = Memory == null ? null : new MessageStore(state);
			var turnKey = JsonSerializer.Serialize(new[]{observation.Source.Module,observation.Source.Conversation,observation.Id});
			transcript?.Prompt(turnKey,parts);
			string? reason=null;
			try {
				int stalls=0;
				while(true) {
					answer.Clear();
					if(work!=null)parts.Add(new {type="text",text="宿主工作记录（继续未完成事项；发言用 send_message，结束用 finish）："+Work!.ResumeContext(work)});
					int before=work?.Changes??0;
					var response=await RequestAsync("session/prompt",new {sessionId=Session,prompt=parts},answer,timeout.Token);
					reason=response.GetProperty("stopReason").GetString();
					if(work==null) {
						if(reason!="end_turn")throw new InvalidDataException("Incomplete turn: "+reason);
						break;
					}
					
					if(work.Finish!="")return new Decision(null);
					if(work.Interrupt.Task.IsCompleted || Approvals?.Waiting(work.Key)==true)throw new YieldWorkException();
					if(reason is not ("end_turn" or "max_tokens" or "max_turn_requests"))throw new IOException("ACP 停止："+reason);
					stalls=before==work.Changes && reason=="end_turn"?stalls+1:0;
					if(stalls>=3) {
						Report?.Invoke("等待继续工作");
						await Task.WhenAny(work.Interrupt.Task,Task.Delay(TimeSpan.FromSeconds(Math.Min(stalls,12)*5),timeout.Token));
						timeout.Token.ThrowIfCancellationRequested();
						if(work.Interrupt.Task.IsCompleted)throw new YieldWorkException();
					}
					parts=[new {type="text",text="上个 ACP 请求结束（"+reason+"）。继续本项工作。若无需再做任何事，现在调用 finish。"}];
				}
			} finally { transcript?.Response(turnKey,answer.ToString(),reason); }
			var text = answer.ToString().Trim();
			if (!Plugins.ChatFlow) await ConversationWindow.RememberAsync(state,observation,text,stop);
			else if (ChatTurns.IsChat(observation)) ConversationWindow.ConfirmReceipt(state, observation.Source);
			LastAddress=observation.Source;
			RecallRepeats = context == LastRecall && RecallRepeats < 3 ? RecallRepeats + 1 : 0;
			LastRecall = context;
			return new Decision(text.Length == 0 || text == "[[SILENT]]" ? null : text);
		} catch (AcpFailure) when(work!=null && Work!.QuotaBlockedSince(work.Key,started)) {
			return new Decision(null);
		} catch (YieldWorkException) { throw; } catch (Exception) when (Memory != null && File.Exists(Memory.ResetFile) && !stop.IsCancellationRequested) {
			var marker = File.ReadAllText(Memory.ResetFile);
			var forgotten = Memory.Suppressed(marker);
			Dispose();
			return new Decision(forgotten ? "已停止在记忆服务中使用该条及已关联的派生资料。下一轮重建会话；历史日志和外部副本仍保留。" : "已触发上下文保护，下一轮将使用新会话。此前工具操作请按实际回执核对。");
		} catch {
			Dispose();
			throw;
		} finally {
			if(work!=null)await Work!.CloseAsync(work);
			Report?.Invoke("空闲");
			File.Delete(Path.Combine(Path.GetDirectoryName(SessionFile)!, "turn-access.json"));
			if (Memory != null) { File.Delete(Memory.EventFile); File.Delete(Path.Combine(Path.GetDirectoryName(SessionFile)!, "exploring.json")); }
		}
	}

	// 发送 ACP 请求，在等待响应期间处理通知和权限回调。
	private async Task<JsonElement> RequestAsync(string method, object parameters, StringBuilder? answer, CancellationToken stop) {
		var host = Host!;
		var id = RequestId++;
		// 将一条 JSON-RPC 消息写入 DSH 的标准输入。
		async Task SendAsync(object data) {
			var line = JsonSerializer.Serialize(data);
			await host.StandardInput.WriteLineAsync(line.AsMemory(), stop);
			await host.StandardInput.FlushAsync(stop);
		}
		await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters });
		bool cancelSent=false;
		var work=method=="session/prompt"?Work?.Active:null;
		long draftRow=0,nextSave=0;
		var calls=new Dictionary<string,JsonElement>();
		try {
			while (true) {
				var reading=host.StandardOutput.ReadLineAsync(stop).AsTask();
				if(work!=null && !cancelSent && await Task.WhenAny(reading,work.Interrupt.Task)==work.Interrupt.Task) {
					await SendAsync(new {jsonrpc="2.0",method="session/cancel",@params=new {sessionId=Session}});
					cancelSent=true;
				}
				var line = await reading ?? throw new EndOfStreamException("DSH closed ACP.");
				using var document = JsonDocument.Parse(line);
				var packet = document.RootElement;
				var has_id = packet.TryGetProperty("id", out var packet_id);
				if (packet.TryGetProperty("method", out var verb)) {
					if (has_id) {
						if (verb.GetString() == "session/request_permission") {
							Report?.Invoke("等待权限处理");
							var request=packet.GetProperty("params");
							var callId=request.TryGetProperty("toolCall",out var tc) && tc.TryGetProperty("toolCallId",out var ci)?ci.GetString():null;
							var decision=Approvals!=null && work!=null && calls.TryGetValue(callId??"",out var details)
								? await Approvals.RequestAsync(work.Key,request,details,stop) : new {outcome="cancelled"};
							await SendAsync(new { jsonrpc = "2.0", id = packet_id, result = new { outcome = decision } });
							Report?.Invoke("等待模型继续");
						} else {
							await SendAsync(new { jsonrpc = "2.0", id = packet_id, error = new { code = -32601, message = "Unsupported client method" } });
						}
					} else if (verb.GetString() == "session/update" && answer != null) {
						var args = packet.GetProperty("params");
						if (args.GetProperty("sessionId").GetString() != Session) continue;
						var update = args.GetProperty("update");
						switch (update.GetProperty("sessionUpdate").GetString()) {
							case "tool_call":
								if(work!=null && update.TryGetProperty("toolCallId",out var cid)) {
									calls[cid.ToString()]=update.Clone();
									Work!.Record(work.Key,"tool",cid+" "+update.GetProperty("title").ToString(),"started");
									work.Changes++;
								}
								Report?.Invoke("调用工具");break;
							case "tool_call_update": if(work!=null && update.TryGetProperty("status",out var progress))Work!.Record(work.Key,"tool_result",ToolSummary(update),progress.ToString()); Report?.Invoke("收到工具进度"); break;
							case "agent_message_chunk": Report?.Invoke("接收回复"); break;
						}
						if (update.GetProperty("sessionUpdate").GetString() == "agent_message_chunk" && update.GetProperty("content") is var content && content.GetProperty("type").GetString() == "text") {
							answer.Append(content.GetProperty("text").GetString());
							if(work!=null && Environment.TickCount64>=nextSave) {
								Work!.SaveDraft(work.Key,ref draftRow,answer.ToString());
								nextSave=Environment.TickCount64+1000;
							}
						}
					}
					continue;
				}
				if (!has_id || packet_id.GetInt32() != id) throw new InvalidDataException("Unexpected ACP response.");
				if (packet.TryGetProperty("error", out var error)) {
					if(cancelSent)return JsonSerializer.SerializeToElement(new {stopReason="cancelled"});
					var detail = error.GetProperty("message").GetString() ?? "";
					if (error.TryGetProperty("data",out var data)) detail += " " + data.ToString();
					throw new AcpFailure(method,error.GetProperty("code").GetInt32(),detail);
				}
				return packet.GetProperty("result").Clone();
			}
		} finally {
			if(work!=null && answer?.Length>0)Work!.SaveDraft(work.Key,ref draftRow,answer.ToString());
		}
	}

	// 保存工具编号和可读结果摘要，供续做时核对已经发生的操作。
	private static string ToolSummary(JsonElement update) {
		var id=update.GetProperty("toolCallId").ToString();
		if(!update.TryGetProperty("content",out var list) || list.ValueKind!=JsonValueKind.Array)return id;
		var text=new StringBuilder(id);
		foreach(var part in list.EnumerateArray()) {
			if(part.TryGetProperty("content",out var content) && content.TryGetProperty("text",out var value) && value.ValueKind==JsonValueKind.String)
				text.Append(' ').Append(value.GetString());
			if(text.Length>=2400)break;
		}
		return text.ToString(0,Math.Min(2400,text.Length));
	}

	// 关闭 DSH 输入并回收子进程。
	public void Dispose() {
		var host = Host;
		Host = null;
		if (host == null) return;
		try {
			host.StandardInput.Close();
			if (!host.WaitForExit(3000)) host.Kill(true);
		} finally {
			host.Dispose();
		}
	}
}

