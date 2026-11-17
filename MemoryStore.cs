using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static FishAgent.Sqlite;

namespace FishAgent;

// 管理带版本、来源关系和有效期的记忆及人格记录。
internal sealed class MemoryStore : IDisposable {
	internal const int PersonaLimit = 16384;
	private readonly Sqlite Db;
	private readonly string State;
	internal readonly TimeProvider Clock;
	internal static readonly JsonSerializerOptions JSON = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
	internal string ResetFile => Path.Combine(State, "memory-reset.pending");
	internal string EventFile => Path.Combine(State, "memory-event.json");
	private long Now => Clock.GetUtcNow().ToUnixTimeSeconds();

	// 初始化记忆库所需的数据表和索引。
	internal MemoryStore(string state, TimeProvider? clock = null) {
		State = state;
		Clock = clock ?? TimeProvider.System;
		var folder = Directory.CreateDirectory(Path.Combine(state, "memory-service"));
		Db = new Sqlite(Path.Combine(folder.FullName, "memory.sqlite"));
		Db.Query("""
			CREATE TABLE IF NOT EXISTS records(id TEXT, rev INTEGER, subject TEXT, body TEXT, kind TEXT, tier TEXT, source TEXT, from_at INTEGER, end_at INTEGER, saved INTEGER, state TEXT, PRIMARY KEY(id,rev));
			CREATE TABLE IF NOT EXISTS terms(term TEXT,id TEXT,rev INTEGER,tf INTEGER, PRIMARY KEY(term,id,rev));
			CREATE TABLE IF NOT EXISTS receipts(event TEXT,op TEXT,digest TEXT,result TEXT,PRIMARY KEY(event,op));
			CREATE TABLE IF NOT EXISTS deps(child TEXT,parent TEXT,PRIMARY KEY(child,parent));
			CREATE TABLE IF NOT EXISTS persona_reasons(rev INTEGER PRIMARY KEY,reason TEXT);
			CREATE VIEW IF NOT EXISTS latest AS SELECT r.* FROM records r WHERE r.rev=(SELECT max(v.rev) FROM records v WHERE v.id=r.id);
			""");
	}

	// 读取指定的字符串字段并限制长度。
	internal static string Field(JsonElement args, string key, int max, string? fallback = null) {
		var text = args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : fallback;
		if (string.IsNullOrWhiteSpace(text) || text.Length > max || text.Contains('\0')) throw new ArgumentException($"Invalid {key}");
		return text;
	}

	// 将文本拆成可用于匹配的检索词。
	private static IEnumerable<string> Terms(string text) {
		foreach (Match match in Regex.Matches(text.ToLowerInvariant(), @"[\u3400-\u9fff]+|[\p{L}\p{Nd}]+")) {
			var word = match.Value;
			if (word[0] is >= '\u3400' and <= '\u9fff' && word.Length > 1) {
				for (var i = 1; i < word.Length; i++) yield return word.Substring(i - 1, 2);
			} else yield return word;
		}
	}

	// 在 UTF-8 字节预算内截取文本。
	private static string Clip(string text, int max_bytes) {
		var count = 0;
		var result = new StringBuilder();
		foreach (var rune in text.EnumerateRunes()) {
			if ((count += rune.Utf8SequenceLength) > max_bytes) break;
			result.Append(rune);
		}
		return result.ToString();
	}

	// 将日期字段转换为时间戳，缺失时使用默认值。
	private static long Date(JsonElement data, string key, long fallback) =>
		data.TryGetProperty(key, out _) ? DateTimeOffset.Parse(Field(data, key, 64), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal).ToUnixTimeSeconds() : fallback;

	// 按关键词和有效时间检索记忆，并控制输出大小。
	internal string Search(string query, int limit, int bytes, long? as_of = null) {
		var at = as_of ?? Now;
		var terms = Terms(query).Distinct().Take(96).Select(Literal).ToArray();
		if (terms.Length == 0) return "";
		var term_list = string.Join(",", terms);
		var rows = Db.Query($"""
			WITH versions AS (SELECT id,max(rev) rev FROM records WHERE from_at<={at} GROUP BY id),
			eligible AS (SELECT r.* FROM records r JOIN versions USING(id,rev) JOIN latest l ON r.id=l.id
				WHERE l.state='active' AND r.state='active' AND (r.end_at=0 OR r.end_at>{at})),
			tokens AS (SELECT t.* FROM terms t JOIN eligible USING(id,rev)),
			docs AS (SELECT id,sum(tf) len FROM tokens GROUP BY id),
			df AS (SELECT term,count(*) n FROM tokens WHERE term IN ({term_list}) GROUP BY term)
			SELECT r.id,r.rev,r.subject,r.body,r.kind,r.tier,r.saved,t.tf,df.n,d.len,(SELECT count(*) FROM docs) total,(SELECT avg(len) FROM docs) avglen
			FROM tokens t JOIN df ON df.term=t.term JOIN docs d ON d.id=t.id JOIN eligible r ON r.id=t.id
			""");
		double Score(Dictionary<string,string> row) {
			double Num(string key) => double.Parse(row[key], System.Globalization.CultureInfo.InvariantCulture);
			var freq = Num("tf");
			var bm25 = Math.Log(1 + (Num("total") - Num("n") + .5) / (Num("n") + .5)) * freq * 2.2 / (freq + 1.2 * (.25 + .75 * Num("len") / Num("avglen")));
			var days = Math.Max(0, Now - Num("saved")) / 86400;
			return bm25 * (row["tier"] == "long" ? .75 + .25 / (1 + days / 90) : 1);
		}
		var hits = rows.GroupBy(row => row["id"]).OrderByDescending(group => group.Sum(Score)).ThenBy(group => group.Key);
		var result = new StringBuilder();
		foreach (var hit in hits.Take(Math.Clamp(limit, 1, 8))) {
			var row = hit.First();
			var line = $"{row["id"]}@{row["rev"]} {row["kind"]} {row["subject"]}: {Clip(row["body"], bytes / limit)}\n";
			result.Append(line);
		}
		return Clip(result.ToString(), bytes);
	}

	// 读取指定记忆的当前版本或分页历史。
	internal object Open(string id, bool history, int before = int.MaxValue) {
		if (Suppressed(id)) return Array.Empty<object>();
		var filter = history ? "" : $"AND state='active' AND from_at<={Now} AND (end_at=0 OR end_at>{Now})";
		var rows = Db.Query($"SELECT * FROM {(history ? "records" : "latest")} WHERE id={Literal(id)} AND rev<{before} {filter} ORDER BY rev DESC LIMIT 1");
		if (id == "persona" && rows.Count > 0) rows[0]["reason"] = Db.Query($"SELECT reason FROM persona_reasons WHERE rev={int.Parse(rows[0]["rev"])}").FirstOrDefault()?.GetValueOrDefault("reason") ?? "";
		return rows;
	}

	// 检查记录是否已被屏蔽或清除。
	internal bool Suppressed(string id) => Db.Query($"SELECT 1 FROM latest WHERE id={Literal(id)} AND state IN ('blocked','purged')").Count > 0;
	// 读取人格记录的最新修订号。
	internal int PersonaRevision() => int.Parse(Db.Query("SELECT coalesce(max(rev),0) AS v FROM records WHERE id='persona'")[0]["v"]);

	// 读取当前生效的人格正文。
	internal string Persona() {
		return Db.Query("SELECT body FROM latest WHERE id='persona' AND state='active'").FirstOrDefault()?.GetValueOrDefault("body") ?? "";
	}

	// 在事务中提交一批修改，对重复操作返回已有回执。
	internal string Commit(string source, string op, JsonElement changes, bool seed = false, bool persona_only = false) {
		if (op.Length is < 1 or > 100 || changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() is < 1 or > 8) throw new ArgumentException("Invalid batch");
		var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(changes.GetRawText())));
		Db.Query("BEGIN IMMEDIATE");
		try {
			var prior = Db.Query($"SELECT digest,result FROM receipts WHERE event={Literal(source)} AND op={Literal(op)}").SingleOrDefault();
			if (prior != null) {
				if (prior["digest"] != digest) throw new InvalidOperationException("Operation ID already used with different content.");
				Db.Query("COMMIT");
				return prior["result"];
			}
			var results = new List<object>();
			foreach (var change in changes.EnumerateArray()) results.Add(Apply(change, source, seed, persona_only));
			var result = JsonSerializer.Serialize(results);
			Db.Query($"INSERT INTO receipts VALUES({Literal(source)},{Literal(op)},{Literal(digest)},{Literal(result)}); COMMIT");
			return result;
		} catch {
			Db.Query("ROLLBACK");
			throw;
		}
	}

	// 校验版本和来源约束，将单项变更写入记忆库。
	private object Apply(JsonElement change, string source, bool seed, bool persona_only) {
		var id = Field(change, "id", 72);
		if (!Regex.IsMatch(id, @"\A[a-zA-Z0-9_-]+\z") || (id == "persona") != persona_only) throw new ArgumentException("Invalid record ID");
		var action = Field(change, "action", 12);
		var old = Db.Query($"SELECT * FROM latest WHERE id={Literal(id)}").SingleOrDefault();
		var revision = old == null ? 0 : int.Parse(old["rev"]);
		if (change.GetProperty("expected").GetInt32() != revision) throw new InvalidOperationException($"Expected current revision {revision}");
		if (!(seed && persona_only) && (old?.GetValueOrDefault("state") == "purged" || (old?.GetValueOrDefault("state") == "blocked" && action != "purge"))) throw new InvalidOperationException("Suppressed ID");
		var next = revision + 1;
		if (action is "block" or "purge") {
			if (old == null || persona_only) throw new InvalidOperationException("Unknown ID or persona");
			// A crash between the barrier and commit may reset one extra session; it cannot restore stale context.
			File.WriteAllText(ResetFile, id);
			var affected = Db.Query($"WITH RECURSIVE affected(id) AS (SELECT {Literal(id)} UNION SELECT child FROM deps JOIN affected ON deps.parent=affected.id) SELECT r.id,r.rev FROM latest r JOIN affected ON affected.id=r.id");
			foreach (var row in affected) {
				var key = Literal(row["id"]);
				Db.Query($"DELETE FROM terms WHERE id={key}");
				if (action == "purge") Db.Query($"DELETE FROM records WHERE id={key}");
				if (row["id"] == "persona" && action == "purge") Db.Query("DELETE FROM persona_reasons");
				Db.Query($"INSERT INTO records VALUES({key},{int.Parse(row["rev"])+1},'','','','','',{Now},0,{Now},'{(action == "purge" ? "purged" : "blocked")}')");
			}
			return new { id, revision = next, action, affected = affected.Count, scope = "memory store; context rotation pending; external logs and backups retained" };
		}
		var body = Field(change, "body", persona_only ? PersonaLimit : 1200);
		var reason = persona_only ? Field(change,"reason",240) : "";
		if (persona_only) {
			if (action != "patch" || (old == null && !seed)) throw new InvalidOperationException("Owner must initialize persona first.");
			if (old != null && !seed) {
				var find = Field(change, "find", PersonaLimit);
				var original = old["body"];
				var at = original.IndexOf(find, StringComparison.Ordinal);
				if (at < 0 || at != original.LastIndexOf(find, StringComparison.Ordinal)) throw new InvalidOperationException("Patch target must match exactly once.");
				body = original[..at] + body + original[(at + find.Length)..];
				if (body.Length > PersonaLimit) throw new ArgumentException($"Persona exceeds {PersonaLimit} characters.");
			}
		} else if (action != "write") throw new ArgumentException("Unknown action");
		var tier = persona_only ? "permanent" : Field(change, "tier", 12);
		if (tier is not ("working" or "long" or "permanent")) throw new ArgumentException("Invalid tier");
		var kind = persona_only ? "self" : Field(change, "kind", 16);
		if (kind is not ("owner" or "observed" or "reported" or "feeling" or "inferred" or "self")) throw new ArgumentException("Invalid kind");
		var subject = persona_only ? "Fish" : Field(change, "subject", 64);
		var from = Date(change, "from", Now);
		var end = Date(change, "until", tier == "working" ? Now + 604800 : 0);
		if (end != 0 && end <= from) throw new ArgumentException("Invalid validity interval");
		if (old != null) Db.Query($"WITH RECURSIVE downstream(id) AS (SELECT child FROM deps WHERE parent={Literal(id)} UNION SELECT d.child FROM deps d JOIN downstream s ON d.parent=s.id) UPDATE records SET state='stale' WHERE state='active' AND id IN downstream AND id<>{Literal(id)} AND (id,rev) IN (SELECT id,max(rev) FROM records GROUP BY id)");
		if (change.TryGetProperty("derived_from", out var parents)) {
			if (parents.ValueKind != JsonValueKind.Array || parents.GetArrayLength() > 8) throw new ArgumentException("Invalid dependencies");
			foreach (var parent in parents.EnumerateArray()) {
				var key = parent.GetString() ?? "";
				if (key == id || Db.Query($"SELECT 1 FROM latest WHERE id={Literal(key)} AND state='active'").Count == 0) throw new ArgumentException("Missing or suppressed parent");
				Db.Query($"INSERT OR IGNORE INTO deps VALUES({Literal(id)},{Literal(key)})");
			}
		}
		Db.Query($"INSERT INTO records VALUES({Literal(id)},{next},{Literal(subject)},{Literal(body)},{Literal(kind)},{Literal(tier)},{Literal(source)},{from},{end},{Now},'active')");
		if (persona_only) {
			Db.Query("CREATE TABLE IF NOT EXISTS persona_reasons(rev INTEGER PRIMARY KEY,reason TEXT)");
			Db.Query($"INSERT INTO persona_reasons VALUES({next},{Literal(reason)})");
		} else {
			foreach (var group in Terms($"{subject} {subject} {body}").GroupBy(t => t)) {
				Db.Query($"INSERT INTO terms VALUES({Literal(group.Key)},{Literal(id)},{next},{group.Count()})");
			}
		}
		return new { id, revision = next, action };
	}

	// 关闭记忆数据库。
	public void Dispose() => Db.Dispose();
}
