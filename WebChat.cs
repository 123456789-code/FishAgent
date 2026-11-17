using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace FishAgent;

// 汇总宿主、内核、插件及消息队列的当前状态。
internal sealed class RuntimeStatus(string state, Func<string> qq) {
	internal DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;
	internal ConversationWork? Work {get;set;}
	internal Func<bool>? KernelReady { get; set; }
	internal Dictionary<string,bool> Plugins { get; } = new();
	internal Func<bool>? SchedulerEnabled { get; set; }
	internal Func<object>? Components { get; set; }
	internal Action? ReconnectQq { get; set; }
	// 保存当前处理阶段及其开始时间。
	private sealed record Activity(string Stage, DateTimeOffset Since);
	private volatile Activity Current = new("等待第一条消息", DateTimeOffset.UtcNow);
	// 记录宿主进入新阶段的时间。
	internal void Report(string stage) {
		if (Current.Stage != stage) Current = new(stage, DateTimeOffset.UtcNow);
	}
	// 读取仍留在 QQ 工具发件箱的请求。
	internal async Task<List<QqOutbox.Item>> ToolOutboxAsync(CancellationToken stop) {
		var result = new List<QqOutbox.Item>();
		var directory = Path.Combine(state,"outbox");
		if (Directory.Exists(directory)) foreach (var file in Directory.EnumerateFiles(directory,"*.json")) {
			if (await QqOutbox.ReadAsync(file,stop) is {} item) result.Add(item);
		}
		return result;
	}
	// 为网页控制台生成运行状态快照。
	internal async Task<object> SnapshotAsync(CancellationToken stop) {
		var phases = new Dictionary<string,int>();
		var recent = new List<(DateTimeOffset Time,string Module,string Phase,string? Fault)>();
		// 从队列使用的消息库汇总尚未归档的处理与投递状态。
		using var store=new MessageStore(state);
		foreach(var (_,item) in store.Pending()) {
			phases[item.Phase]=phases.GetValueOrDefault(item.Phase)+1;
			recent.Add((item.Arrived,item.Event.Source.Module,item.Phase,item.Fault));
		}
		var current = Current;
		foreach (var item in await ToolOutboxAsync(stop)) phases[item.Phase] = phases.GetValueOrDefault(item.Phase) + 1;
		int count=0,level5=0;
		var day=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd");
		var usage=Path.Combine(state,"usage.json");
		if(File.Exists(usage)) {
			using var file=new FileStream(usage,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
			using var doc=await JsonDocument.ParseAsync(file,cancellationToken:stop);
			var u=doc.RootElement;
			if (u.GetProperty("day").GetString()==day) {
				count=u.GetProperty("count").GetInt32();
				level5=u.TryGetProperty("level5",out var l)?l.GetInt32():0;
			}
		}
		var plans=Path.Combine(state,"wakeups");
		var limits=AccessControl.ReadLimits(state);
		var plugins=new Dictionary<string,bool>(Plugins);
		if(SchedulerEnabled!=null) plugins["定时提醒"]=SchedulerEnabled();

		return new { last_error=store.LastError(),queue_len=phases.GetValueOrDefault("queued")+phases.GetValueOrDefault("paused"),last_sent_at=store.LastSent(),uptime=(long)(DateTimeOffset.UtcNow-Started).TotalSeconds,turn_budget=Work?.Budget(),host = "在线", pid=Environment.ProcessId, started=Started, kernel=KernelReady?.Invoke()??false, qq = qq(), stage = current.Stage, since = current.Since, phases,
			agentPermission=1, components=Components?.Invoke(), memoryMiB=Environment.WorkingSet/(1024*1024), dotnet=Environment.Version.ToString(),
			usage=new {count,level5,level5Total=limits.Level5Total,level4PerPerson=limits.Level4PerPerson,level5PerPerson=limits.Level5PerPerson},deliveries=store.RecentDeliveries(),plugins,wakeups=Directory.Exists(plans)?Directory.GetFiles(plans,"*.json").Length:0,
			recent=recent.OrderByDescending(r=>r.Time).Take(8).Select(r=>new {time=r.Time,module=r.Module,phase=r.Phase,error=r.Fault}) };
	}
}

// 在本机回环地址提供聊天页面和宿主管理接口。
internal sealed class WebChat(string state, int port, RuntimeStatus status, AccessControl? access = null, string? territory = null, string? publicHost = null) : IInput {
	public string Name => "web";
	internal AccessControl Access { get; } = access ?? new(state);
	private sealed record Session(AccessControl.Identity User, DateTimeOffset Expires);
	private readonly System.Collections.Concurrent.ConcurrentDictionary<string,Session> Sessions = new();
	private static AccessControl.Identity User(HttpContext c) => (AccessControl.Identity)c.Items["user"]!;
	private void Login(HttpContext context, AccessControl.Identity user) {
		var now=DateTimeOffset.UtcNow;
		foreach(var pair in Sessions) if(pair.Value.Expires<=now) Sessions.TryRemove(pair.Key,out _);
		var key=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
		Sessions[key]=new(user,now.AddHours(8));
		context.Response.Cookies.Append(CookieName,key,new CookieOptions { HttpOnly=true,Secure=IsPublicHost(context),SameSite=SameSiteMode.Strict,Path="/api",MaxAge=TimeSpan.FromHours(8) });
	}
	internal sealed record Credentials(string Name,string Password,int Level=5);
	internal sealed record SchedulerSwitch(bool Enabled);
	internal sealed record QqGrant(string Name,string? Id,bool Group=false);
	internal sealed record QuotaChange(string Name,int? DailyLimit,bool? Shared);
	private static string Conversation(AccessControl.Identity user) => user.Name=="@console" ? "owner" : "web:"+user.Name;
	private readonly Dictionary<string,DateTimeOffset> Tickets = new();
	// 生成带短期一次性票据的登录链接。
	internal string NewLoginLink() {
		lock (Tickets) {
			var now = DateTimeOffset.UtcNow;
			foreach (var expired in Tickets.Where(pair=>pair.Value<=now).Select(pair=>pair.Key).ToArray()) Tickets.Remove(expired);
			var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
			Tickets.Add(ticket,now.AddMinutes(2));
			return $"http://127.0.0.1:{port}/login/{ticket}";
		}
	}
	private string CookieName => $"fish-session-{port}";
	private bool IsPublicHost(HttpContext context) => !string.IsNullOrEmpty(publicHost) &&
		string.Equals(context.Request.Host.Value,publicHost,StringComparison.OrdinalIgnoreCase);
	internal volatile bool Listening;
	// 接收带去重编号的文本和图片提交。
	internal sealed record Submission(Guid Id, string? Text,LocalImages.Upload[]? Images=null,LocalImages.Upload[]? Files=null,int? AttachmentCount=null);
	internal Func<CancellationToken,Task<bool>>? RestartKernel { get; set; }
	internal Func<bool>? RestartHost { get; set; }

	// 启动网页和 API，处理登录、消息提交和重启请求。
	public async Task ListenAsync(Func<Observation,Task> accept, CancellationToken stop) {
		var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
		builder.Logging.ClearProviders();
		builder.Services.AddRouting();
		builder.WebHost.UseKestrelCore().ConfigureKestrel(k => {
			k.Listen(IPAddress.Loopback, port);
			k.Limits.MaxRequestBodySize = 12*1024*1024;
		});
		await using var app = builder.Build();
		using var resource = typeof(WebChat).Assembly.GetManifestResourceStream("FishAgent.Web.index.html")!;
		using var reader = new StreamReader(resource);
		var html = await reader.ReadToEndAsync(stop);
		app.Use(async (context, next) => {
			context.Response.Headers.CacheControl = "no-store";
			context.Response.Headers["X-Frame-Options"] = "DENY";
			context.Response.Headers["Referrer-Policy"] = "no-referrer";
			var remote = IsPublicHost(context);
			if (!remote && context.Request.Host != new HostString("127.0.0.1", port)) { context.Response.StatusCode = 403; return; }
			if (remote && context.Request.Path.StartsWithSegments("/login")) { context.Response.StatusCode = 403; return; }
			if (context.Request.Path.StartsWithSegments("/api")) {
				var origin = remote ? $"https://{publicHost}" : $"http://127.0.0.1:{port}";
				if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers.Origin != origin) {
					context.Response.StatusCode = 403; return;
				}
				if (!context.Request.Path.Equals("/api/login",StringComparison.OrdinalIgnoreCase)) {
					var key=context.Request.Cookies[CookieName]??"";
					if(!Sessions.TryGetValue(key,out var session) || session.Expires<=DateTimeOffset.UtcNow) { context.Response.StatusCode=401; return; }
					var current=Access.CurrentIdentity(session.User);
					if(current==null){context.Response.StatusCode=401;return;}
					context.Items["user"]=current;
					var path=context.Request.Path;
					var max=path.StartsWithSegments("/api/settings")?0:path.StartsWithSegments("/api/restart") || path.StartsWithSegments("/api/control")?1:path.StartsWithSegments("/api/status")?3:5;
					if(current.Level>max) { context.Response.StatusCode=403; return; }
				}
			}
			await next(context);
		});
		app.MapGet("/", () => Results.Content(html, "text/html", Encoding.UTF8));
		// 只发布随宿主编译的前端资源，聊天无需连接外部脚本站点。
		foreach (var resourceName in typeof(WebChat).Assembly.GetManifestResourceNames()) {
			var asset=resourceName.Replace('\\','/');
			if (!asset.StartsWith("Web/",StringComparison.Ordinal)) continue;
			app.MapGet("/assets/"+asset[4..],()=>Results.Stream(
				typeof(WebChat).Assembly.GetManifestResourceStream(resourceName)!,
				asset.EndsWith(".js")?"text/javascript; charset=utf-8":"text/plain; charset=utf-8"));
		}
		app.MapGet("/login/{ticket}", (HttpContext context,string ticket) => {
			lock (Tickets) {
				if (!Tickets.Remove(ticket,out var expires) || expires<=DateTimeOffset.UtcNow)
					return Results.Content("登录链接已过期或已使用，请从托盘重新打开 WebUI。","text/plain",Encoding.UTF8,401);
			}
			Login(context,new("@console",1));
			return Results.Redirect("/");
		});
		app.MapPost("/api/login",(Credentials body,HttpContext c)=>{
			var user=Access.Authenticate(body.Name,body.Password);
			if(user==null) return Results.Unauthorized();
			Login(c,user); return Results.Ok();
		});
		app.MapGet("/api/me",(HttpContext c)=>User(c));
		app.MapPost("/api/logout",(HttpContext c)=>{
			Sessions.TryRemove(c.Request.Cookies[CookieName]!,out _);
			c.Response.Cookies.Delete(CookieName,new CookieOptions {Path="/api"}); return Results.Ok();
		});
		app.MapGet("/api/settings",()=>Access.Overview());
		app.MapGet("/api/control/options",()=>Access.OptionsView());
		app.MapPost("/api/control/options",(AccessControl.Options body)=>{
			try {Access.SaveStartupOptions(body);return Results.Ok();}
			catch(ArgumentException e){return Results.BadRequest(e.Message);}
		});
		app.MapPost("/api/settings/options",(AccessControl.Options body)=>{
			try {Access.SaveOptions(body);return Results.Ok();}
			catch(ArgumentException e){return Results.BadRequest(e.Message);}
		});
		app.MapPost("/api/settings/account",(Credentials body)=>{
			try { Access.SetAccount(body.Name,body.Password,body.Level); }
			catch(ArgumentException e){return Results.BadRequest(e.Message);}
			foreach(var s in Sessions) if(s.Value.User.Name==body.Name) Sessions.TryRemove(s.Key,out _);
			return Results.Ok();
		});
		app.MapPost("/api/settings/qq",(QqGrant body)=>{
			try {Access.SetQq(body.Name,body.Id,body.Group);return Results.Ok();}
			catch(ArgumentException e){return Results.BadRequest(e.Message);}
		});
		app.MapGet("/api/control/account-quotas",(HttpContext c)=>Access.EditableQuotas(User(c)));
		app.MapPost("/api/control/account-quotas",(HttpContext c,QuotaChange change)=>{
			try {return Access.SetQuota(User(c),change.Name,new(change.DailyLimit,change.Shared)) ? Results.Ok() : Results.StatusCode(403);}
			catch(ArgumentException e){return Results.BadRequest(e.Message);}
		});
		app.MapPost("/api/control/limits",(AccessControl.Limits limits)=>{
			try { Access.SaveLimits(limits); return Results.Ok(); } catch(ArgumentException e){return Results.BadRequest(e.Message);}
		});
		app.MapPost("/api/control/scheduler",(SchedulerSwitch change)=>{
			Access.SetScheduler(change.Enabled); return Results.Ok();
		});
		app.MapGet("/api/control/logs",(string source)=>HostLogs.Read(state,source));
		app.MapGet("/api/status", (CancellationToken ct) => status.SnapshotAsync(ct));
		app.MapGet("/api/history", HistoryAsync);
		app.MapGet("/api/images/{key}", (string key,HttpContext c) => {
			if(key.Length!=64 || !key.All(Uri.IsHexDigit)) return Results.NotFound();
			using var store=new MessageStore(state);
			if(!store.LocalHistory(Conversation(User(c))).Any(e=>LocalImages.For(e.Event).Any(p=>p.Key==key))) return Results.NotFound();
			var path=LocalImages.PathFor(state,key);
			if(!File.Exists(path)) return Results.NotFound();
			using var input=File.OpenRead(path);
			var header=new byte[12];input.ReadAtLeast(header,12,throwOnEndOfStream:false);
			var mime=LocalImages.Mime(header);
			return mime==null?Results.NotFound():Results.File(path,mime);
		});
		app.MapPost("/api/restart/kernel", async () => {
			if(RestartKernel==null) return Results.StatusCode(503);
			try {return await RestartKernel(stop)?Results.Ok():Results.Conflict();}
			catch(Exception error) when(!stop.IsCancellationRequested) {
				Console.Error.WriteLine($"Kernel restart failed ({error.GetType().Name})");
				return Results.StatusCode(503);
			}
		});
		app.MapPost("/api/restart/host", () => RestartHost?.Invoke()==true?Results.Accepted():Results.Conflict());
		app.MapPost("/api/messages", async (Submission body,HttpContext c) => {
			var uploads=body.Images??[];
			var files=body.Files??[];
			if(files.Any(f=>f?.Bytes==null || string.IsNullOrWhiteSpace(f.Name) || f.Name.Length>180) || files.Length+uploads.Length>4 ||
				uploads.Any(f=>f?.Bytes==null) || files.Concat(uploads).Sum(f=>(long)f.Bytes.Length)>LocalImages.MaxBytes) return Results.BadRequest();
			if (body.Id == Guid.Empty || string.IsNullOrWhiteSpace(body.Text) && uploads.Length+files.Length==0 || body.Text?.Length > 12000 ||
				uploads.Length>4 || uploads.Any(x=>x?.Bytes==null) || uploads.Sum(x=>(long)x.Bytes.Length)>LocalImages.MaxBytes) return Results.BadRequest();
			if(body.AttachmentCount is int expected && expected!=uploads.Length+files.Length ||
				files.Concat(uploads).Any(f=>f.Bytes.Length==0 || f.Size is long size && size!=f.Bytes.LongLength))return Results.BadRequest("附件数量或字节数不符");
			LocalImages.Picture[] pictures;
			try { pictures=uploads.Select(LocalImages.Describe).ToArray(); } catch(ArgumentException) {return Results.BadRequest();}
			for(int i=0;i<pictures.Length;i++) await LocalImages.SaveAsync(state,pictures[i],uploads[i].Bytes,stop);
			var attachments=new List<object>();
			foreach(var file in files) {
				if(territory==null || !Directory.Exists(territory)) return Results.Problem("文件领地不可用",statusCode:503);
				var relative=await ChatFiles.SaveAsync(territory,file,stop);
				attachments.Add(new {name=Path.GetFileName(file.Name),path=relative,size=file.Bytes.Length});
			}
			var user=User(c);
			var address = new Address("local-chat", Conversation(user));
			var payload = JsonSerializer.SerializeToElement(new { message = new[]{new {type="text", data=new {text=body.Text??""}}},images=pictures,files=attachments });
			await accept(new Observation(body.Id.ToString("N"), address,address,DateTimeOffset.UtcNow,payload){ Permission=user.Level,Principal="web:"+user.Name });
			using var store=new MessageStore(state);
			var saved=store.Find(Entry.KeyFor(address,body.Id.ToString("N"))+".json");
			if(saved==null || !JsonElement.DeepEquals(saved.Event.Payload,payload))return Results.Conflict("消息编号已对应其他内容");
			return Results.Accepted(value:new {id=body.Id,count=uploads.Length+files.Length,sizes=uploads.Concat(files).Select(f=>f.Bytes.Length)});
		});
		try {
			await app.StartAsync(stop);
			Listening = true;
			Console.WriteLine("Local chat ready.");
			await Task.Delay(Timeout.Infinite, stop);
		} catch (IOException error) when (!stop.IsCancellationRequested) {
			Console.Error.WriteLine($"WebUI 无法监听 127.0.0.1:{port} ({error.GetType().Name})。本机管道仍可用。");
			Console.WriteLine("Local chat ready (pipe only).");
			await Task.Delay(Timeout.Infinite, stop);
		} finally { Listening = false; }
	}

	// 汇总本机聊天记录和待投递的回复。
	private async Task<object> HistoryAsync(HttpContext context,CancellationToken ct) {
		var turns = new List<object>();
		var pending = new List<object>();
		using var store = new MessageStore(state);
		foreach(var e in store.LocalHistory(Conversation(User(context))).Take(50)) {
			bool fromOwner = e.Event.Source == new Address("local-chat",Conversation(User(context)));
			var key=Entry.KeyFor(e.Event.Source,e.Event.Id);
			turns.Add(new {progress=e.Phase is "processing" or "paused"?store.Progress(key):null,outputs=store.Outputs(key),finish=store.Finish(key),id=e.Event.Id,time=e.Event.Time,text=fromOwner?ChatTurns.Text(e.Event):null,images=LocalImages.For(e.Event),files=e.Event.Payload.TryGetProperty("files",out var files)?files:(JsonElement?)null,phase=e.Phase,reply=e.Result?.Reply,error=e.Fault});
		}
		if(User(context).Level>3) return new { turns, pending };
		foreach(var (_,e) in store.Pending()) {
			if ((e.Target??e.Event.ReplyTo).Module!="local-chat" && e.Result?.Reply is string draft && e.Phase != "done") {
				pending.Add(new {channel=(e.Target ?? e.Event.ReplyTo).Module,phase=e.Phase,time=e.Event.Time,sent=e.Sent,text=draft,retry=e.RetryAt});
			}
		}
		foreach (var item in await status.ToolOutboxAsync(ct)) {
			pending.Add(new {channel="QQ · "+item.Action,phase=item.Phase,time=item.Time,sent=0,text=item.Parameters.ToString()});
		}
		return new { turns, pending };
	}

	// 通过本机管道申请登录链接并用浏览器打开。
	internal static async Task<int> OpenAsync(string state) {
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		using var pipe = new NamedPipeClientStream(".",LocalChat.PipeFor(state),PipeDirection.InOut,PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		await pipe.ConnectAsync(timeout.Token);
		using var writer = new StreamWriter(pipe,new UTF8Encoding(false),leaveOpen:true){AutoFlush=true};
		using var reader = new StreamReader(pipe,Encoding.UTF8,leaveOpen:true);
		await writer.WriteLineAsync(LocalChat.WebRequest);
		var line = await reader.ReadLineAsync(timeout.Token);
		if (!Uri.TryCreate(line,UriKind.Absolute,out var uri) || uri.Scheme != "http" || uri.Host != "127.0.0.1" ||
			!System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath,@"\A/login/[0-9A-F]{64}\z"))
			throw new IOException("WebUI 入口不可用。");
		Process.Start(new ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});
		return 0;
	}
}
