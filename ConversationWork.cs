using System.Text.Json;
using static FishAgent.Sqlite;

namespace FishAgent;

// 通知调度器让出内核，稍后续做当前工作。
internal sealed class YieldWorkException : Exception;

// 管理一项工作跨多次模型调用的检查点、进度和发言回执。
internal sealed class ConversationWork(string state, Registry modules) {
	internal sealed class Turn(Observation item) {
		internal readonly Observation Item=item;
		internal readonly string Key=Entry.KeyFor(item.Source,item.Id);
		internal readonly TaskCompletionSource Interrupt=new(TaskCreationOptions.RunContinuationsAsynchronously);
		internal volatile string Finish="";
		internal int Changes;
	}
	internal volatile Turn? Active;
	internal OwnerApproval? Approvals;
	internal Initiative? Activities;
	internal QqOutbox? Qq;
	// 按工作编号汇总实际进入模型的次数，跨打断和重启累计。
	internal object Budget() {
		var active=Active;
		using var db=Open();
		var counts=active==null?new Dictionary<string,int>():db.Query($"SELECT kind,count(*) n FROM work_events WHERE work={Literal(active.Key)} AND kind IN ('model_call','step') GROUP BY kind").ToDictionary(r=>r["kind"],r=>int.Parse(r["n"]));
		int calls=counts.GetValueOrDefault("model_call");
		var dailyRemaining=active==null?null:Remaining(active.Item);
		return new {active=active!=null,steps_used=counts.GetValueOrDefault("step"),model_calls=calls,daily_remaining_calls=dailyRemaining,step_limit=(int?)null,remaining_steps=(int?)null,unit="模型调用；宿主未设固定步数上限"};
	}
	internal int? Remaining(Observation item) {
		var limits=AccessControl.ReadLimits(state);
		var rules=AccessControl.ReadQuotas(state);
		JsonElement usage=default;
		var file=Path.Combine(state,"usage.json");
		if(File.Exists(file)){
			using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
			using var doc=JsonDocument.Parse(stream);
			if(doc.RootElement.GetProperty("day").GetString()==DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd"))
				usage=doc.RootElement.Clone();
		}
		bool today=usage.ValueKind==JsonValueKind.Object;
		int pool=Math.Max(0,limits.Level5Total-(today && usage.TryGetProperty("level5",out var shared)?shared.GetInt32():0));
		(int? remaining,bool pooled) Wallet(string principal,int level){
			var rule=rules.GetValueOrDefault(principal);
			if(item.Principal=="unknown" || level is <0 or >5)level=5;
			var cap=rule?.DailyLimit ?? (level==5?limits.Level5PerPerson:level==4?limits.Level4PerPerson:-1);
			var pooled=rule?.Shared ?? level==5;
			int used=0;
			if(today && usage.TryGetProperty("byPrincipal",out var people)){
				if(people.TryGetProperty(principal,out var n))used=n.GetInt32();
			} else if(today && principal.StartsWith("qq:") && usage.TryGetProperty("people",out var old) && old.TryGetProperty(principal[3..],out var n))used=n.GetInt32();
			int? left=cap<0?null:Math.Max(0,cap-used);
			return (pooled?Math.Min(left??pool,pool):left,pooled);
		}
		var first=Wallet(item.QuotaPrincipal,item.GroupLevel??item.Permission);
		if(item.FallbackPrincipal is not string other)return first.remaining;
		var second=Wallet(other,item.PersonalLevel??5);
		var sum=first.remaining+second.remaining;
		return first.pooled && second.pooled ? Math.Min(pool,sum??pool) : sum;
	}
	private readonly SemaphoreSlim Tools=new(1,1);
	internal Sqlite Open()=>new(Path.Combine(state,"messages.sqlite"));
	internal void Initialize() {
		using var schema=new MessageStore(state);
		using var db=Open();
		db.Query("""
			UPDATE work_events SET phase='review' WHERE phase='sending';
			""");
	}
	internal Turn Begin(Observation observation) {
		var turn=new Turn(observation);
		using var db=Open();
		db.Query($"INSERT OR IGNORE INTO work_state(id) VALUES({Literal(turn.Key)})");
		turn.Finish=db.Query($"SELECT finish FROM work_state WHERE id={Literal(turn.Key)}")[0]["finish"];
		Active=turn;return turn;
	}
	internal async Task CloseAsync(Turn turn) {
		await Tools.WaitAsync();
		try {if(Active==turn)Active=null;} finally {Tools.Release();}
	}
	internal bool Exists(Observation item) {
		using var db=Open();return db.Query($"SELECT 1 FROM work_state WHERE id={Literal(Entry.KeyFor(item.Source,item.Id))}").Count>0;
	}
	internal void InterruptFor(Observation item) {
		if(item.Source.Module=="local-chat" || ChatTurns.IsChat(item))Active?.Interrupt.TrySetResult();
	}
	internal void Record(string key,string kind,string text,string phase) {
		using var db=Open();
		db.Query($"INSERT INTO work_events(work,kind,text,phase,time) VALUES({Literal(key)},{Literal(kind)},{Literal(text)},{Literal(phase)},{Literal(DateTimeOffset.UtcNow.ToString("O"))})");
	}
	// 定期替换当前请求的可见草稿，进程异常退出时也能恢复最近一次保存的文字。
	internal void SaveDraft(string key,ref long row,string text) {
		if(text.Length==0)return;
		if(text.Length>20000)text=text[^20000..];
		using var db=Open();
		if(row==0) {
			row=long.Parse(db.Query($"INSERT INTO work_events(work,kind,text,phase,time) VALUES({Literal(key)},'draft',{Literal(text)},'private',{Literal(DateTimeOffset.UtcNow.ToString("O"))}); SELECT last_insert_rowid() id")[0]["id"]);
		} else db.Query($"UPDATE work_events SET text={Literal(text)} WHERE seq={row}");
	}
	internal bool QuotaBlockedSince(string key,DateTimeOffset start) {
		using var db=Open();
		return db.Query($"SELECT 1 FROM work_events WHERE work={Literal(key)} AND kind='quota_blocked' AND julianday(time)>=julianday({Literal(start.ToString("O"))}) LIMIT 1").Count>0;
	}
	internal string ResumeContext(Turn turn) {
		using var db=Open();
		var checkpoint=db.Query($"SELECT checkpoint FROM work_state WHERE id={Literal(turn.Key)}")[0]["checkpoint"];
		var events=db.Query($"SELECT kind,text,phase FROM work_events WHERE work={Literal(turn.Key)} AND kind NOT IN ('model_call','step') ORDER BY seq DESC LIMIT 20");
		var prior=db.Query($"""
			SELECT s.checkpoint,s.finish,m.phase FROM work_state s JOIN messages m ON m.id=s.id||'.json'
			WHERE s.id!={Literal(turn.Key)} AND (s.finish IN ('waiting','blocked') OR m.phase='paused') AND m.arrived<=(SELECT arrived FROM messages WHERE id={Literal(turn.Key+".json")})
			AND json_extract(m.record,'$.Event.Source.Module')={Literal(turn.Item.Source.Module)}
			AND json_extract(m.record,'$.Event.Source.Conversation')={Literal(turn.Item.Source.Conversation)}
			AND json_extract(m.record,'$.Event.Principal')={Literal(turn.Item.Principal)}
			ORDER BY m.arrived DESC LIMIT 1
			""").FirstOrDefault();
		var updates=db.Query($"""
			SELECT substr(json_extract(m.record,'$.Event.Payload.message[0].data.text'),1,2000) text FROM messages m
			WHERE m.arrived>(SELECT arrived FROM messages WHERE id={Literal(turn.Key+".json")})
			AND json_extract(m.record,'$.Event.Source.Module')={Literal(turn.Item.Source.Module)}
			AND json_extract(m.record,'$.Event.Source.Conversation')={Literal(turn.Item.Source.Conversation)}
			AND json_extract(m.record,'$.Event.Principal')={Literal(turn.Item.Principal)}
			ORDER BY m.arrived DESC LIMIT 6
			""");
		var quotaInterruptions=db.Query($"""
			SELECT e.time,json_extract(m.record,'$.Event.Principal') sender,e.text reason
			FROM work_events e JOIN messages m ON m.id=e.work||'.json'
			WHERE e.kind='quota_blocked' AND json_extract(m.record,'$.Event.Source.Module')={Literal(turn.Item.Source.Module)}
			AND json_extract(m.record,'$.Event.Source.Conversation')={Literal(turn.Item.Source.Conversation)}
			ORDER BY e.seq DESC LIMIT 3
			""");
		return JsonSerializer.Serialize(new {checkpoint,recent_quota_interruptions=quotaInterruptions,related_work=prior,newer_user_messages=updates.AsEnumerable().Reverse(),budget=Budget(),events=events.AsEnumerable().Reverse(),approval=Approvals?.Status(turn.Key)},MemoryStore.JSON);
	}

	// 串行领取投递意图；进程在外部发送期间退出时保留待核对记录。
	internal async Task<object> CallAsync(string tool,JsonElement args,CancellationToken stop) {
		var turn=Active??throw new InvalidOperationException("当前没有进行中的工作");
		await Tools.WaitAsync(stop);
		try {
			if(Active!=turn || turn.Finish!="")throw new InvalidOperationException("工作已结束");
			using var db=Open();
			var key=Literal(turn.Key);
			if(turn.Interrupt.Task.IsCompleted && tool is not ("checkpoint" or "note"))throw new InvalidOperationException("新事件已到达，本项工作即将暂停");
			if(tool=="finish") {
				var reason=MemoryStore.Field(args,"reason",12);
				if(reason is not ("done" or "waiting" or "blocked"))throw new ArgumentException("finish reason");
				if(reason=="waiting" && Approvals?.Waiting(turn.Key)==true){
					turn.Interrupt.TrySetResult();
					return new {reason,resume="approval"};
				}
				db.Query($"UPDATE work_state SET finish={Literal(reason)} WHERE id={key}");
				turn.Finish=reason;
				Approvals?.Close(turn.Key);
				turn.Interrupt.TrySetResult();
				return new {reason};
			}
			if(tool=="checkpoint") {
				var snapshot=new {doing=MemoryStore.Field(args,"doing",4000),next=args.TryGetProperty("next",out var n)?n.ToString():"",blocked=args.TryGetProperty("blocked",out var b)?b.ToString():""};
				var json=JsonSerializer.Serialize(snapshot,MemoryStore.JSON);
				if(json.Length>12000)throw new ArgumentException("Checkpoint too long");
				db.Query($"UPDATE work_state SET checkpoint={Literal(json)} WHERE id={key}");
				turn.Changes++;return new {saved=true};
			}
			var text=MemoryStore.Field(args,"text",16000);
			if(tool=="event"){
				var now=DateTimeOffset.UtcNow;
				var latest=db.Query($"SELECT seq,time FROM work_events WHERE work={key} AND kind='event' ORDER BY seq DESC LIMIT 1").FirstOrDefault();
				if(latest!=null && now-DateTimeOffset.Parse(latest["time"])<TimeSpan.FromMilliseconds(800))
					db.Query($"UPDATE work_events SET text={Literal(text)},time={Literal(now.ToString("O"))} WHERE seq={long.Parse(latest["seq"])}");
				else Record(turn.Key,"event",text,"progress");
				turn.Changes++;return new {saved=true};
			}
			if(tool=="note"){Record(turn.Key,"note",text,"saved");turn.Changes++;return new {saved=true};}
			if(tool!="send_message")throw new ArgumentException("Unknown work tool");
			var target=turn.Item.ReplyTo;
			if(target.Conversation=="event:0")throw new ArgumentException("该事件没有默认收件人");
			var where=$"work={key} AND kind='reply' AND text={Literal(text)}";
			var old=db.Query($"SELECT seq,phase FROM work_events WHERE {where}").FirstOrDefault();
			if(old!=null && old["phase"]!="offline")return new {id=old["seq"],status=old["phase"],duplicate=true};
			if(old==null && Initiative.IsBackground(turn.Item) && Activities?.ReserveShare(DateTimeOffset.Now)!=true)throw new InvalidOperationException("主动分享暂不可用");
			if(old==null)Record(turn.Key,"reply",text,"sending");else db.Query($"UPDATE work_events SET phase='sending' WHERE {where}");
			try {
				if(target.Module=="napcat" && Qq!=null){var receipt=await Qq.TextAsync(turn.Key,target,text,true,stop);turn.Changes++;return receipt;}
				if(!modules.Outputs.TryGetValue(target.Module,out var output))throw new OutputOfflineException("输出通道未连接");
				await output.SendAsync(target,text,stop);
				db.Query($"UPDATE work_events SET phase='sent' WHERE {where}");
				turn.Changes++;return new {status="sent",target};
			} catch(Exception error) {
				var phase=error is OutputOfflineException?"offline":"review";
				db.Query($"UPDATE work_events SET phase={Literal(phase)} WHERE {where}");
				Record(turn.Key,"error",error.Message,phase);throw;
			}
		} finally {Tools.Release();}
	}
}
