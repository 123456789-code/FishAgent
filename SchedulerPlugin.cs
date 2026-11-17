using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FishAgent;

// 将定时计划保存到磁盘，到期时提交唤醒事件。
internal sealed class SchedulerPlugin(string state) : IInput {
	public string Name => "qq-wakeup";
	internal Func<bool>? Enabled { get; set; }
	private readonly string Plans = Path.Combine(state, "wakeups");
	private readonly SemaphoreSlim PlanLock = new(1);
	// 保存计划的到期时间、话题、版本和回复目标。
	private sealed record Wake(string Id, DateTimeOffset At, string Topic, Guid Revision, string? Purpose = null, string? Scope = null, Address? Target = null,int Permission=5,string Principal="unknown");

	// 根据工具参数创建、修改或取消唤醒计划。
	internal async Task<object> ScheduleAsync(JsonElement args, CancellationToken stop, string? scope = null, Address? target = null,int permission=5,string principal="unknown") {
		if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("qq_wake 参数须为对象。");
		var cancel = false;
		if (args.TryGetProperty("cancel", out var flag)) {
			if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("cancel 须为布尔值 true 或 false。");
			cancel = flag.GetBoolean();
		}

		string id;
		if (args.TryGetProperty("id", out var field)) {
			id = field.ValueKind == JsonValueKind.String ? field.GetString()!.Trim() : "";
			if (id.Length is 0 or > 128 || id.Any(char.IsControl)) throw new ArgumentException("id 须为 1 至 128 个字符的任务名或 UUID。");
		} else if (cancel) {
			throw new ArgumentException("取消时必须提供 id，可使用创建回执中的 id。");
		} else {
			id = Guid.NewGuid().ToString("D");
		}

		string key;
		if (Guid.TryParse(id, out var uuid)) {
			id = uuid.ToString("D");
			key = id;
		} else {
			key = "named-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
		}
		var file = Path.Combine(Plans, key + ".json");
		await PlanLock.WaitAsync(stop);
		try {
			if (cancel) {
				var existed = File.Exists(file);
				if (existed) File.Delete(file);
				return new { cancelled = id, existed };
			}
			var at = ParseTime(args, DateTimeOffset.UtcNow);
			if (!args.TryGetProperty("topic", out var topic_field) || topic_field.ValueKind != JsonValueKind.String ||
				string.IsNullOrWhiteSpace(topic_field.GetString()) || topic_field.GetString()!.Length > 2000)
				throw new ArgumentException("topic 须为 1 至 2000 个字符的提醒内容。");
			Directory.CreateDirectory(Plans);
			var purpose = args.TryGetProperty("purpose", out var intent) ? intent.GetString() : null;
			if (purpose is not (null or "reminder" or "personal")) throw new ArgumentException("Invalid purpose");
			await Disk.WriteAsync(file, new Wake(id, at, topic_field.GetString()!, Guid.NewGuid(), purpose, scope,target,permission,principal), stop);
			return new { id, at };
		} finally {
			PlanLock.Release();
		}
	}

	// 将绝对或相对时间参数解析为唤醒时刻。
	internal static DateTimeOffset ParseTime(JsonElement args, DateTimeOffset now) {
		const string hint = "at 须为 ISO 8601 时间、北京时间 yyyy-MM-dd HH:mm[:ss]，或相对时长（如 10m、2h）。";
		if (!args.TryGetProperty("at", out var field) || field.ValueKind != JsonValueKind.String) throw new ArgumentException(hint);
		var text = field.GetString()!.Trim();
		if (text.Length is 0 or > 64) throw new ArgumentException(hint);
		var delay = Regex.Match(text, @"\A([0-9]+)([smhd])\z", RegexOptions.CultureInvariant);
		DateTimeOffset at;
		if (delay.Success) {
			var seconds = delay.Groups[2].Value switch { "m" => 60, "h" => 3600, "d" => 86400, _ => 1 };
			if (!long.TryParse(delay.Groups[1].Value, CultureInfo.InvariantCulture, out var units) ||
				units > (DateTimeOffset.MaxValue.UtcTicks - now.UtcTicks) / TimeSpan.TicksPerSecond / seconds)
				throw new ArgumentException("at 的相对时长过大。");
			at = now.ToUniversalTime().AddTicks(units * seconds * TimeSpan.TicksPerSecond);
		} else if (DateTime.TryParseExact(text, ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss"],
			CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) {
			at = new DateTimeOffset(local, TimeSpan.FromHours(8));
		} else if (!Regex.IsMatch(text, @"(?:Z|[+-][0-9]{2}:[0-9]{2})\z") || !field.TryGetDateTimeOffset(out at)) {
			throw new ArgumentException(hint);
		}
		if (at <= now) throw new ArgumentException("at 必须晚于当前时间。尚未安排提醒。");
		return at;
	}

	// 轮询到期计划并提交对应的唤醒事件。
	public async Task ListenAsync(Func<Observation,Task> accept,CancellationToken stop) {
		while (!stop.IsCancellationRequested) {
			if (Enabled?.Invoke()!=false && Directory.Exists(Plans)) foreach (var file in Directory.GetFiles(Plans,"*.json")) {
				await PlanLock.WaitAsync(stop);
				try {
					if (Enabled?.Invoke()==false || !File.Exists(file)) continue;
					Wake? plan;
					try { plan=JsonSerializer.Deserialize<Wake>(await File.ReadAllTextAsync(file,stop)); }
					catch (JsonException) { plan=null; }
					if (plan==null || string.IsNullOrWhiteSpace(plan.Topic) || plan.Revision==Guid.Empty) {
						File.Move(file,file+"."+Guid.NewGuid().ToString("N")+".invalid");
						Console.Error.WriteLine("Invalid wakeup saved for review.");
						continue;
					}
					if (plan.At>DateTimeOffset.UtcNow) continue;
					var source=new Address(Name,plan.Id);
					var target = plan.Target ?? (plan.Scope is {} scope ? new Address("napcat",scope) : new Address("local-chat","owner"));
					await accept(new Observation(plan.Revision.ToString(),source,target,plan.At,JsonSerializer.SerializeToElement(new {topic=plan.Topic,scheduled=plan.At,purpose=plan.Purpose ?? "reminder",privateScope=plan.Scope})) { Permission=plan.Permission, Principal=plan.Principal });
					File.Delete(file);
				} finally {PlanLock.Release();}
			}
			await Task.Delay(5000,stop);
		}
	}

}
