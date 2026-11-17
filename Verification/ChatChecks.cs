using System.Collections.Concurrent;
using System.Text.Json;
using FishAgent;

namespace FishVerification;

// 验证自然对话、活动便签及回复被打断时的行为。
internal static class ChatChecks {
	// 模拟可控制的代理和输出通道。
	private sealed class Harness : IAgent, IOutput {
		internal Func<Observation, Task<Decision>> Decide { get; set; } = _ => Task.FromResult(new Decision(null));
		internal ConcurrentQueue<string> Sent { get; } = new();
		internal Func<Task>? AfterSend { get; set; }
		public string Name => "napcat";
		// 委托给当前用例指定的决策函数。
		public Task<Decision> DecideAsync(Observation item, string? context, CancellationToken stop) => Decide(item).WaitAsync(stop);
		// 记录已发送文字并触发用例中的后续动作。
		public async Task SendAsync(Address address, string text, CancellationToken stop) {
			Sent.Enqueue(text);
			if (AfterSend != null) await AfterSend();
		}
	}

	// 为便签过期测试提供可调时钟。
	private sealed class Clock : TimeProvider {
		internal DateTimeOffset Time = DateTimeOffset.UtcNow;
		// 返回测试指定的 UTC 时刻。
		public override DateTimeOffset GetUtcNow() => Time;
	}

	// 检查便签作用域、延迟接话及连发消息的处理。
	internal static async Task RunAsync(string scratch) {
		var state = Directory.CreateDirectory(Path.Combine(scratch,"turns")).FullName;
		var clock = new Clock();
		using (var first = new ActivityStore(state,clock)) {
			first.Write("private:1","note","下一步看表注");
			first.Write("private:1","idea1","如果换音效，判断还一样吗？");
		}
		using (var reopened = new ActivityStore(state,clock)) {
			if (!reopened.Read("private:1").Contains("表注") || reopened.Read("private:2")!="") throw new Exception("Note scope/restart");
			clock.Time = clock.Time.AddDays(3);
			if (reopened.Read("private:1").Contains("表注") || !reopened.Read("private:1").Contains("音效")) throw new Exception("Note expiration");
		}
		var activity = new Initiative(state,"1",0,24);
		var now = DateTimeOffset.Now;
		using(var prefs=new ActivityStore(state)) {
			prefs.Set("quiet-until",now.ToUnixTimeSeconds()+600);
			if(activity.ReserveShare(now)) throw new Exception("Shared during quiet time");
			prefs.Set("quiet-until",0);
			if(!activity.ReserveShare(now) || activity.ReserveShare(now)) throw new Exception("Daily sharing limit");
		}
		var addr=new Address("napcat","private:1");
		ConversationWindow.ConfirmReceipt(state,addr);
		var earlier=new Clock {Time=DateTimeOffset.UtcNow.AddSeconds(-18)};
		using (var cards=new ActivityStore(state,earlier)) cards.ScheduleContinuation("42");
		using (var tick=new CancellationTokenSource(TimeSpan.FromSeconds(3))) {
			var actual=new List<string>();
			try { await activity.ListenAsync(item=>{actual.Add(item.Id);tick.Cancel();return Task.CompletedTask;},tick.Token); }
			catch(OperationCanceledException){}
			if (!actual.Contains("after-42")) throw new Exception("Scheduled chat continuation missing");
		}
		// 构造指定编号和文字的 QQ 聊天事件。
		Observation Message(string id,string text) => new(id,addr,addr,DateTimeOffset.UtcNow,
			JsonSerializer.SerializeToElement(new{user_id=1,message=new[]{new{type="text",data=new{text}}}}));
		var modules=new Registry();
		var harness=new Harness();
		modules.RegisterOutput(harness);
		var runtime=new Runtime(modules,harness,Path.Combine(state,"journal"),null,true,null);
		var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var processed=new List<string>();
		harness.Decide=async item=>{
			processed.Add(item.Id);
			if(item.Id=="1") {
				var ids=item.Payload.GetProperty("messages").EnumerateArray().Select(m=>m.GetProperty("Id").GetString());
				if(!ids.SequenceEqual(new[]{"1","2","3"})) throw new Exception("Burst lost source/order");
				entered.SetResult();
				await resume.Task;
				return new Decision("过时的回答");
			}
			if(item.Id=="4"){
				if(ConversationWindow.Receipt(state,addr)!="") throw new Exception("Missing unsent receipt");
				return new Decision("第一句\n[[NEXT]]\n第二句（不该发）");
			}
			if(ConversationWindow.Receipt(state,addr)!="第一句") throw new Exception("Missing partial delivery receipt");
			return new Decision("纠正后的回答");
		};
		harness.AfterSend=async ()=>{
			if(harness.Sent.Count==1) await runtime.AcceptAsync(Message("5","再补充一点"));
		};
		using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(18));
		var loop=runtime.RunAsync(stop.Token);
		try{
			foreach(var id in new[]{"1","2","3","3"}) await runtime.AcceptAsync(Message(id,"连续发的 "+id));
			await entered.Task.WaitAsync(stop.Token);
			await runtime.AcceptAsync(Message("4","等等我说错了"));
			resume.SetResult();
			while(Directory.GetFiles(Path.Combine(state,"journal","completed")).Length!=5) {
				if(loop.IsCompleted) await loop;
				await Task.Delay(30,stop.Token);
			}
			if(!processed.SequenceEqual(new[]{"1","4","5"}) || !harness.Sent.SequenceEqual(new[]{"第一句","纠正后的回答"}))
				throw new Exception("Superseded reply or duplicate generation");
		}finally{
			await stop.CancelAsync();
			try{await loop;}catch(OperationCanceledException){}
		}
		Console.WriteLine("PASS: burst and duplicate, correction during inference, interruption between bubbles, sent receipts, note persistence/scope/expiry, quiet hours and sharing cap.");
	}
}

