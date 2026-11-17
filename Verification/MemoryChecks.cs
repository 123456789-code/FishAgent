using System.Text;
using System.Text.Json;
using FishAgent;

namespace FishVerification;

// 验证记忆库的版本、召回及清理行为。
internal static class MemoryChecks {
	// 为记忆有效期测试提供可调时钟。
	private sealed class TestClock : TimeProvider {
		public DateTimeOffset Time { get; set; } = DateTimeOffset.UtcNow.AddYears(-2);
		// 返回测试设定的时间。
		public override DateTimeOffset GetUtcNow() => Time;
	}

	// 在隔离数据库中执行记忆和人格回归检查。
	internal static void Verify(string state) {
		var clock = new TestClock();
		using (var db = new MemoryStore(state,clock)) {
			// 构造带来源关系的记忆变更。
			object Record(string id, string tier, string body, int expected = 0, string[]? parents = null) =>
				new { id,tier,body,expected,action="write",subject="音乐项目",kind="owner",derived_from=parents ?? [] };
			// 以同一测试事件提交一批变更。
			string Submit(string op, params object[] items) => db.Commit("fixture-event",op,JsonSerializer.SerializeToElement(items));
			// 在记忆断言失败时中止验证。
			void Check(bool pass) { if (!pass) throw new InvalidDataException("Memory regression"); }
			Check(db.Search("音乐",3,400)=="");
			var first = Record("format","permanent","已经决定拍视频");
			var receipt = Submit("op1",first);
			Check(receipt==Submit("op1",first));
			var initial_time = clock.Time;
			clock.Time = clock.Time.AddDays(1);
			Submit("op2",Record("format","permanent","改成图文栏目",1),Record("desk","working","试听校对"));
			Check(db.Search("视频",3,400)=="" && db.Search("视频",3,400,initial_time.ToUnixTimeSeconds()).Contains("拍视频"));
			Check(db.Search("图文",3,400).Contains("图文栏目"));
			try { Submit("bad",Record("rolledback","long","不应保留"),Record("format","long","错误版本",0)); throw new Exception("Expected conflict"); }
			catch (InvalidOperationException) { Check(db.Search("不应保留",3,400)==""); }
			clock.Time=clock.Time.AddYears(1);
			Check(db.Search("试听",3,400)=="" && db.Search("图文",3,400).Length>0);
			Submit("derived",Record("suggest","long","图文备选主题",0,["format"]));
			Submit("long",Record("wordy","long",string.Concat(Enumerable.Repeat("长段测试",250))));
			Check(Encoding.UTF8.GetByteCount(db.Search("测试",3,400))<=400);
			Submit("forget",new{id="format",expected=2,action="block"});
			Check(File.Exists(db.ResetFile) && db.Search("图文",3,400)=="" && JsonSerializer.Serialize(db.Open("format",true))=="[]" && db.Suppressed("suggest"));
			Submit("purge",new{id="format",expected=3,action="purge"});
			db.Commit("private","seed",JsonSerializer.SerializeToElement(new[]{new{id="persona",action="patch",expected=0,body="喜欢听歌",reason="本人初稿"}}),true,true);
			db.Commit("event","grow",JsonSerializer.SerializeToElement(new[]{new{id="persona",action="patch",expected=1,find="听歌",body="分析节奏",reason="实际试听"}}),persona_only:true);
			Check(db.Persona()=="喜欢分析节奏");
		}
		using var resumed = new MemoryStore(state,clock);
		if (resumed.Persona()!="喜欢分析节奏" || !resumed.Suppressed("format") || resumed.Search("图文",3,400)!="") throw new Exception("Restart regression");
		Console.WriteLine("PASS: explicit writes, idempotency, atomic conflict, revision history, Chinese recall, expiry, permanence, recall budget, derived suppression, purge, persona and restart.");
	}
}
