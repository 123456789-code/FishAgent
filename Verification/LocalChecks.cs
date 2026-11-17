using System.Text.Json;
using FishAgent;
namespace FishVerification;
// 验证本机聊天管道和日志读取。
internal static class LocalChecks {
	// 为本机聊天提供可预测的测试回复。
	private sealed class Echo : IAgent {
		// 根据输入构造本机聊天测试结果。
		public Task<Decision> DecideAsync(Observation e,string? context,CancellationToken stop) =>
			Task.FromResult(new Decision("fixture:"+e.Payload.GetProperty("message")[0].GetProperty("data").GetProperty("text").GetString()));
	}
	// 在隔离状态目录中检查管道通信和回执读取。
	internal static async Task RunAsync(string scratch) {
		var state=Path.Combine(scratch,"local");
		Directory.CreateDirectory(state);
		var file=Path.Combine(state,"transition.json");
		await Disk.WriteAsync(file,new {phase="queued"});
		using(var reader=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read)){
			var update=Disk.WriteAsync(file,new {phase="processing"});
			await Task.Delay(90);
			if(update.IsCompleted) throw new Exception("Update should wait for legacy reader");
			reader.Dispose();
			await update;
		}
		if(!File.ReadAllText(file).Contains("processing")) throw new Exception("Update did not recover");
		var module=new LocalChat(state);
		var registry=new Registry();registry.RegisterInput(module);registry.RegisterOutput(module);
		using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
		Directory.CreateDirectory(state);
		using var lease=File.Open(Path.Combine(state,"host.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
		var host=new Runtime(registry,new Echo(),Path.Combine(state,"journal")).RunAsync(stop.Token);
		var input=Console.In;var output=Console.Out;using var transcript=new StringWriter();
		try {
			Console.SetIn(new StringReader("/状态\nhello\n/退出\n"));Console.SetOut(transcript);
			if(await LocalChat.ClientAsync(state)!=0 || !transcript.ToString().Contains("fixture:hello")) throw new Exception("Local channel failed");
		}finally{Console.SetIn(input);Console.SetOut(output);stop.Cancel();try{await host;}catch(OperationCanceledException){}}
		Console.WriteLine("PASS: local chat client, current-user pipe, journal delivery and status without NapCat.");
	}
}
