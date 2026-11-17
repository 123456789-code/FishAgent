using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using FishAgent;

namespace FishVerification;

// 验证本机网页接口和待投递消息的恢复。
internal static class WebChecks {
	// 模拟正忙于保存的窗口线程：同步保存不能依赖投递回该线程的后续任务。
	private sealed class BusyWindowContext : SynchronizationContext {
		public override void Post(SendOrPostCallback callback,object? state) { }
	}

	private static async Task VerifyRootSetupAsync(string state) {
		await Task.Run(()=>{
			var previous=SynchronizationContext.Current;
			try {
				SynchronizationContext.SetSynchronizationContext(new BusyWindowContext());
				new AccessControl(state).SetAccount("root","fixture-root-password",0,true);
			} finally { SynchronizationContext.SetSynchronizationContext(previous); }
		}).WaitAsync(TimeSpan.FromSeconds(10));
		if(new AccessControl(state).Authenticate("root","fixture-root-password")?.Level!=0)
			throw new Exception("Root credentials were not persisted");
	}
	// 模拟恢复在线的 QQ 输出通道。
	private sealed class Reconnected : IOutput {
		public string Name => "napcat";
		internal int Deliveries;
		// 记录恢复后的投递次数并检查内容。
		public Task SendAsync(Address address,string text,CancellationToken stop) {
			if (text!="fixture reply") throw new Exception("Draft changed");
			Deliveries++;
			return Task.CompletedTask;
		}
	}
	// 模拟可计数的模型回合。
	private sealed class Echo : IAgent {
		internal int Calls;
		// 统计调用并返回固定回复。
		public Task<Decision> DecideAsync(Observation input,string? context,CancellationToken stop) {
			Calls++;
			return Task.FromResult(new Decision("fixture reply"));
		}
	}

	// 在独立端口验证登录、消息、控制接口和恢复流程。
	internal static async Task RunAsync(string scratch) {
		var state = Directory.CreateDirectory(Path.Combine(scratch,"web")).FullName;
		using var probe = new TcpListener(IPAddress.Loopback,0);
		probe.Start();
		var port = ((IPEndPoint)probe.LocalEndpoint).Port;
		probe.Stop();
		var status = new RuntimeStatus(state,()=>"未连接");
		var territory=Directory.CreateDirectory(Path.Combine(state,"uploads")).FullName;
		var config=Path.Combine(state,"settings.json");
		File.WriteAllText(config,JsonSerializer.Serialize(new Settings {DshExecutable="fixture",DshArguments=[],FilesystemNode="fixture",FilesystemServer="fixture",TerritoryRoot=territory,StateDirectory=state,NapCatEndpoint=new Uri("ws://127.0.0.1"),OwnerId="1",BotId="2"}));
		const string publicHost = "fish.example.test";
		var web = new WebChat(state,port,status,new AccessControl(state,config),territory,publicHost);
		web.Access.SetAccount("reader","fixture-reader-password",5);
		web.Access.SetAccount("observer","fixture-observer-password",3);
		web.Access.SetAccount("admin","fixture-admin-password",1);
		await VerifyRootSetupAsync(state);
		var kernelRequests=0;
		web.RestartKernel=_=>Task.FromResult(++kernelRequests==1);
		web.RestartHost=()=>true;
		var modules = new Registry();
		modules.RegisterInput(web);
		modules.RegisterOutput(new LocalChat(state));
		var echo = new Echo();
		var journal = Path.Combine(state,"journal");
		var runtime = new Runtime(modules,echo,journal);
		var address = new Address("napcat","private:1");
		await runtime.AcceptAsync(new("1",address,address,DateTimeOffset.UtcNow,JsonSerializer.SerializeToElement(new{text="fixture"})));
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(35));
		var host = runtime.RunAsync(stop.Token);
		using var http = new HttpClient(){BaseAddress=new Uri($"http://127.0.0.1:{port}/")};
		try {
			if (host.IsCompleted) await host;
			if ((await http.GetAsync("/api/history")).StatusCode != HttpStatusCode.Unauthorized) throw new Exception("Missing owner auth");
			if (!(await http.GetStringAsync("/")).Contains("本机对话")) throw new Exception("Missing UI");
			foreach(var asset in new[]{"markdown.js","vendor/katex/katex.min.js","vendor/markdown-it/markdown-it.min.js"}) {
				using var response=await http.GetAsync("/assets/"+asset);
				response.EnsureSuccessStatusCode();
				if(response.Content.Headers.ContentType?.MediaType!="text/javascript")throw new Exception("Invalid chat renderer resource");
			}
			var login = web.NewLoginLink();
			using (var remote = new HttpClient(new HttpClientHandler { UseCookies=false }) { BaseAddress=http.BaseAddress }) {
				remote.DefaultRequestHeaders.Host = "other.example.test";
				if ((await remote.GetAsync("/")).StatusCode!=HttpStatusCode.Forbidden) throw new Exception("Unexpected public host accepted");
				remote.DefaultRequestHeaders.Host = publicHost;
				(await remote.GetAsync("/")).EnsureSuccessStatusCode();
				if ((await remote.GetAsync(login)).StatusCode!=HttpStatusCode.Forbidden) throw new Exception("Tray ticket exposed remotely");
				var credentials = new {name="reader",password="fixture-reader-password"};
				remote.DefaultRequestHeaders.Add("Origin",http.BaseAddress.GetLeftPart(UriPartial.Authority));
				if ((await remote.PostAsJsonAsync("/api/login",credentials)).StatusCode!=HttpStatusCode.Forbidden) throw new Exception("Mismatched public origin accepted");
				remote.DefaultRequestHeaders.Remove("Origin");
				remote.DefaultRequestHeaders.Add("Origin","https://"+publicHost);
				using var result = await remote.PostAsJsonAsync("/api/login",credentials);
				result.EnsureSuccessStatusCode();
				if (!result.Headers.GetValues("Set-Cookie").Single().Split(';').Any(s=>s.Trim().Equals("secure",StringComparison.OrdinalIgnoreCase)))
					throw new Exception("Missing Secure on public session cookie");
			}
			using var page = await http.GetAsync(login);
			if(page.RequestMessage?.RequestUri?.AbsolutePath!="/" || !page.IsSuccessStatusCode) throw new Exception("Browser login redirect failed");
			if ((await http.GetAsync(login)).StatusCode!=HttpStatusCode.Unauthorized) throw new Exception("Login ticket reused");
			(await http.GetAsync("/api/status")).EnsureSuccessStatusCode();
			var imageBytes=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jH1kAAAAASUVORK5CYII=");
			var message = new {id=Guid.NewGuid(),text="中文\n换行",images=new[]{new {name="fixture.png",bytes=imageBytes}}};
			if ((await http.PostAsJsonAsync("/api/messages",message)).StatusCode!=HttpStatusCode.Forbidden) throw new Exception("Missing origin check");
			http.DefaultRequestHeaders.Add("Origin",http.BaseAddress.GetLeftPart(UriPartial.Authority));
			foreach(var target in new[]{"root","admin","@console"})
				if((await http.PostAsJsonAsync("/api/control/account-quotas",new{name=target,dailyLimit=0,shared=true})).StatusCode!=HttpStatusCode.Forbidden)throw new Exception("Peer or superior quota edit");
			(await http.PostAsJsonAsync("/api/control/account-quotas",new{name="reader",dailyLimit=0,shared=false})).EnsureSuccessStatusCode();
			if(AccessControl.ReadQuotas(state)["web:reader"]!=new AccessControl.AccountQuota(0,false))throw new Exception("Quota persistence");
			(await http.PostAsync("/api/restart/kernel",null)).EnsureSuccessStatusCode();
			if((await http.PostAsync("/api/restart/kernel",null)).StatusCode!=HttpStatusCode.Conflict) throw new Exception("Busy restart");
			(await http.PostAsync("/api/restart/host",null)).EnsureSuccessStatusCode();
			var invalid=await http.PostAsJsonAsync("/api/messages",new {id=Guid.NewGuid(),text="",images=new[]{new{name="bad.png",bytes=new byte[]{1,2}}}});
			if(invalid.StatusCode!=HttpStatusCode.BadRequest) throw new Exception("Invalid image accepted");
			for (var i=0;i<2;i++) (await http.PostAsJsonAsync("/api/messages",message)).EnsureSuccessStatusCode();
			while (true) {
				var data = await http.GetFromJsonAsync<JsonElement>("/api/history",stop.Token);
				var turns = data.GetProperty("turns");
				if (turns.GetArrayLength()==1 && turns[0].GetProperty("phase").GetString()=="done" &&
					data.GetProperty("pending").GetArrayLength()==1) {
					using var db = new Sqlite(Path.Combine(state,"messages.sqlite"));
					var row = db.Query("SELECT record,generated FROM messages WHERE local=1").Single();
					var savedTurn = JsonSerializer.Deserialize<Entry>(row["record"])!;
					var picture=turns[0].GetProperty("images")[0];
					if(!(await http.GetByteArrayAsync("/api/images/"+picture.GetProperty("key").GetString())).SequenceEqual(imageBytes)) throw new Exception("Image receipt mismatch");
					var parts=new List<object>();
					await LocalImages.AddPartsAsync(parts,savedTurn.Event,state,stop.Token);
					if(JsonSerializer.SerializeToElement(parts.Single()).GetProperty("data").GetString()!=Convert.ToBase64String(imageBytes)) throw new Exception("ACP image mismatch");
					if (ChatTurns.Text(savedTurn.Event)!=message.text || JsonSerializer.Deserialize<string>(row["generated"])!="fixture reply")
						throw new Exception("Incomplete SQLite transcript");
					var held = data.GetProperty("pending")[0];
					if (turns[0].GetProperty("reply").GetString()!="fixture reply" || held.GetProperty("phase").GetString()!="outbox" ||
						held.GetProperty("text").GetString()!="fixture reply" || echo.Calls!=2) throw new Exception("Wrong receipt or duplicate");
					break;
				}
				await Task.Delay(50,stop.Token);
			}
			foreach(var (name,level) in new[]{("reader",5),("observer",3),("root",0)}) {
				using var client=new HttpClient { BaseAddress=http.BaseAddress };
				client.DefaultRequestHeaders.Add("Origin",http.BaseAddress.GetLeftPart(UriPartial.Authority));
				(await client.PostAsJsonAsync("/api/login",new {name,password=$"fixture-{name}-password",level=0})).EnsureSuccessStatusCode();
				var me=await client.GetFromJsonAsync<JsonElement>("/api/me");
				if(me.GetProperty("level").GetInt32()!=level)throw new Exception("Client supplied permission accepted");
				if((await client.GetAsync("/api/status")).IsSuccessStatusCode!=(level<=3)) throw new Exception("Panel permission");
				if((await client.GetAsync("/api/settings")).IsSuccessStatusCode!=(level==0)) throw new Exception("Settings permission");
				if(level>1 && (await client.GetAsync("/api/control/logs?source=tray")).StatusCode!=HttpStatusCode.Forbidden)throw new Exception("Log permission");
				if(level>1 && (await client.PostAsJsonAsync("/api/control/scheduler",new{enabled=false})).StatusCode!=HttpStatusCode.Forbidden)throw new Exception("Scheduler permission");
				if(level!=0 && (await client.PostAsync("/api/restart/kernel",null)).StatusCode!=HttpStatusCode.Forbidden)throw new Exception("Restart permission");
				if((await client.GetFromJsonAsync<JsonElement>("/api/history")).GetProperty("turns").GetArrayLength()!=0) throw new Exception("Cross-account history");
				if(level>1 && (await client.PostAsJsonAsync("/api/control/account-quotas",new{name="reader",dailyLimit=99})).StatusCode!=HttpStatusCode.Forbidden)throw new Exception("Non-admin quota edit");
				if(level==0) {
					(await client.PostAsJsonAsync("/api/control/account-quotas",new{name="admin",dailyLimit=1,shared=true})).EnsureSuccessStatusCode();
					(await client.PostAsJsonAsync("/api/settings/qq",new{name="observer",id="3000000001"})).EnsureSuccessStatusCode();
					if(new AccessControl(state,config).ResolveQq("3000000001")!=new AccessControl.Identity("observer",3))throw new Exception("QQ binding not persisted");
					if((await client.PostAsJsonAsync("/api/settings/qq",new{name="reader",id="3000000001"})).IsSuccessStatusCode)throw new Exception("Duplicate binding");
					(await client.PostAsJsonAsync("/api/settings/qq",new{name="observer",id=""})).EnsureSuccessStatusCode();
					if(web.Access.ResolveQq("3000000001")!=null)throw new Exception("QQ unlink failed");
					(await client.PostAsJsonAsync("/api/settings/qq",new{name="reader",id="3000000002",group=true})).EnsureSuccessStatusCode();
					if(web.Access.ResolveQq("3000000002",true)?.Name!="reader" || web.Access.ResolveQq("3000000002")!=null)throw new Exception("Group binding namespace");
					var music=new {name="音游群",password="fixture-music-group",level=4};
					(await client.PostAsJsonAsync("/api/settings/account",music)).EnsureSuccessStatusCode();
					using var member=new HttpClient {BaseAddress=http.BaseAddress};
					member.DefaultRequestHeaders.Add("Origin",http.BaseAddress.GetLeftPart(UriPartial.Authority));
					(await member.PostAsJsonAsync("/api/login",music)).EnsureSuccessStatusCode();
					var identity=await member.GetFromJsonAsync<JsonElement>("/api/me");
					if(identity.GetProperty("name").GetString()!=music.name || identity.GetProperty("level").GetInt32()!=4)throw new Exception("Chinese account login");
					var invalidName=await client.PostAsJsonAsync("/api/settings/account",new{name="音/游",music.password,level=4});
					if(invalidName.StatusCode!=HttpStatusCode.BadRequest || !(await invalidName.Content.ReadFromJsonAsync<string>())!.Contains("账号名"))throw new Exception("Missing account name validation");
					var settings=await client.GetFromJsonAsync<JsonElement>("/api/settings");
					(await client.PostAsJsonAsync("/api/settings/options",settings.GetProperty("options"))).EnsureSuccessStatusCode();
				}
				if(level==5) {
					for(int i=1;i<=3;i++){
						var bytes=System.Text.Encoding.UTF8.GetBytes(new string('a',i*137));
						var file=new {name=$"note-{i}.txt",bytes,size=bytes.Length};
						var id=Guid.NewGuid();
						var upload=await client.PostAsJsonAsync("/api/messages",new {id,text="attachment",attachmentCount=1,files=new[]{file},permission=0});
						upload.EnsureSuccessStatusCode();
						var ack=await upload.Content.ReadFromJsonAsync<JsonElement>();
						if(ack.GetProperty("sizes")[0].GetInt32()!=bytes.Length)throw new Exception("Attachment receipt size");
						using var db=new MessageStore(state);
						var item=db.LocalHistory("web:reader").Single(x=>x.Event.Id==id.ToString("N")).Event;
						var attachment=item.Payload.GetProperty("files")[0];
						if(item.Permission!=5 || attachment.GetProperty("size").GetInt32()!=bytes.Length || !File.ReadAllBytes(Path.Combine(territory,attachment.GetProperty("path").GetString()!)).SequenceEqual(bytes))throw new Exception("File contents");
						if((await client.PostAsJsonAsync("/api/messages",new{id,text="changed"})).StatusCode!=HttpStatusCode.Conflict)throw new Exception("Silent conflicting retry");
					}
					foreach(var bytes in new[]{Array.Empty<byte>(),new byte[]{1}}){
						var invalidFile=new{name="empty.txt",bytes,size=20};
						if((await client.PostAsJsonAsync("/api/messages",new{id=Guid.NewGuid(),text="attachment",files=new[]{invalidFile}})).StatusCode!=HttpStatusCode.BadRequest)throw new Exception("Incomplete file accepted");
					}
					if((await client.PostAsJsonAsync("/api/messages",new{id=Guid.NewGuid(),text="attachment missing",attachmentCount=1})).StatusCode!=HttpStatusCode.BadRequest)throw new Exception("Attachment lost");

				}
				(await client.PostAsync("/api/logout",null)).EnsureSuccessStatusCode();
				if((await client.GetAsync("/api/me")).StatusCode!=HttpStatusCode.Unauthorized) throw new Exception("Session survived logout");
			}
			var limits=new { level4PerPerson=55,level5PerPerson=12,level5Total=80 };
			(await http.PostAsJsonAsync("/api/control/limits",limits)).EnsureSuccessStatusCode();
			(await http.PostAsJsonAsync("/api/control/scheduler",new{enabled=false})).EnsureSuccessStatusCode();
			if(web.Access.SchedulerEnabled || new AccessControl(state,config).SchedulerEnabled) throw new Exception("Scheduler switch not persisted");
			File.WriteAllText(Path.Combine(state,"tray-host.log"),"host log fixture");
			var log=await http.GetFromJsonAsync<JsonElement>("/api/control/logs?source=tray");
			if(log.GetProperty("lines")[0].GetString()!="host log fixture")throw new Exception("Log tail missing");
			var observed = await http.GetFromJsonAsync<JsonElement>("/api/status",stop.Token);
			if(observed.GetProperty("usage").GetProperty("level4PerPerson").GetInt32()!=55)throw new Exception("Panel quota stale");
			if (observed.GetProperty("phases").GetProperty("outbox").GetInt32()!=1) throw new Exception("Invisible offline delivery");
		} finally {
			await stop.CancelAsync();
			try {await host;} catch(OperationCanceledException){}
		}
		var held_path = Directory.GetFiles(journal,"*.json").Single();
		var saved = (await Disk.ReadReceiptAsync(held_path,default))!;
		await Disk.WriteAsync(held_path,saved with {RetryAt=DateTimeOffset.UtcNow});
		using(var store=new MessageStore(state)) store.Save(Path.GetFileName(held_path),saved with {RetryAt=DateTimeOffset.UtcNow});
		var online = new Reconnected();
		var restored = new Registry();
		restored.RegisterOutput(online);
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		var recovery = new Runtime(restored,echo,journal).RunAsync(deadline.Token);
		try {
			while (File.Exists(held_path)) await Task.Delay(30,deadline.Token);
			if (online.Deliveries != 1 || echo.Calls != 5) throw new Exception("Restart replayed model or lost delivery");
		} finally {
			deadline.Cancel();
			try {await recovery;} catch(OperationCanceledException){}
		}
		Console.WriteLine("PASS: browser HTTP entry, session token, duplicate submit, multiline reply, retained offline QQ draft and local progress.");
	}
}
