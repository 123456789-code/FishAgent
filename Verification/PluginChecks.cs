using System.Text.Json;
using FishAgent;

namespace FishVerification;

// 验证 QQ 附件和定时唤醒工具。
internal static class PluginChecks {
	// 检查定时工具接受的时间格式和参数。
	private static async Task VerifyWakeInputsAsync(QqComponent qq) {
		var now = DateTimeOffset.Parse("2026-11-13T12:35:00Z");
		foreach (var at in new[]{"2026-11-13T12:45:00Z","2026-11-13T20:45:00+08:00","2026-11-13 20:45:00","2026-11-13 20:45","10m"}) {
			var parsed = SchedulerPlugin.ParseTime(JsonSerializer.SerializeToElement(new{at}),now);
			if (parsed != now.AddMinutes(10)) throw new Exception("Wrong scheduled instant: " + at);
		}
		// 通过 QQ 组件调用定时工具并读取结果。
		async Task<JsonElement> Call(object args) => JsonSerializer.SerializeToElement(await qq.HandleAsync("qq_wake",JsonSerializer.SerializeToElement(args),default));
		foreach (var id in new[]{"休息提醒","../not-a-filename",Guid.NewGuid().ToString()}) {
			var scheduled = await Call(new{id,at="10m",topic="first"});
			var updated = await Call(new{id,at="20m",topic="second"});
			if (scheduled.GetProperty("id").GetString()!=id || updated.GetProperty("at").GetDateTimeOffset()<=scheduled.GetProperty("at").GetDateTimeOffset()) throw new Exception("Bad update receipt");
			if (!(await Call(new{id,cancel=true})).GetProperty("existed").GetBoolean() || (await Call(new{id,cancel=true})).GetProperty("existed").GetBoolean()) throw new Exception("Bad cancel receipt");
		}
		var automatic = await Call(new{at="1h",topic="generated"});
		await Call(new{id=automatic.GetProperty("id").GetString(),cancel=true});
		foreach(var sample in new (object Args,string Field)[]{(new{cancel=true},"id"),(new{at="bad",topic="t"},"at"),(new{at="10m"},"topic"),(new{at="0m",topic="t"},"at")}) {
			try {await Call(sample.Args);throw new Exception("Invalid input accepted");}
			catch(ArgumentException err) when(err.Message.Contains(sample.Field)) {}
		}
	}

	// 验证附件保存、计划持久化和唤醒投递。
	internal static async Task VerifyAsync(string scratch) {
		var root=Directory.CreateDirectory(Path.Combine(scratch,"domain")).FullName;
		var cache=Directory.CreateDirectory(Path.Combine(scratch,"cache")).FullName;
		var cache_file=Path.Combine(cache,"fixture.bytes");
		await File.WriteAllBytesAsync(cache_file,[0,1,2,255]);
		foreach(var kind in new[]{"image","file"}) {
			var seen=0;
			var message=JsonSerializer.SerializeToElement(new{message=new object[]{new{type="text",data=new{text="注释"}},new{type=kind,data=new{file_id="fixture-12345"}}}});
			Task<JsonElement> Call(string action,object args,CancellationToken stop) {
				if(action!=(kind=="image"?"get_image":"get_file") || !JsonSerializer.Serialize(args).Contains("fixture-12345")) throw new Exception("Wrong QQ fetch");
				seen++;return Task.FromResult(JsonSerializer.SerializeToElement(new{file=cache_file}));
			}
			await QqMediaPlugin.SaveAsync(message,1,kind,root,[cache],Call,default);
			if(seen!=1 || !(await File.ReadAllBytesAsync(Path.Combine(root,kind))).SequenceEqual(new byte[]{0,1,2,255})) throw new Exception("Wrong saved bytes");
			try { await QqMediaPlugin.SaveAsync(message,1,kind,root,[cache],Call,default); throw new Exception("Overwrite accepted"); } catch(IOException) {}
			try { await QqMediaPlugin.SaveAsync(message,1,@"..\bad",root,[cache],Call,default); throw new Exception("Traversal accepted"); } catch(ArgumentException) {}
			try { await QqMediaPlugin.SaveAsync(message,1,kind+"-outside",root,[root],Call,default);throw new Exception("Foreign cache accepted"); } catch(IOException) {}
		}
		if(!QqMediaPlugin.ApprovedUrl("https://gchat.qpic.cn/resource") || QqMediaPlugin.ApprovedUrl("https://qq.com.invalid/path") || QqMediaPlugin.ApprovedUrl("http://127.0.0.1/image")) throw new Exception("Unexpected CDN policy");
		var channel=new NapCat(new Uri("ws://127.0.0.1:7777"),"fixture","111","222");
		var qq=new QqComponent(channel,scratch,root){Plugins=new(){Scheduler=false,QqMedia=false}};
		foreach(var tool in new[]{"qq_wake","qq_save_file","qq_save_media"}) {
			try {await qq.HandleAsync(tool,JsonSerializer.SerializeToElement(new{}),default);throw new Exception("Disabled call accepted");}
			catch(InvalidOperationException ex) when(ex.Message=="Plugin disabled.") {}
		}
		var id=Guid.NewGuid();
		await VerifyWakeInputsAsync(new QqComponent(channel,scratch,root));
		var active = new QqComponent(channel,scratch,root){Owner="111"};
		var eventFile = Path.Combine(scratch,"memory-event.json");
		foreach (var origin in new[]{new Address("local-chat","owner"),new Address("napcat","private:111")}) {
			var eventKey = JsonSerializer.Serialize(new[]{origin.Module,origin.Conversation,"123"});
			await Disk.WriteAsync(eventFile,eventKey);
			var taskId = Guid.NewGuid();
			await active.HandleAsync("qq_wake",JsonSerializer.SerializeToElement(new{id=taskId,at="10m",topic="fixture",purpose="reminder"}),default);
			var stored = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(scratch,"wakeups",taskId+".json")));
			if(stored.RootElement.GetProperty("Target").Deserialize<Address>()!=origin) throw new Exception("Wrong active reminder destination");
			await active.HandleAsync("qq_wake",JsonSerializer.SerializeToElement(new{id=taskId,cancel=true}),default);
			stored.Dispose();
		}
		File.Delete(eventFile);
		var scheduler=qq.Scheduler;
		await scheduler.ScheduleAsync(JsonSerializer.SerializeToElement(new{id,at=DateTimeOffset.UtcNow.AddMilliseconds(200),topic="fixture"}),default);
		using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(5));
		scheduler.Enabled=()=>false;
		var broker=scheduler.ListenAsync(_=>throw new Exception("Disabled scheduler fired"),stop.Token);
		await Task.Delay(350);
		var file=Path.Combine(scratch,"wakeups",$"{id:D}.json");
		if(!File.Exists(file)) throw new Exception("Disabled plan drained");
		await File.WriteAllTextAsync(file,JsonSerializer.Serialize(new{Id=id,At=DateTimeOffset.UtcNow.AddSeconds(-1),Topic="legacy",Revision=Guid.NewGuid()}));
		await stop.CancelAsync();try{await broker;} catch(OperationCanceledException){}
		using var enabled=new CancellationTokenSource(TimeSpan.FromSeconds(2));
		scheduler.Enabled=()=>true;
		var fired=0;
		try { await scheduler.ListenAsync(e=>{if(e.Source.Conversation==id.ToString() && e.ReplyTo==new Address("local-chat","owner")) fired++; enabled.Cancel();return Task.CompletedTask;},enabled.Token); } catch(OperationCanceledException){}
		if(fired!=1 || File.Exists(file)) throw new Exception("Overdue plan not drained once");
		Console.WriteLine("PASS: plugin gates, paused/resumed scheduling, QQ image/file bytes, cache boundaries and overwrite protection.");
	}
}
