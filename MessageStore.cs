using System.Text.Json;
using static FishAgent.Sqlite;

namespace FishAgent;

// 保存消息处理进度、模型回合和 QQ 投递回执。
internal sealed class MessageStore : IDisposable {
	private readonly Sqlite Db;
	// 打开消息库并初始化消息队列及回执表。
	internal MessageStore(string state) {
		Db = new Sqlite(Path.Combine(state,"messages.sqlite"));
		Db.Query("""
			CREATE TABLE IF NOT EXISTS work_state(id TEXT PRIMARY KEY, checkpoint TEXT NOT NULL DEFAULT '', finish TEXT NOT NULL DEFAULT '');
			CREATE TABLE IF NOT EXISTS work_events(seq INTEGER PRIMARY KEY,work TEXT NOT NULL,kind TEXT NOT NULL,text TEXT NOT NULL,phase TEXT NOT NULL,time TEXT NOT NULL);
			CREATE INDEX IF NOT EXISTS by_work ON work_events(work,seq);
			CREATE INDEX IF NOT EXISTS quota_interruptions ON work_events(seq) WHERE kind='quota_blocked';
			CREATE UNIQUE INDEX IF NOT EXISTS one_work_reply ON work_events(work,text) WHERE kind='reply';
			CREATE TABLE IF NOT EXISTS messages (
				id TEXT PRIMARY KEY, phase TEXT NOT NULL, arrived INTEGER NOT NULL,
				local INTEGER NOT NULL, record TEXT NOT NULL, generated TEXT
			);
			CREATE INDEX IF NOT EXISTS message_queue ON messages(phase,arrived);
			CREATE INDEX IF NOT EXISTS local_history ON messages(local,arrived);
			CREATE TABLE IF NOT EXISTS qq_delivery (
				id TEXT PRIMARY KEY, request TEXT NOT NULL, phase TEXT NOT NULL, receipt TEXT
			);
			CREATE TABLE IF NOT EXISTS model_turns (
				event_key TEXT PRIMARY KEY, prompt TEXT NOT NULL, response TEXT, stop_reason TEXT
			);
			""");
	}

	// 导入或更新事件状态，保留已有的模型输出。
	internal void Save(string key, Entry entry, bool import = false) {
		var encoded = Literal(JsonSerializer.Serialize(entry));
		var local = entry.Event.Source.Module == "local-chat" || entry.Target?.Module == "local-chat" || entry.Event.ReplyTo.Module == "local-chat";
		var generated = entry.Generated ?? entry.Result?.Reply;
		var output = generated == null ? "NULL" : Literal(JsonSerializer.Serialize(generated));
		var update = import ? "NOTHING" : "UPDATE SET phase=excluded.phase, local=excluded.local,record=excluded.record,generated=coalesce(messages.generated,excluded.generated)";
		Db.Query($"INSERT INTO messages VALUES({Literal(key)},{Literal(entry.Phase)},{entry.Arrived.UtcTicks},{(local?1:0)},{encoded},{output}) ON CONFLICT(id) DO {update}");
	}
	// 检查消息键是否已入库。
	internal bool Contains(string key) => Db.Query($"SELECT 1 FROM messages WHERE id={Literal(key)}").Count != 0;
	// 只返回已送达的公开发言。
	internal List<Dictionary<string,string>> Outputs(string key,long after=0)=>Db.Query($"SELECT seq,time,text FROM work_events WHERE work={Literal(key)} AND kind='reply' AND phase='sent' AND seq>{after} ORDER BY seq");
	internal Dictionary<string,string>? Progress(string key)=>Db.Query($"SELECT time,text FROM work_events WHERE work={Literal(key)} AND kind='event' ORDER BY seq DESC LIMIT 1").FirstOrDefault();
	internal string? Finish(string key)=>Db.Query($"SELECT finish FROM work_state WHERE id={Literal(key)}").FirstOrDefault()?.GetValueOrDefault("finish");
	internal Entry? Find(string key)=>Db.Query($"SELECT record FROM messages WHERE id={Literal(key)}").FirstOrDefault() is {} r?JsonSerializer.Deserialize<Entry>(r["record"]):null;
	internal Dictionary<string,string>? LastError()=>Db.Query("SELECT time,text,phase FROM work_events WHERE kind='error' ORDER BY seq DESC LIMIT 1").FirstOrDefault();
	internal string? LastSent()=>Db.Query("SELECT time FROM work_events WHERE (kind='reply' AND phase='sent') OR (kind='delivery' AND phase='delivered') ORDER BY julianday(time) DESC LIMIT 1").FirstOrDefault()?.GetValueOrDefault("time");
	// 记录本轮实际提交给模型的输入。
	internal void Prompt(string key,object parts) => Db.Query($"INSERT OR REPLACE INTO model_turns(event_key,prompt) VALUES({Literal(key)},{Literal(JsonSerializer.Serialize(parts))})");
	// 为已记录的模型回合补上回复和结束原因。
	internal void Response(string key,string text,string? reason) => Db.Query($"UPDATE model_turns SET response={Literal(JsonSerializer.Serialize(text))},stop_reason={Literal(reason??"interrupted")} WHERE event_key={Literal(key)}");

	// 按到达顺序读取尚未归档的消息。
	internal List<(string Key,Entry Record)> Pending() => Db.Query("SELECT id,record FROM messages WHERE phase!='archived' ORDER BY arrived,id")
		.Select(row=>(row["id"],JsonSerializer.Deserialize<Entry>(row["record"])!)).ToList();
	// 将消息标为已归档。
	internal void Archive(string key) => Db.Query($"UPDATE messages SET phase='archived' WHERE id={Literal(key)}");
	// 读取用于本机聊天界面的近期消息。
	internal IEnumerable<Entry> LocalHistory(string conversation) => Db.Query($"SELECT record FROM messages WHERE local=1 AND (json_extract(record,'$.Event.Source.Module')='local-chat' AND json_extract(record,'$.Event.Source.Conversation')={Literal(conversation)} OR json_extract(record,'$.Event.ReplyTo.Module')='local-chat' AND json_extract(record,'$.Event.ReplyTo.Conversation')={Literal(conversation)}) ORDER BY arrived DESC LIMIT 50")
		.Select(row=>JsonSerializer.Deserialize<Entry>(row["record"])!);

	// 合并普通回复和工具发送的最近投递，包含已经归档的成功记录。
	internal object RecentDeliveries() => Db.Query("""
		SELECT time,channel,phase,id FROM (
			SELECT json_extract(record,'$.Event.Time') time,json_extract(record,'$.Target.Module') channel,
				json_extract(record,'$.Phase') phase,id FROM messages
			WHERE json_extract(record,'$.Sent')>0 AND json_extract(record,'$.Target.Module')!='local-chat'
			UNION ALL
			SELECT json_extract(request,'$.Time'),json_extract(request,'$.Action'),phase,id FROM qq_delivery
		) ORDER BY julianday(time) DESC LIMIT 30
		""");
	// 用已有 QQ 回执处理重试，包括尚在等待网络的发送。
	internal object? DeliveryReceipt(string id){
		var r=Db.Query($"SELECT phase,receipt FROM qq_delivery WHERE id={Literal(id)}").FirstOrDefault();
		if(r==null)return null;
		if(r["phase"]=="delivered" && !string.IsNullOrEmpty(r["receipt"]))return JsonSerializer.Deserialize<JsonElement>(r["receipt"]);
		return new {delivered=false,outbox_id=id,status=r["phase"]};
	}
	internal void DeliveryError(QqOutbox.Item item,string error) {
		Db.Query($"INSERT INTO work_events(work,kind,text,phase,time) VALUES({Literal(item.Work??item.Id)},'error',{Literal(error)},'delivery',{Literal(DateTimeOffset.UtcNow.ToString("O"))})");
	}
	// 保存 QQ 工具发送的请求、阶段和回执。
	internal void Delivery(QqOutbox.Item item,string phase,JsonElement? receipt=null) {
		if(phase=="delivered" && item.ReplyText==null)
			Db.Query($"INSERT INTO work_events(work,kind,text,phase,time) VALUES({Literal(item.Work??item.Id)},'delivery',{Literal(item.Id)},'delivered',{Literal(DateTimeOffset.UtcNow.ToString("O"))})");
		if(item.Work!=null && item.ReplyText!=null) {
			var progress=phase switch {"delivered"=>"sent","review_delivery"=>"review",_=>phase};
			Db.Query($"UPDATE work_events SET phase={Literal(progress)},time={Literal(DateTimeOffset.UtcNow.ToString("O"))} WHERE work={Literal(item.Work)} AND kind='reply' AND text={Literal(item.ReplyText)}");
		}
		var result = receipt.HasValue ? Literal(receipt.Value.GetRawText()) : "NULL";
		Db.Query($"INSERT INTO qq_delivery VALUES({Literal(item.Id)},{Literal(JsonSerializer.Serialize(item))},{Literal(phase)},{result}) ON CONFLICT(id) DO UPDATE SET phase=excluded.phase,receipt=excluded.receipt");
	}
	// 关闭消息数据库。
	public void Dispose() => Db.Dispose();
}
