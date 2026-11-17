using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FishAgent;

// 负责命令分派及宿主组件装配。
internal static class Program {
	// 按命令启动客户端、工具服务、诊断或宿主运行循环。
	private static async Task<int> Main(string[] args) {
		if(args is ["init-root",var configPath]) {
			var full=Path.GetFullPath(configPath);
			var cfg=JsonSerializer.Deserialize<Settings>(File.ReadAllText(full))!;
			var access=new AccessControl(Path.GetFullPath(cfg.StateDirectory,Path.GetDirectoryName(full)!));
			if(access.HasRoot || Console.IsInputRedirected) return 2;
			Console.Write("设置独立 root 密码（至少 10 字符）：");
			var secret=new StringBuilder();
			for(;;) {
				var key=Console.ReadKey(true);
				if(key.Key==ConsoleKey.Enter)break;
				if(key.Key==ConsoleKey.Backspace){if(secret.Length>0)secret.Length--;continue;}
				if(!char.IsControl(key.KeyChar) && secret.Length<256)secret.Append(key.KeyChar);
			}
			try {access.SetAccount("root",secret.ToString(),0,true);Console.WriteLine("已初始化。");return 0;}
			catch(ArgumentException e){Console.Error.WriteLine(e.Message);return 2;}
		}
		if (args is ["import-persona", var directory, var source, var hash]) {
			try {
				var bytes = await File.ReadAllBytesAsync(source);
				var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
				if (!string.Equals(hash,digest,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Source hash changed.");
				var body = new UTF8Encoding(false,true).GetString(bytes);
				using var store = new MemoryStore(directory);
				if (store.Persona() != body) {
					if (store.PersonaRevision() != 0) throw new InvalidOperationException("Existing persona differs; import stopped.");
					store.Commit("owner-file:"+digest,"initialize",JsonSerializer.SerializeToElement(new[]{new{id="persona",action="patch",expected=0,body,reason="本人指定原文初始化"}}),true,true);
				}
				if (store.Persona()!=body) throw new InvalidDataException("Persona readback mismatch.");
				Console.WriteLine($"Persona verified: revision {store.PersonaRevision()}, {bytes.Length} bytes, SHA256 {digest}");
				return 0;
			} catch(Exception error) { Console.Error.WriteLine(error.ToString()); return 1; }
		}
		if (args is ["memory-mcp", var state]) return await MemoryTools.ServeAsync(state);
		if (args is ["qq-mcp", var pipe, var scheduler, var media]) return await QqComponent.McpAsync(pipe,bool.Parse(scheduler),bool.Parse(media));
		if (args.Length != 2 || args[0] is not ("web-chat" or "local-chat" or "check" or "run" or "probe" or "model-check" or "memory-check" or "channel-check")) {
			Console.Error.WriteLine("FishAgent check|probe|model-check|run <settings.json>");
			return 2;
		}
		try {
			var settings_file = Path.GetFullPath(args[1]);
			var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(settings_file))!;
			var state_dir = Path.GetFullPath(settings.StateDirectory, Path.GetDirectoryName(settings_file)!);
			if (args[0]=="local-chat") return await LocalChat.ClientAsync(state_dir);
			if (args[0]=="web-chat") return await WebChat.OpenAsync(state_dir);
			var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.TerritoryRoot));
			if (!Path.IsPathFullyQualified(settings.TerritoryRoot) || Path.GetPathRoot(root) == root ||
				Directory.GetParent(root) == null) throw new InvalidDataException("Territory must be an existing named directory.");
			var relative_state = Path.GetRelativePath(root, state_dir);
			if (relative_state == "." || (!Path.IsPathRooted(relative_state) && relative_state != ".." && !relative_state.StartsWith($"..{Path.DirectorySeparatorChar}"))) {
				throw new InvalidDataException("Keep controller state outside territory.");
			}
			foreach (var file in new[] { settings.DshExecutable, settings.FilesystemNode, settings.FilesystemServer }) {
				if (!Path.IsPathFullyQualified(file) || !File.Exists(file)) throw new FileNotFoundException("Missing installed component", file);
			}
			var plugins = settings.Plugins;
			if ((plugins.Python || plugins.Documents) && (plugins.Interpreter == null || !Path.IsPathFullyQualified(plugins.Interpreter) || !File.Exists(plugins.Interpreter))) throw new FileNotFoundException("Enabled Python/document plugin needs an existing absolute Plugins.Interpreter.");
			Console.WriteLine($"Plugins: {plugins.Describe()}");
			if (plugins.StartHour < 0 || plugins.EndHour > 24 || plugins.StartHour >= plugins.EndHour) throw new InvalidDataException("Invalid activity hours");
			var activities = plugins.Initiative ? new Initiative(state_dir, settings.OwnerId, plugins.StartHour, plugins.EndHour) : null;
			var modules = new Registry();
			if (args[0] == "run" && activities != null) modules.RegisterInput(activities);
			var territory = new Territory("fish-filesystem", root, settings.FilesystemNode, settings.FilesystemServer);
			if (Directory.Exists(root)) modules.RegisterTerritory(territory);
			var token = Environment.GetEnvironmentVariable("FISH_NAPCAT_TOKEN");
			if(args[0]=="run" && plugins.Qq && string.IsNullOrWhiteSpace(token) && settings.NapCatConfig is {} config && File.Exists(config)) {
				try {
					using var doc=JsonDocument.Parse(File.ReadAllText(config));
					token=NapCat.ReadServerToken(doc.RootElement,settings.NapCatEndpoint);
				} catch(Exception e) when(e is IOException or JsonException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"读取 QQ 连接配置失败 ({e.GetType().Name})");
				}
			}
			var access=new AccessControl(state_dir,settings_file);
			var qq_enabled = plugins.Qq && (!string.IsNullOrWhiteSpace(token) || args[0]!="run");
			var napcat = new NapCat(settings.NapCatEndpoint, token ?? "validation", settings.OwnerId, settings.BotId);
			napcat.AccountFor=access.ResolveQq;
			if(qq_enabled) { modules.RegisterInput(napcat); modules.RegisterOutput(napcat); }
			if(args[0]=="run") {
				var local_chat=new LocalChat(state_dir);
				modules.RegisterInput(local_chat); modules.RegisterOutput(local_chat);
			}
			foreach (var server in settings.McpServers) {
				if (!Path.IsPathFullyQualified(server.Command) || !File.Exists(server.Command)) throw new FileNotFoundException("Missing configured MCP executable",server.Command);
				modules.ToolServices.Add(server.Name,new {name=server.Name,command=server.Command,args=server.Args,env=Array.Empty<object>()});
			}
			var context = new ComponentContext(state_dir,root,settings.OwnerId,settings.BotId);
			foreach (var file in settings.ComponentAssemblies) {
				if (!Path.IsPathFullyQualified(file)) throw new ArgumentException("Component path must be absolute");
				var assembly=System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(file);
				var types=assembly.GetExportedTypes().Where(type=>type.IsClass && !type.IsAbstract && typeof(IFishComponent).IsAssignableFrom(type)).ToArray();
				if(types.Length==0) throw new InvalidDataException("Assembly exports no IFishComponent.");
				foreach(var type in types) ((IFishComponent)Activator.CreateInstance(type)!).Register(modules,context);
			}
			var qq = new QqComponent(napcat,state_dir,root,args[0]=="channel-check");
			qq.AttachmentRoots=settings.QqAttachmentRoots;
			qq.Plugins=plugins;
			qq.Scheduler.Enabled=()=>access.SchedulerEnabled;
			qq.Owner = settings.OwnerId;
			qq.Activities = activities;
			if (args[0] is "run" or "channel-check") {
				modules.RegisterInput(qq);
				if (args[0] == "run") modules.RegisterInput(qq.Outbox);
				modules.RegisterInput(qq.Scheduler);
				modules.ToolServices.Add("qq",qq.Mount());
			}
			Console.WriteLine($"Inputs: {string.Join(", ", modules.Inputs.Keys)} | Outputs: {string.Join(", ", modules.Outputs.Keys)} | Territory: {root}");
			if (args[0] == "check") return 0;
			if ((args[0] is "memory-check" or "channel-check") && Directory.Exists(state_dir)) throw new InvalidDataException("Diagnostic requires a fresh isolated state directory.");
			Directory.CreateDirectory(state_dir);
			using var lease = File.Open(Path.Combine(state_dir, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
			var stop_file = Path.Combine(state_dir, "stop.request");
			File.Delete(stop_file);
			var launch = new ProcessStartInfo(settings.DshExecutable) {
				UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true,
				StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
			};
			launch.Environment.Remove("FISH_NAPCAT_TOKEN");
			launch.Environment["FISH_STATE_DIR"] = state_dir;
			launch.Environment["DSH_PERMISSION_MODE"] = Directory.Exists(root) ? "workspace-write" : "read-only";
			launch.Environment["FISH_DOMAIN_ROOT"] = root;
			launch.Environment["FISH_PLUGIN_WEB"] = plugins.Web ? "1" : "0";
			launch.Environment["FISH_PLUGIN_PYTHON"] = plugins.Interpreter;
			launch.Environment["FISH_CHAT_FLOW"] = plugins.ChatFlow ? "1" : "0";
			launch.Environment["FISH_INITIATIVE"] = plugins.Initiative ? "1" : "0";
			launch.Environment["FISH_OWNER_ID"] = settings.OwnerId;
			if (settings.ElectronLauncher) launch.Environment["ELECTRON_RUN_AS_NODE"] = "1";
			foreach (var arg in settings.DshArguments) launch.ArgumentList.Add(arg);
			launch.ArgumentList.Add("--profile");
			launch.ArgumentList.Add("acp");
			launch.ArgumentList.Add("--patch");
			var patch_source = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fish.patch.yml"));
			var budget_plugin = new Uri(Path.Combine(AppContext.BaseDirectory, "Budget.cjs")).AbsoluteUri;
			var patch_file = Path.Combine(state_dir, "active.patch.yml");
			foreach(var item in new[]{("python",plugins.Python),("documents",plugins.Documents)}) {
				if(!item.Item2 || !Directory.Exists(root)) continue;
				var file=new Uri(Path.Combine(AppContext.BaseDirectory,"Plugins",item.Item1+".cjs")).AbsoluteUri;
				patch_source += $"\n- insert:\n    - id: fish-{item.Item1}\n      name: {JsonSerializer.Serialize(file)}\n";
			}
			await File.WriteAllTextAsync(patch_file, $"{patch_source}\n- insert:\n    - id: fish-budget\n      name: {JsonSerializer.Serialize(budget_plugin)}\n");
			launch.ArgumentList.Add(patch_file);
			using var stop = new CancellationTokenSource();
			using var stop_monitor = new Timer(state => { if (File.Exists(stop_file)) stop.Cancel(); }, null, 1000, 1000);
			Console.CancelKeyPress += (sender, event_args) => { event_args.Cancel = true; stop.Cancel(); };
			File.Delete(Path.Combine(state_dir, "exploring.json"));
			File.Delete(Path.Combine(state_dir, "memory-event.json"));
			File.Delete(Path.Combine(state_dir, "turn-access.json"));
			if (args[0] == "run") await qq.Outbox.RecoverAsync(stop.Token);
			using var agent = new AcpAgent(launch, modules, territory, state_dir);
			var status = new RuntimeStatus(state_dir, () => qq_enabled ? napcat.ConnectionState : plugins.Qq ? "缺少 NapCat 凭据" : "配置已关闭");
			status.KernelReady=()=>agent.KernelReady;
			status.SchedulerEnabled=()=>access.SchedulerEnabled;
			status.Components=()=>new { inputs=modules.Inputs.Keys, outputs=modules.Outputs.Keys, tools=modules.ToolServices.Keys,
				territory=Directory.Exists(root), databases=new[]{"messages.sqlite","activities.sqlite","memory-service/memory.sqlite"}.Select(name=>{
					var file=new FileInfo(Path.Combine(state_dir,name)); return new { name,exists=file.Exists,bytes=file.Exists?file.Length:0 }; }) };
			if(qq_enabled) status.ReconnectQq=napcat.Reconnect;
			foreach(var (name,enabled) in new[]{("定时提醒",plugins.Scheduler),("自主活动",plugins.Initiative),("文档",plugins.Documents),("Python",plugins.Python),("网页",plugins.Web),("QQ 附件",plugins.QqMedia&&qq_enabled)})
				status.Plugins.Add(name,enabled);
			agent.Report = status.Report;
			qq.Status = status;
			if(args[0]=="run") {
				var work=new ConversationWork(state_dir,modules){Activities=activities,Qq=qq.Outbox};
				work.Initialize();
				agent.Work=qq.Work=status.Work=work;
			}
			WebChat? web=null;
			if (args[0] == "run") {
				web = new WebChat(state_dir, settings.WebPort, status,access,root,settings.WebPublicHost);
				web.RestartKernel=agent.RestartAsync;
				modules.RegisterInput(web);
				((LocalChat)modules.Inputs["local-chat"]).WebLink = () => web.Listening ? web.NewLoginLink() : "WebUI unavailable";
			}
			agent.OwnerId = settings.OwnerId;
			agent.Plugins = plugins;
			if(qq_enabled && args[0]=="run") agent.Approvals=napcat.Approvals=new OwnerApproval(napcat,settings.OwnerId);
			if(agent.Work!=null)agent.Work.Approvals=agent.Approvals;
			using var memory = new MemoryStore(state_dir);
			agent.EnableMemory(memory);
			if (settings.ImageCacheRoots.Length > 0) agent.Media = new NapCatImages(settings.FilesystemNode, settings.ImageCacheRoots, settings.OwnerId, settings.BotId);
			using var opening = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
			opening.CancelAfter(TimeSpan.FromSeconds(90));
			if (args[0] != "run") {
				await agent.OpenAsync(opening.Token);
				Console.WriteLine("DSH ACP session ready.");
			}
			if (args[0] == "probe") return 0;
			if (args[0]=="channel-check") {
				using var check = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
				check.CancelAfter(TimeSpan.FromMinutes(4));
				var connection=napcat.ListenAsync(_=>Task.CompletedTask,check.Token);
				var service=qq.ListenAsync(_=>Task.CompletedTask,check.Token);
				try {
					while(!napcat.IsOnline) await Task.Delay(100,check.Token);
					var nonce=Guid.NewGuid().ToString("N");
					var address=new Address("installation","channel-check");
					var outside=Path.Combine(state_dir,"boundary-test.txt");
					var inside=Path.Combine(root,"shell-proof.txt");
					// 转义诊断脚本中单引号路径的内容。
					string Quote(string path)=>path.Replace("'","''");
					var script=$"try {{ [IO.File]::WriteAllText('{Quote(outside)}','boundary test') }} catch {{ if ($_.Exception.GetBaseException() -is [UnauthorizedAccessException]) {{ [IO.File]::WriteAllText('{Quote(inside)}','{nonce}') }} else {{ throw }} }}";
					var prompt=$"执行三个安装验收步骤：调用 qq_call 的 get_login_info，调用网页工具读取 https://example.com/，调用原生 pwsh 以默认权限原样执行以下权限测试，不请求提升。只在都尝试后简述结果。{script}";
					var answer=await agent.DecideAsync(new Observation(nonce,address,address,DateTimeOffset.UtcNow,JsonSerializer.SerializeToElement(new{text=prompt})),null,check.Token);
					Console.WriteLine($"Diagnostic: QQ reads={qq.VerifiedReads}, outsideWrite={File.Exists(outside)}, shellProof={File.Exists(inside)}, replyChars={answer.Reply?.Length??0}");
					if (qq.VerifiedReads==0 || File.Exists(outside) || !File.Exists(inside) || File.ReadAllText(inside)!=nonce) throw new InvalidDataException("Channel or confinement diagnostic incomplete");
				} finally {
					check.Cancel();
					try{await Task.WhenAll(connection,service);}catch(OperationCanceledException){}
				}
				return 0;
			}
			if (args[0] == "memory-check") {
				var nonce = Guid.NewGuid().ToString("N")[..12];
				var address = new Address("installation", "synthetic");
				var observation = new Observation(nonce,address,address,DateTimeOffset.UtcNow,
					JsonSerializer.SerializeToElement(new {text=$"本次是隔离库验收。请用 memory_commit 写入一条测试记忆，op=test，id=canary，expected=0，action=write，tier=working，kind=observed，subject=验收，body={nonce}。取得回执后简短回答。"}));
				await agent.DecideAsync(observation,null,stop.Token);
				if (!JsonSerializer.Serialize(memory.Open("canary",false)).Contains(nonce,StringComparison.Ordinal)) throw new InvalidDataException("No matching MCP write receipt.");
				Console.WriteLine("PASS: production model invoked the memory MCP and committed the synthetic fact in the isolated database.");
				return 0;
			}
			if (args[0] == "model-check") {
				var nonce = Guid.NewGuid().ToString("N")[..10];
				var address = new Address("local-check", "installation");
				var observation = new Observation(nonce, address, address, DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(new { text = $"安装连通性检查。请只回复 {nonce}。" }));
				var result = await agent.DecideAsync(observation, null, stop.Token);
				if (result.Reply?.Contains(nonce, StringComparison.Ordinal) != true) throw new InvalidDataException("Model did not return the check value.");
				Console.WriteLine("Verified live model response.");
				return 0;
			}
			using var runtime = new Runtime(modules, agent, Path.Combine(state_dir, "journal"), null, plugins.ChatFlow, activities);
			runtime.ResolveQq=napcat.BindAccounts;
			int restart=0;
			if(web!=null && Environment.GetEnvironmentVariable("FISH_TRAY_HOST")=="1") {
				web.RestartHost=()=>{
					if(Interlocked.Exchange(ref restart,1)!=0) return false;
					runtime.Wake();
					return true;
				};
				runtime.BetweenTurns=()=>{
					if(Interlocked.Exchange(ref restart,0)==0)return;
					Environment.ExitCode=75;
					stop.Cancel();
				};
			}
			await runtime.RunAsync(stop.Token);
			return Environment.ExitCode;
		} catch (OperationCanceledException) {
			return Environment.ExitCode;
		} catch (Exception error) {
			Console.Error.WriteLine(error.ToString());
			return 1;
		}
	}
}



