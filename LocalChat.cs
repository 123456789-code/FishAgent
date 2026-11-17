using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FishAgent;

// 通过当前 Windows 用户的命名管道接收本机消息，由宿主分配事件编号和路由。
internal sealed class LocalChat(string state) : IInput, IOutput {
	internal const string WebRequest = "\u001eopen-web";
	internal Func<string>? WebLink { get; set; }
	public string Name => "local-chat";
	// 由状态目录生成宿主与客户端共用的管道名。
	internal static string PipeFor(string state) => "fish-local-" + Convert.ToHexString(SHA256.HashData(
		Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(state)).ToUpperInvariant())))[..24];

	// 创建仅限当前用户的管道，遇到临时占用时重试。
	private async Task<NamedPipeServerStream> OpenServerAsync(CancellationToken stop) {
		while (true) {
			stop.ThrowIfCancellationRequested();
			try {
				return new NamedPipeServerStream(PipeFor(state),PipeDirection.InOut,NamedPipeServerStream.MaxAllowedServerInstances,
					PipeTransmissionMode.Byte,PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
			} catch (UnauthorizedAccessException) { await Task.Delay(150,stop); }
			catch (IOException) { await Task.Delay(150,stop); }
		}
	}

	// 接收本机消息或网页登录请求，通过管道返回回执键或链接。
	public async Task ListenAsync(Func<Observation, Task> accept, CancellationToken stop) {
		while (!stop.IsCancellationRequested) {
			using var pipe = await OpenServerAsync(stop);
			await pipe.WaitForConnectionAsync(stop);
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
			deadline.CancelAfter(TimeSpan.FromSeconds(10));
			try {
				using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen:true);
				using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen:true) { AutoFlush=true };
				var raw = await reader.ReadLineAsync(deadline.Token);
				if (raw == null) continue;
				if (raw == WebRequest) {
					await writer.WriteLineAsync(WebLink?.Invoke() ?? "WebUI unavailable");
					continue;
				}
				if (string.IsNullOrWhiteSpace(raw) || raw.Length > 12000) {
					await writer.WriteLineAsync("ERROR: 消息须在 1～12000 字符之间。"); continue;
				}
				var address = new Address(Name, "owner");
				var item = new Observation(Guid.NewGuid().ToString("N"), address, address, DateTimeOffset.UtcNow,
					JsonSerializer.SerializeToElement(new{message=new[]{new{type="text",data=new{text=raw}}}}));
				await accept(item with { Permission = 1, Principal = "console" });
				var key = Entry.KeyFor(item.Source, item.Id);
				await writer.WriteLineAsync(key.AsMemory(), deadline.Token);
			} catch (UnauthorizedAccessException) { await Task.Delay(150,stop); } catch (IOException) { }
			catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
		}
	}

	// 本机客户端直接读取日志回执，这个输出接口无需再次发送文本。
	public Task SendAsync(Address address, string text, CancellationToken stop) => Task.CompletedTask;

	// 检查宿主是否正独占状态目录的锁文件。
	internal static bool HostHasLease(string state) {
		try {
			using var lease = new FileStream(Path.Combine(state,"host.lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			return false;
		} catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { return true; }
		catch (FileNotFoundException) { return false; }
		catch (DirectoryNotFoundException) { return false; }
	}

	// 在终端显示最近一次已完成的本机回复。
	private static async Task ShowLastAsync(string state) {
		var path=Path.Combine(state,"journal","completed");
		if(Directory.Exists(path)) foreach(var file in Directory.EnumerateFiles(path,"*.json").OrderByDescending(File.GetLastWriteTimeUtc)) {
			var item=await Disk.ReadReceiptAsync(file,default);
			if(item?.Event.Source!=new Address("local-chat","owner")) continue;
			using var store=new MessageStore(state);
			var outputs=store.Outputs(Entry.KeyFor(item.Event.Source,item.Event.Id));
			foreach(var msg in outputs)Console.WriteLine("澪 > "+msg["text"]);
			if(outputs.Count==0)Console.WriteLine("澪 > "+(item.Result?.Reply??"（这一轮保持了沉默）"));
			return;
		}
		Console.WriteLine("尚无已完成的本机回复。");
	}

	// 读取终端命令或消息，并等待宿主的处理回执。
	internal static async Task<int> ClientAsync(string state) {
		Console.WriteLine("御坂澪 · 本机聊天　/状态 查看额度　/上次 查看最近的本机回复　/退出 关闭窗口");
		while (true) {
			Console.Write("你 > ");
			var line = Console.ReadLine();
			if (line == null || line.Trim() == "/退出") return 0;
			if (string.IsNullOrWhiteSpace(line)) continue;
			if(line.Trim()=="/上次"){await ShowLastAsync(state);continue;}
			if (line.Length > 12000) { Console.WriteLine("请分开发送，每次最多 12000 字符。"); continue; }
			if (line.Trim()=="/状态") {
				bool online;
				using (var probe = new NamedPipeClientStream(".",PipeFor(state),PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly)) {
					try { await probe.ConnectAsync(1500); online=true; } catch(TimeoutException) { online=false; }
				}
				Console.WriteLine($"宿主{(online?"已连接":"未连接")}。本机控制台权限 1，模型调用不限次。"); continue;
			}
			string key;
			using(var pipe = new NamedPipeClientStream(".",PipeFor(state),PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly)) {
				try { await pipe.ConnectAsync(3000); } catch(TimeoutException) {Console.WriteLine("本机宿主未连接。请运行 FishTray.exe。");continue;}
				using var writer = new StreamWriter(pipe,new UTF8Encoding(false),leaveOpen:true){AutoFlush=true};
				using var reader = new StreamReader(pipe,Encoding.UTF8,leaveOpen:true);
				await writer.WriteLineAsync(line);
				using var ack = new CancellationTokenSource(TimeSpan.FromSeconds(12));
				try { key = await reader.ReadLineAsync(ack.Token) ?? throw new IOException(); }
				catch (Exception error) when (error is OperationCanceledException or IOException) {
					Console.WriteLine("没有收到入队回执，稍后用 /上次 核对，以免重复提交。");continue;
				}
			}
			if(key.Length!=64 || !key.All(Uri.IsHexDigit)) {Console.WriteLine(key);continue;}
			if(Console.IsInputRedirected)await MonitorAsync(state,key);
			else _=MonitorAsync(state,key);
		}
	}

	// 在后台逐条打印本项工作的回执，终端同时可以接受补充消息。
	private static async Task MonitorAsync(string state,string key) {
		try {
			using var store=new MessageStore(state);
			long sequence=0;
			while(true) {
				var entry=store.Find(key+".json");
				foreach(var output in store.Outputs(key,sequence)){
					Console.WriteLine("澪 > "+output["text"]);
					sequence=long.Parse(output["seq"]);
				}
				if(entry?.Phase=="done") {
					if(entry.Result?.Reply is {} reply)Console.WriteLine("澪 > "+reply);
					else if(sequence==0)Console.WriteLine("（本轮已结束）");
					return;
				}
				if(entry?.Phase.StartsWith("review")==true){Console.WriteLine(entry.Fault??entry.Phase);return;}
				if(!HostHasLease(state)){Console.WriteLine("宿主已退出。可用 /上次 查看回复。");return;}
				await Task.Delay(250);
			}
		} catch(IOException error){Console.WriteLine("读取本机回执失败："+error.Message);}
	}
}
