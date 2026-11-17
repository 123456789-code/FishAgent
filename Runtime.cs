using System.Text.Json;

namespace FishAgent;

// 协调输入、持久队列、模型回合和回复投递。
public sealed class Runtime : IDisposable {
	private readonly MessageStore Messages;
	// 关闭消息数据库。
	public void Dispose() => Messages.Dispose();
	private readonly Registry Modules;
	private readonly IAgent Agent;
	private ConversationWork? Work=>(Agent as AcpAgent)?.Work;
	private readonly IMemory? Memory;
	private readonly string Journal;
	private readonly SemaphoreSlim Changed = new(0, 1);
	private readonly SemaphoreSlim Intake = new(1);
	internal Action? BetweenTurns { get; set; }
	// 通知处理循环重新检查队列。
	internal void Wake() {
		try {Changed.Release();} catch(SemaphoreFullException) {}
	}

	// 创建使用默认消息处理策略的运行时。
	public Runtime(Registry modules, IAgent agent, string journal, IMemory? memory = null) : this(modules, agent, journal, memory, false, null) { }

	// 初始化队列并把旧日志中缺少的记录导入消息库。
	internal Runtime(Registry modules, IAgent agent, string journal, IMemory? memory, bool flow, Initiative? activities) {
		State = Path.GetDirectoryName(journal)!;
		Flow = flow;
		Activities = activities;
		Modules = modules;
		Agent = agent;
		Journal = journal;
		Memory = memory;
		Directory.CreateDirectory(journal);
		Directory.CreateDirectory(Path.Combine(journal, "completed"));
		Messages = new MessageStore(State);
		foreach (var directory in new[]{Path.Combine(journal,"completed"), journal}) {
			foreach (var file in Directory.EnumerateFiles(directory,"*.json")) {
				var key = Path.GetFileName(file);
				if (Messages.Contains(key)) continue;
				var old = JsonSerializer.Deserialize<Entry>(File.ReadAllText(file))!;
				Messages.Save(key,old,import:true);
				if (directory != journal) Messages.Archive(key);
			}
		}
	}

	// 将同一处理进度写入消息库和日志文件。
	private async Task SaveAsync(string path, Entry entry,CancellationToken stop = default) {
		Messages.Save(Path.GetFileName(path),entry);
		await Disk.WriteAsync(path,entry,stop);
	}

	// 按事件来源和编号去重，将新事件持久化。
	public async Task AcceptAsync(Observation observation) {
		var key = Entry.KeyFor(observation.Source, observation.Id);
		var path = Path.Combine(Journal, $"{key}.json");
		await Intake.WaitAsync();
		try {
			if (!Messages.Contains(Path.GetFileName(path))) {
				var passive=observation.Source.Module=="napcat" && (observation.Id.StartsWith("outgoing:",StringComparison.Ordinal) || observation.Id.StartsWith("notice:",StringComparison.Ordinal));
				await SaveAsync(path, new Entry(observation, passive?"done":"queued", Arrived: DateTimeOffset.UtcNow));
				if(!passive && Work is {} work){work.Record(key,"ack","已入队","accepted");work.InterruptFor(observation);}
				if (Activities != null && (ChatTurns.IsChat(observation) || observation.Source.Module == "local-chat")) Activities.Heard(observation);
				Wake();
			}
		} finally {
			Intake.Release();
		}
	}

	// 启动所有输入和处理循环，并协调退出。
	public async Task RunAsync(CancellationToken stop) {
		using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
		var tasks = Modules.Inputs.Values.Select(input => input.ListenAsync(AcceptAsync, lifetime.Token)).ToList();
		tasks.Add(ProcessAsync(lifetime.Token));
		try {
			await await Task.WhenAny(tasks);
		} finally {
			await lifetime.CancelAsync();
			await Task.WhenAll(tasks);
		}
	}

	// 将队列记录与对应的日志路径关联。
	private sealed record Pending(string Path, Entry Record);
	private readonly bool Flow;
	private readonly string State;
	private readonly Initiative? Activities;

	// 从消息库加载尚未归档的事件。
	private List<Pending> ReadQueue() => Messages.Pending().Select(row=>new Pending(Path.Combine(Journal,row.Key),row.Record)).ToList();

	// 标记事件完成并归档其磁盘日志和数据库记录。
	private async Task CompleteAsync(string path, Entry entry, CancellationToken stop) {
		await SaveAsync(path, entry with { Phase = "done" }, stop);
		await Disk.MoveAsync(path, Path.Combine(Journal, "completed", Path.GetFileName(path)), true, stop);
		Messages.Archive(Path.GetFileName(path));
	}

	// 按主记录已保存的成员列表归档子消息，重启时可继续完成同一批次。
	private async Task FinishMembersAsync(Entry entry, CancellationToken stop) {
		foreach (var name in entry.Members ?? []) {
			var path = Path.Combine(Journal, name);
			if (!File.Exists(path)) continue;
			var child = JsonSerializer.Deserialize<Entry>(await File.ReadAllTextAsync(path, stop))!;
			await CompleteAsync(path, child, stop);
		}
	}

	// 检查延迟接话是否仍对应最新对话并符合活动时段。
	private bool MayContinue(Entry entry) {
		if (Activities == null || !Activities.DuringDay(DateTimeOffset.Now) || DateTimeOffset.UtcNow - entry.Event.Time > TimeSpan.FromMinutes(2)) return false;
		using var db = new ActivityStore(State);
		if (db.Get("quiet-until") > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return false;
		var trigger = entry.Event.Payload.GetProperty("trigger").GetString();
		var latest = db.Get("owner-revision");
		return trigger != null && latest == Initiative.Revision(trigger) &&
			!ReadQueue().Any(p => p.Record.Phase == "queued" && (p.Record.Event.Source.Module=="local-chat" || ChatTurns.IsChat(p.Record.Event) && p.Record.Event.Source == Activities.Owner));
	}

	// 恢复中断的队列，逐轮选择事件、调用代理并投递回复。
	internal Func<Observation,Observation?>? ResolveQq {get;set;}
	private async Task ProcessAsync(CancellationToken stop) {
		foreach (var item in ReadQueue()) await Disk.WriteAsync(item.Path,item.Record,stop);
		foreach (var item in ReadQueue()) {
			if (item.Record.Members?.Length > 0) await FinishMembersAsync(item.Record, stop);
			if (!File.Exists(item.Path)) continue;
			if (item.Record.Phase is "sending" or "processing")
				await SaveAsync(item.Path, item.Record with { Phase = item.Record.Phase=="processing" && Work?.Exists(item.Record.Event)==true ? "paused" : "review_interrupted" }, stop);
		}
		while (!stop.IsCancellationRequested) {
			BetweenTurns?.Invoke();
			stop.ThrowIfCancellationRequested();
			var queue = ReadQueue();
			var now = DateTimeOffset.UtcNow;
			var pending = queue.Where(p => p.Record.Phase is "ready" or "queued" or "done" ||
				p.Record.Phase == "outbox" && p.Record.RetryAt <= now).ToList();
			if(pending.Count==0)pending.AddRange(queue.Where(p=>p.Record.Phase=="paused" && Work?.Approvals?.Waiting(Entry.KeyFor(p.Record.Event.Source,p.Record.Event.Id))!=true));
			if (pending.Count == 0) {
				var next = queue.Where(p => p.Record.Phase == "outbox").Min(p => p.Record.RetryAt);
				if(queue.Any(p=>p.Record.Phase=="paused"))await Changed.WaitAsync(TimeSpan.FromSeconds(1),stop);
				else if (next.HasValue) await Changed.WaitAsync(next.Value - now, stop);
				else await Changed.WaitAsync(stop);
				continue;
			}
			var head = pending.FirstOrDefault(p => p.Record.Event.Source.Module=="local-chat") ?? pending.FirstOrDefault(p => !Initiative.IsBackground(p.Record.Event) && p.Record.Event.Source.Module!="chat-followup") ?? pending[0];
			var entry = head.Record;
			if (entry.Phase == "done") { await CompleteAsync(head.Path, entry, stop); continue; }
			bool resumed=entry.Phase=="paused";
			bool chat = Work==null && Flow && ChatTurns.IsChat(entry.Event) && !ChatTurns.IsCommand(entry.Event);
			if (entry.Phase == "queued" || resumed) {
				var group = new List<Pending> { head };
				if (chat) {
					foreach (var next in pending.Where(p => p.Record.Event.Source == entry.Event.Source).Skip(1)) {
						if (next.Record.Phase != "queued" || !ChatTurns.IsChat(next.Record.Event) || ChatTurns.IsCommand(next.Record.Event) || next.Record.Event.Principal != entry.Event.Principal || next.Record.Event.BoundAccount != entry.Event.BoundAccount || next.Record.Event.GroupAccount != entry.Event.GroupAccount || next.Record.Event.Permission != entry.Event.Permission || group.Count >= 12) break;
						group.Add(next);
					}
					var last = group[^1].Record;
					var wait = ChatTurns.Text(last.Event).TrimEnd().EndsWith("等下") || ChatTurns.Text(last.Event).Contains("我找") ? 3000 : 1500;
					var until = new[] { entry.Arrived.AddSeconds(4), last.Arrived.AddMilliseconds(wait) }.Min();
					var delay = until - DateTimeOffset.UtcNow;
					if (delay > TimeSpan.Zero && group.Count < 12) { await Changed.WaitAsync(delay, stop); continue; }
				}
				var observation = ChatTurns.Combine(group.Select(p => p.Record.Event).ToArray());
				bool qqReminder=observation.Source.Module=="qq-wakeup" && observation.ReplyTo.Module=="napcat" && observation.Principal.StartsWith("qq:");
				if(ResolveQq!=null && (observation.Source.Module=="napcat" || qqReminder) && observation.Principal!="mio") {
					var bound=ResolveQq(observation);
					if(bound==null || observation.GroupAccount!=null && observation.GroupAccount!=bound.GroupAccount ||
						observation.BoundAccount!=null && observation.BoundAccount!=bound.BoundAccount) {
						await FinishMembersAsync(entry,stop);
						await CompleteAsync(head.Path,entry,stop);
						continue;
					}
					observation=bound;
				}
				if (!resumed && entry.Event.Source.Module == "chat-followup" && !MayContinue(entry)) { await CompleteAsync(head.Path,entry,stop); continue; }
				entry = entry with { Phase = "processing", Members = group.Skip(1).Select(p => Path.GetFileName(p.Path)).ToArray() };
				await SaveAsync(head.Path, entry, stop);
				await FinishMembersAsync(entry, stop);
				bool background = Initiative.IsBackground(observation);
				if (!resumed && background && Activities?.CanExplore(DateTimeOffset.Now, observation) != true) { await CompleteAsync(head.Path, entry, stop); continue; }
				try {
					var context = Memory == null ? null : await Memory.RecallAsync(observation, stop);
					var decision = await Agent.DecideAsync(observation, context, stop);
					if (Memory != null) await Memory.ObserveAsync(observation, decision, stop);
					var target = observation.ReplyTo;
					var reply = target.Conversation == "event:0" ? null : decision.Reply;
					entry = entry with { Phase = "ready", Result = new Decision(reply), Target = target, Generated = decision.Reply };
					await SaveAsync(head.Path, entry, stop);
				} catch (YieldWorkException) {
					await SaveAsync(head.Path,entry with {Phase="paused"},stop);
					continue;
				} catch (Exception error) when (!stop.IsCancellationRequested) {
					Work?.Record(Entry.KeyFor(entry.Event.Source,entry.Event.Id),"error",error is AcpFailure a?a.Detail:error.Message,"review");
					var fault = error is AcpFailure acp ? acp.UserMessage : error.GetType().Name;
					Console.Error.WriteLine($"Turn requires review: {Path.GetFileName(head.Path)} ({fault})");
					await SaveAsync(head.Path, entry with { Phase = "review", Fault = fault }, stop);
					continue;
				}
			}
			var bubbles = Flow ? ChatTurns.Bubbles(entry.Result?.Reply) : entry.Result?.Reply is string single_reply ? [single_reply] : Array.Empty<string>();
			var destination = entry.Target ?? entry.Event.ReplyTo;
			bool superseded = false;
			bool is_background = Initiative.IsBackground(entry.Event);
			bool retained = false;
			while (entry.Sent < bubbles.Length) {
				if (entry.Sent > 0 && Flow) await Task.Delay(650, stop);
				Task? delivery = null;
				try {
					await Intake.WaitAsync(stop);
					try {
						if (entry.RetryAt == null && chat && ReadQueue().Any(p => p.Record.Phase == "queued" && ChatTurns.IsChat(p.Record.Event) && p.Record.Event.Source == entry.Event.Source)) {
							superseded = true;
							break;
						}
						if (entry.RetryAt == null && entry.Event.Source.Module == "chat-followup" && !MayContinue(entry)) { superseded = true; break; }
						if (is_background) {
							if (entry.Sent != 0 || Activities == null) break;
							if (!entry.ShareReserved && !Activities.ReserveShare(DateTimeOffset.Now)) break;
							entry = entry with { ShareReserved = true };
						}
						await SaveAsync(head.Path, entry with { Phase = "sending" }, stop);
						if (!Modules.Outputs.TryGetValue(destination.Module, out var output)) throw new OutputOfflineException("Output unavailable");
						delivery = output.SendAsync(destination, bubbles[entry.Sent], stop);
					} finally { Intake.Release(); }
					await delivery;
					entry = entry with { Sent = entry.Sent + 1, Phase = "ready" };
					await SaveAsync(head.Path, entry, stop);
				} catch (OutputOfflineException) {
					await SaveAsync(head.Path, entry with { Phase = "outbox", RetryAt = DateTimeOffset.UtcNow.AddSeconds(15) }, stop);
					retained = true;
					break;
				} catch (Exception error) when (!stop.IsCancellationRequested) {
					Console.Error.WriteLine($"Delivery requires review: {Path.GetFileName(head.Path)} ({error.GetType().Name})");
					await SaveAsync(head.Path, entry with { Phase = "review_delivery", Fault = error.GetType().Name }, stop);
					retained = true;
					break;
				}
			}
			if (retained || entry.Sent < bubbles.Length && !superseded && !is_background) continue;
			var delivered = string.Join("\n", bubbles.Take(entry.Sent));
			if (Flow && ChatTurns.IsChat(entry.Event)) {
				// Use the original journal records so each quoted attachment still has its real event ID.
				var originals = new List<Observation> { entry.Event };
				foreach (var member in entry.Members ?? []) originals.Add(JsonSerializer.Deserialize<Entry>(File.ReadAllText(Path.Combine(Journal,"completed",member)))!.Event);
				var published=Messages.Outputs(Entry.KeyFor(entry.Event.Source,entry.Event.Id));
				await ConversationWindow.RememberAsync(State, ChatTurns.Combine(originals), published.Count==0?delivered:string.Join("\n",published.Select(r=>r["text"])), stop);
				if (superseded) await ConversationWindow.InterruptedAsync(State, entry.Event.Source, delivered, stop);
			}
			await CompleteAsync(head.Path, entry with { Result = new Decision(delivered.Length == 0 ? null : delivered) }, stop);
		}
	}
}
