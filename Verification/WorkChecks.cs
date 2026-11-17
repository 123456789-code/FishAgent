using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FishAgent;

namespace FishVerification;

// 用实际管道、SQLite 和队列验证模型可以连续发言、被打断、续做和自行结束。
internal static class WorkChecks {
	internal static async Task RunAsync(string scratch) {
		var state=Directory.CreateDirectory(Path.Combine(scratch,"work")).FullName;
		await VerifyApprovalAsync();
		var modules=new Registry();
		var component=new QqComponent(new NapCat(new Uri("ws://127.0.0.1"),"fixture","1","2"),state,state);
		modules.RegisterInput(component);
		modules.RegisterOutput(new LocalChat(state));
		modules.ToolServices.Add("qq",component.Mount());
		var launch=new ProcessStartInfo("dotnet"){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true};
		launch.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
		launch.ArgumentList.Add("work-fixture");
		var work=new ConversationWork(state,modules);
		work.Initialize();
		component.Work=work;
		using var agent=new AcpAgent(launch,modules,new Territory("fixture",state,"unused","unused"),state){Work=work};
		using var runtime=new Runtime(modules,agent,Path.Combine(state,"journal"));
		using var store=new MessageStore(state);
		using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(35));
		var host=runtime.RunAsync(stop.Token);
		var room=new Address("napcat","group:42");
		var blocked=new Observation("at-limit",room,room,DateTimeOffset.UtcNow,JsonSerializer.SerializeToElement(new{text="fixture"})){
			Principal="qq:123",Permission=5,GroupAccount="room",GroupLevel=5,BoundAccount="member",PersonalLevel=4};
		File.WriteAllText(Path.Combine(state,"account-quotas.json"),"""{"web:room":{"DailyLimit":0},"web:member":{"DailyLimit":0}}""");
		await runtime.AcceptAsync(blocked);
		var blockedKey=Entry.KeyFor(room,blocked.Id);
		while(store.Find(blockedKey+".json")?.Phase!="done") await Task.Delay(20,stop.Token);
		if(store.Outputs(blockedKey).Count!=0)throw new Exception("Exhausted quota produced a chat reply");
		var following=work.Begin(blocked with {Id="following"});
		using(var context=JsonDocument.Parse(work.ResumeContext(following))){
			var notices=context.RootElement.GetProperty("recent_quota_interruptions");
			if(notices.GetArrayLength()!=1 || notices[0].GetProperty("sender").GetString()!="qq:123")throw new Exception("Missing quota interruption in next group context");
		}
		await work.CloseAsync(following);
		var route=new Address("local-chat","owner");
		Task Submit(string id)=>runtime.AcceptAsync(new(id,route,route,DateTimeOffset.UtcNow,JsonSerializer.SerializeToElement(new{message=new[]{new{type="text",data=new{text=id}}}})){Principal="console",Permission=1});
		var old=Entry.KeyFor(route,"original");
		var fresh=Entry.KeyFor(route,"supplement");
		try {
			await Submit("original");
			while(store.Outputs(old).Count!=2){await Task.Delay(20,stop.Token);if(host.IsCompleted)await host;}
			if(store.Finish(old)!="")throw new Exception("Replies waited until finish");
			await Submit("supplement");
			while(store.Find(old+".json")?.Phase!="done"){await Task.Delay(20,stop.Token);if(host.IsCompleted)await host;}
			var replies=store.Outputs(old);
			if(string.Join(",",replies.Select(x=>x["text"]))!="first,second,resumed" || store.Outputs(fresh).Single()["text"]!="heard" || store.Finish(fresh)!="waiting")throw new Exception("Wrong work delivery");
			using var db=work.Open();
			if(db.Query("SELECT * FROM work_events WHERE kind='event'").Count!=1)throw new Exception("Progress not coalesced");
		} finally {stop.Cancel();try{await host;}catch(OperationCanceledException){}}
		Console.WriteLine("PASS: delivered two live messages, suppressed duplicate, isolated note, interrupted, handled supplement, restored checkpoint, continued through 42 ACP limits and explicitly finished.");
	}

	private sealed class Inbox : IOutput {
		public string Name=>"fixture";
		internal string Last="";
		public Task SendAsync(Address target,string text,CancellationToken stop){Last=text;return Task.CompletedTask;}
	}
	// 核对审批立即返回，其他工作、身份或参数无法兑换票据。
	private static async Task VerifyApprovalAsync(){
		var inbox=new Inbox();
		var approvals=new OwnerApproval(inbox,"42");
		var args=JsonSerializer.SerializeToElement(new{options=new[]{new{kind="allow_once",optionId="once"}}});
		JsonElement Call(string op)=>JsonSerializer.SerializeToElement(new{title="fixture",rawInput=new{operation=op}});
		async Task<string> Request(string work,string op)=>JsonSerializer.SerializeToElement(await approvals.RequestAsync(work,args,Call(op),default)).GetProperty("outcome").ToString();
		if(await Request("alpha","first")!="cancelled" || !approvals.Waiting("alpha"))throw new Exception("Approval blocked");
		var ticket=inbox.Last.Split("/批准 ")[1].Split(' ')[0];
		var address=new Address("napcat","private:42");
		var msg=new Observation("1",address,address,DateTimeOffset.UtcNow,JsonSerializer.SerializeToElement(new{post_type="message",message_type="private",message=new[]{new{type="text",data=new{text="/批准 "+ticket}}}}));
		if(approvals.Consume(msg) || !approvals.Consume(msg with {Principal="qq:42"}) || approvals.Waiting("alpha"))throw new Exception("Approval sender binding");
		if(await Request("beta","first")!="cancelled" || await Request("alpha","other")!="cancelled" || await Request("alpha","first")!="selected" || await Request("alpha","first")!="cancelled")throw new Exception("Approval binding or replay");
	}

	// 模拟模型通过真实 MCP 后端发送、保存进度和结束。
	internal static async Task FixtureAsync(){
		string pipe="";
		int pass=0;
		async Task Tool(string name,object arguments){
			using var conn=new NamedPipeClientStream(".",pipe,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
			await conn.ConnectAsync(3000);
			using var writer=new StreamWriter(conn,new UTF8Encoding(false),leaveOpen:true){AutoFlush=true};
			using var reader=new StreamReader(conn,Encoding.UTF8,leaveOpen:true);
			await writer.WriteLineAsync(JsonSerializer.Serialize(new{name,arguments}));
			var result=JsonSerializer.Deserialize<JsonElement>((await reader.ReadLineAsync())!);
			if(!result.GetProperty("ok").GetBoolean())throw new Exception(result.ToString());
		}
		while(await Console.In.ReadLineAsync() is {} line){
			var packet=JsonSerializer.Deserialize<JsonElement>(line);
			if(!packet.TryGetProperty("id",out var id))continue;
			var args=packet.GetProperty("params");
			object response=new{protocolVersion=1};
			switch(packet.GetProperty("method").GetString()){
			case "session/new":
				var argv=args.GetProperty("mcpServers")[0].GetProperty("args").EnumerateArray().Select(a=>a.ToString()).ToList();
				pipe=argv[argv.IndexOf("qq-mcp")+1];response=new{sessionId="work-session"};break;
			case "session/prompt":
				pass++;
				var input=string.Join("\n",args.GetProperty("prompt").EnumerateArray().Select(p=>p.GetProperty("text").ToString()));
				if(pass==1){
					await Tool("checkpoint",new{doing="read-fixture",next="continue-fixture",blocked=""});
					await Tool("note",new{text="private-fixture"});
					await Tool("event",new{text="progress-one"});await Tool("event",new{text="progress-two"});
					await Tool("send_message",new{text="first"});await Tool("send_message",new{text="first"});
					await Tool("send_message",new{text="second"});
					var cancel=JsonSerializer.Deserialize<JsonElement>((await Console.In.ReadLineAsync())!);
					if(cancel.GetProperty("method").ToString()!="session/cancel")throw new Exception("Missing cancel");
					response=new{stopReason="cancelled"};
				}else if(pass==2){
					if(!input.Contains("supplement"))throw new Exception("Stale work chosen first");
					await Tool("send_message",new{text="heard"});
					await Tool("finish",new{reason="waiting"});response=new{stopReason="end_turn"};
				}else if(pass<45){
					if(pass==3 && (!input.Contains("continue-fixture") || !input.Contains("private-fixture")))throw new Exception("Checkpoint lost");
					response=new{stopReason="max_tokens"};
				}else{
					await Tool("send_message",new{text="resumed"});await Tool("finish",new{reason="done"});response=new{stopReason="end_turn"};
				}
				break;
			}
			await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new{jsonrpc="2.0",id,result=response}));
		}
	}
}
