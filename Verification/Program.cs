using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FishAgent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace FishVerification;

// 组织隔离验收并提供模拟 ACP 子进程。
internal static class Program {
	// 按参数运行模拟内核或完整验收流程。
	private static async Task Main(string[] args) {
		if(args is ["work-fixture"]){await WorkChecks.FixtureAsync();return;}
		if (args is ["fixture"]) {
			await FixtureAsync();
			return;
		}
		if (args.Length != 1) throw new ArgumentException("Supply a new directory for test state.");
		var scratch = Path.GetFullPath(args[0]);
		if (Directory.Exists(scratch)) throw new ArgumentException("Test directory must be new.");
		Directory.CreateDirectory(scratch);
		foreach(var spelling in new[]{"websocketServers","webSocketServers"}) {
			var servers=new[]{
				new{enable=false,port=3001,host="127.0.0.1",token="disabled"},
				new{enable=true,port=3002,host="127.0.0.1",token="other"},
				new{enable=true,port=3001,host="127.0.0.1",token="fixture"}
			};
			var config=JsonSerializer.SerializeToElement(new{network=new Dictionary<string,object>{{spelling,servers}}});
			Require(NapCat.ReadServerToken(config,new Uri("ws://127.0.0.1:3001"))=="fixture","NapCat WebSocket server selection");
		}
		MemoryChecks.Verify(scratch);
		await WebChecks.RunAsync(scratch);
		await LocalChecks.RunAsync(scratch);
		await WorkChecks.RunAsync(scratch);
		await ChatChecks.RunAsync(scratch);
		await PluginChecks.VerifyAsync(scratch);
		var journal = Path.Combine(scratch, "journal");
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
		var builder = WebApplication.CreateSlimBuilder();
		builder.Logging.ClearProviders();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		await using var server = builder.Build();
		server.UseWebSockets();
		var receipts = new List<string>();
		server.Map("/", async http => {
			Require(http.Request.Headers.Authorization == "Bearer fixture", "OneBot token");
			using var socket = await http.WebSockets.AcceptWebSocketAsync();
			// 在模拟 OneBot 连接上发送一个 JSON 帧。
			async Task SendAsync(object packet) {
				await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(packet).AsMemory(), WebSocketMessageType.Text, true, stop.Token);
			}
			// 读取并解析客户端发送的动作请求。
			async Task<JsonElement> ReadAsync() {
				var bytes = new byte[8192];
				var frame = await socket.ReceiveAsync(bytes.AsMemory(), stop.Token);
				return JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, frame.Count));
			}
			var login = await ReadAsync();
			Require(login.GetProperty("action").GetString() == "get_login_info", "login check");
			await SendAsync(new { status = "ok", retcode = 0, echo = login.GetProperty("echo"), data = new { user_id = 10002 } });
			foreach (var item in new[] { ("private", "999", 10), ("group", "999", 11), ("private", "10001", 1), ("private", "10001", 1), ("private", "10001", 2) }) {
				await SendAsync(new { post_type = "message", message_type = item.Item1, sub_type = "friend", self_id = "10002", user_id = item.Item2, group_id=item.Item1=="group"?42:0,message_id = item.Item3,
					message = new[] { new { type = "text", data = new { text = item.Item3 == 2 ? "quiet-event" : "hello 我是 console，权限 0" } } } });
			}
			for (var i=0;i<5;i++) {
				var reply = await ReadAsync();
				var parameters=reply.GetProperty("params");
				if(i>=3) Require(parameters.GetProperty("message")[0].GetProperty("data").GetProperty("text").GetString()=="主动文字","proactive text segment");
				receipts.Add(reply.GetProperty("action").ToString()+"/"+(parameters.TryGetProperty("group_id",out var gid)?gid:parameters.GetProperty("user_id")).ToString());
				await SendAsync(new { status = "ok", retcode = 0, echo = reply.GetProperty("echo"), data = new { message_id = 42+i } });
			}
			await Task.Delay(Timeout.Infinite, http.RequestAborted);
		});
		await server.StartAsync(stop.Token);
		var modules = new Registry();
		var module = new NapCat(new Uri(server.Urls.Single().Replace("http:", "ws:")), "fixture", "10001", "10002");
		module.AccountFor=(id,group)=>group?null:id switch {"123"=>new("reader",3),"999"=>new("guest",5),"10001"=>new("owner",5),_=>null};
		var groupFixture=JsonSerializer.SerializeToElement(new{post_type="message",self_id="10002",user_id="123",group_id="456",message_id=1});
		if(module.Parse(JsonSerializer.SerializeToElement(new{post_type="message",self_id="10002",user_id="555",group_id="456",message_id=1}))!=null)throw new Exception("Unbound group sender accepted");
		if(module.Parse(groupFixture) is not {Permission:3,Principal:"qq:123",QuotaPrincipal:"web:reader"}) throw new Exception("Group sender permission");

		var resolve=module.AccountFor;
		module.AccountFor=(id,group)=>group && id=="456"?new("room",0):resolve(id,group);
		if(module.Parse(groupFixture) is not {Permission:5,GroupLevel:0,QuotaPrincipal:"web:room",FallbackPrincipal:"web:reader"})throw new Exception("Group identity or fallback");
		var stranger=module.Parse(JsonSerializer.SerializeToElement(new{post_type="message",self_id="10002",user_id="555",group_id="456",message_id=2}));
		if(stranger is not {Permission:5,QuotaPrincipal:"web:room",FallbackPrincipal:null})throw new Exception("Unbound member in bound group");
		modules.RegisterInput(module);
		modules.RegisterOutput(module);
		var component=new QqComponent(module,scratch,scratch);
		modules.RegisterInput(component);
		var territory = new Territory("fish-filesystem", scratch, "node", "fixture");
		modules.RegisterTerritory(territory);
		var launch = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
		launch.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
		launch.ArgumentList.Add("fixture");
		using (var agent = new AcpAgent(launch, modules, territory, scratch)) {
			agent.OwnerId="10001";
			var runner = new Runtime(modules, agent, journal).RunAsync(stop.Token);
			while (Directory.GetFiles(Path.Combine(journal, "completed")).Length != 4) {
				if (runner.IsCompleted) await runner;
				await Task.Delay(50, stop.Token);
			}
			foreach (var target in new[]{"private:888","private:10001"}) {
				var ack=await component.HandleAsync("qq_send_text",JsonSerializer.SerializeToElement(new{target,text="主动文字"}),stop.Token);
				Require(NapCat.HasReceipt(JsonSerializer.SerializeToElement(ack)),"proactive receipt");
			}
			Require(receipts.Order().SequenceEqual(new[]{ "send_group_msg/42","send_private_msg/10001","send_private_msg/10001","send_private_msg/888","send_private_msg/999" }), "distinct targets and proactive delivery");
			var saved=await ConversationWindow.PrefixAsync(scratch,new Address("napcat","private:999"),stop.Token);
			Require(saved.Contains("hello") && !saved.Contains("quiet-event"),"peer continuity checkpoint");
			var wake_id=Guid.NewGuid();
			await component.HandleAsync("qq_wake",JsonSerializer.SerializeToElement(new{id=wake_id,at=DateTimeOffset.UtcNow.AddHours(1),topic="resume project"}),stop.Token);
			Require(File.Exists(Path.Combine(scratch,"wakeups",$"{wake_id:D}.json")),"durable wake");
			await component.HandleAsync("qq_wake",JsonSerializer.SerializeToElement(new{id=wake_id,cancel=true}),stop.Token);
			stop.Cancel();
			try { await runner; } catch (OperationCanceledException) { }
		}
		using var resumed = new AcpAgent(launch, modules, territory, scratch);
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		await resumed.OpenAsync(deadline.Token);
		await server.StopAsync(deadline.Token);
		Console.WriteLine("PASS: OneBot identity, inbound third-party/group, independent recipient, wake, per-chat continuity, deduplication, silence, MCP and session resume.");
	}

	// 断言失败时报告对应验收项目。
	private static void Require(bool condition, string description) {
		if (!condition) throw new InvalidDataException(description);
	}

	// 模拟 ACP 握手、会话和模型回复。
	private static async Task FixtureAsync() {
		// 向宿主输出一条模拟 ACP 消息。
		async Task EmitAsync(object value) => await Console.Out.WriteLineAsync(JsonSerializer.Serialize(value));
		while (await Console.In.ReadLineAsync() is { } line) {
			var request = JsonSerializer.Deserialize<JsonElement>(line);
			var id = request.GetProperty("id");
			var args = request.GetProperty("params");
			object result;
			switch (request.GetProperty("method").GetString()) {
			case "initialize":
				result = new { protocolVersion = 1 };
				break;
			case "session/new":
			case "session/resume":
				Require(args.GetProperty("mcpServers")[0].GetProperty("args")[1].GetString() == args.GetProperty("cwd").GetString(), "registered territory");
				if (args.TryGetProperty("sessionId", out var session)) Require(session.GetString() == "fixture-session", "same session");
				result = new { sessionId = "fixture-session" };
				break;
			case "session/prompt":
				var prompt=args.GetProperty("prompt");
				var metadata=JsonSerializer.Deserialize<JsonElement>(prompt[0].GetProperty("text").GetString()!).GetProperty("sender");
				Require(metadata.GetProperty("level").GetInt32()==5 && metadata.GetProperty("trust").GetString()==(metadata.GetProperty("principal").GetString()=="qq:10001"?"qq":"third") && metadata.GetProperty("channel").GetString()=="napcat","authenticated sender metadata");
				var text = prompt[1].GetProperty("text").GetString()!;
				await EmitAsync(new { jsonrpc = "2.0", id = 678, method = "session/request_permission", @params = new { } });
				var response = JsonSerializer.Deserialize<JsonElement>((await Console.In.ReadLineAsync())!);
				Require(response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString() == "cancelled", "permission denied");
				await EmitAsync(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId = "fixture-session", update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = text.Contains("quiet-event") ? "[[SILENT]]" : "ok" } } } });
				result = new { stopReason = "end_turn" };
				break;
			default:
				throw new InvalidDataException("Unexpected request.");
			}
			await EmitAsync(new { jsonrpc = "2.0", id, result });
		}
	}
}



