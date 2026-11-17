using System.Text.Json;
using static FishAgent.Sqlite;

namespace FishAgent;

// 保存分会话便签、活动时间及待触发的接话机会。
internal sealed class ActivityStore : IDisposable {
	private readonly Sqlite Db;
	private readonly TimeProvider Clock;
	private long Now => Clock.GetUtcNow().ToUnixTimeSeconds();

	// 打开活动数据库并初始化便签和状态表。
	internal ActivityStore(string state, TimeProvider? clock = null) {
		Clock = clock ?? TimeProvider.System;
		Directory.CreateDirectory(state);
		Db = new Sqlite(Path.Combine(state, "activities.sqlite"));
		Db.Query("""
			CREATE TABLE IF NOT EXISTS cards(scope TEXT,slot TEXT,body TEXT,expires INTEGER,PRIMARY KEY(scope,slot));
			CREATE TABLE IF NOT EXISTS facts(key TEXT PRIMARY KEY,value INTEGER);
			""");
	}

	// 读取活动状态值，缺失时返回零。
	internal long Get(string key) => long.Parse(Db.Query($"SELECT value FROM facts WHERE key={Literal(key)}").FirstOrDefault()?.GetValueOrDefault("value") ?? "0");
	// 写入活动计数或时间戳。
	internal void Set(string key, long value) => Db.Query($"INSERT OR REPLACE INTO facts VALUES({Literal(key)},{value})");

	// 更新或清除指定会话的便签和兴趣条目。
	internal object Write(string scope, string key, string body) {
		if (key is not ("note" or "idea1" or "idea2" or "idea3")) throw new ArgumentException("slot 必须是 note 或 idea1～idea3。");
		if (body.Length > 300) throw new ArgumentException("便签或兴趣问题最多 300 字。");
		Db.Query($"DELETE FROM cards WHERE expires<={Now}");
		if (body.Length == 0) Db.Query($"DELETE FROM cards WHERE scope={Literal(scope)} AND slot={Literal(key)}");
		else {
			var expires = Now + (key == "note" ? 2 : 30) * 86400L;
			Db.Query($"INSERT OR REPLACE INTO cards VALUES({Literal(scope)},{Literal(key)},{Literal(body)},{expires})");
		}
		return new { slot = key, cleared = body.Length == 0 };
	}

	// 为最近的主人消息安排一次延迟接话。
	internal void ScheduleContinuation(string trigger) {
		// One pending opportunity for the latest real owner turn, including across restarts.
		var encoded = Literal(trigger);
		Db.Query($"CREATE TABLE IF NOT EXISTS continuation(singleton INTEGER PRIMARY KEY,trigger_id TEXT,due INTEGER); INSERT OR REPLACE INTO continuation VALUES(1,{encoded},{Now + 15})");
	}

	// 读取待触发的接话编号和到期时间。
	internal (string Id, long Due)? Continuation() {
		Db.Query("CREATE TABLE IF NOT EXISTS continuation(singleton INTEGER PRIMARY KEY,trigger_id TEXT,due INTEGER)");
		var row = Db.Query("SELECT trigger_id,due FROM continuation WHERE singleton=1").FirstOrDefault();
		return row == null ? null : (row["trigger_id"],long.Parse(row["due"]));
	}

	// 删除与指定事件匹配的接话机会。
	internal void ForgetContinuation(string id) => Db.Query($"DELETE FROM continuation WHERE trigger_id={Literal(id)}");
	// 读取当前会话尚未过期的便签和兴趣条目。
	internal string Read(string scope) {
		var rows = Db.Query($"SELECT slot,body FROM cards WHERE scope={Literal(scope)} AND expires>{Now} ORDER BY slot");
		return string.Join("\n", rows.Select(row => $"{row["slot"]}: {row["body"]}"));
	}

	// 清空便签和待触发的接话。
	internal void Clear() { Db.Query("DELETE FROM cards"); if (Continuation() is {} pending) ForgetContinuation(pending.Id); }
	// 关闭活动数据库。
	public void Dispose() => Db.Dispose();
}

// 根据活动时段和最近对话生成探索或接话事件。
internal sealed class Initiative(string state, string owner, int start_hour, int end_hour) : IInput {
	public string Name => "initiative";
	internal Address Owner { get; } = new("napcat", $"private:{owner}");

	// 判断事件是否属于自主探索或个人唤醒。
	internal static bool IsBackground(Observation item) => item.Source.Module == "initiative" ||
		item.Source.Module == "qq-wakeup" && item.Payload.TryGetProperty("purpose", out var purpose) && purpose.GetString() == "personal";

	// 将事件来源映射为活动便签的会话范围。
	internal static string Scope(Address source, string owner) => source.Module == "initiative" || source == new Address("local-chat","owner") ? $"private:{owner}" :
		source.Module == "napcat" ? source.Conversation : source.Module + "/" + source.Conversation;

	// 记录最新对话时间，并用主人新消息撤销旧接话。
	internal void Heard(Observation item) {
		using var db = new ActivityStore(state);
		var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		db.Set("last-chat", now);
		if (item.Source == Owner || item.Source == new Address("local-chat","owner")) {
			db.Set("owner-chat", now);
			db.Set("owner-revision",Revision(item.Id));
			if (db.Continuation() is {} pending) db.ForgetContinuation(pending.Id);
		}
	}

	// 检查当前小时是否落在配置的活动时段。
	internal bool DuringDay(DateTimeOffset now) => now.Hour >= start_hour && now.Hour < end_hour;
	// 将事件编号映射为可比较的数值版本。
	internal static long Revision(string id) => long.TryParse(id,out var numeric) ? numeric :
		BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));

	// 检查空闲时长、时段和事件时效是否允许探索。
	internal bool CanExplore(DateTimeOffset now, Observation item) {
		using var db = new ActivityStore(state);
		return DuringDay(now) && now.ToUnixTimeSeconds() - db.Get("last-chat") >= 600 &&
			(item.Source.Module != Name || now - item.Time < TimeSpan.FromMinutes(3));
	}

	// 检查免打扰与分享间隔，成功时记录本次主动分享。
	internal bool ReserveShare(DateTimeOffset now) {
		if (!DuringDay(now)) return false;
		using var db = new ActivityStore(state);
		long last = db.Get("last-share");
		var seconds = now.ToUnixTimeSeconds();
		if (seconds - db.Get("last-chat") < 600 || seconds < db.Get("quiet-until") || last > db.Get("owner-chat") ||
			DateTimeOffset.FromUnixTimeSeconds(last).ToOffset(now.Offset).Date == now.Date) return false;
		db.Set("last-share", seconds);
		return true;
	}

	// 监听接话到期时间，并在合适的时段提交探索事件。
	public async Task ListenAsync(Func<Observation, Task> accept, CancellationToken stop) {
		using var db = new ActivityStore(state);
		while (!stop.IsCancellationRequested) {
			var now = DateTimeOffset.Now;
			if (db.Continuation() is {} pending && pending.Due <= now.ToUnixTimeSeconds()) {
				if (now.ToUnixTimeSeconds() - pending.Due < 25 && DuringDay(now) && now.ToUnixTimeSeconds() >= db.Get("quiet-until")) {
					var target = Guid.TryParseExact(pending.Id,"N",out _) ? new Address("local-chat","owner") : Owner;
					await accept(new Observation("after-" + pending.Id, new Address("chat-followup",target.Conversation), target, now,
						JsonSerializer.SerializeToElement(new { trigger=pending.Id, instruction="刚才交流的一次短暂停顿。确实有新念头才接一句；否则静默结束。不能由此再安排接话。" })) { Principal="mio", Permission=1 });
				}
				db.ForgetContinuation(pending.Id);
			}
			int day = now.Year * 10000 + now.Month * 100 + now.Day;
			if (db.Get("day") != day) {
				int half = (end_hour - start_hour) * 30;
				long midnight = new DateTimeOffset(now.Date, now.Offset).ToUnixTimeSeconds();
				db.Set("first", midnight + 60L * (start_hour * 60 + Random.Shared.Next(half)));
				db.Set("second", midnight + 60L * (start_hour * 60 + half + Random.Shared.Next(half)));
				db.Set("day", day);
			}
			foreach (var slot in new[]{"first","second"}) {
				long due = db.Get(slot);
				if (due == 0 || due > now.ToUnixTimeSeconds()) continue;
				var source = new Address(Name, "self");
				var item = new Observation($"{day}-{slot}", source, new Address("local-chat","owner"), DateTimeOffset.FromUnixTimeSeconds(due),
					JsonSerializer.SerializeToElement(new { purpose="personal", instruction="自由活动。可接续自己的问题、查看作品、发现新疑问或安静结束。值得分享时调用 send_message，做完后调用 finish。" })) { Principal="mio", Permission=1 };
				if (CanExplore(now, item)) await accept(item);
				db.Set(slot, 0);
			}
			await Task.Delay(TimeSpan.FromSeconds(3), stop);
		}
	}
}

