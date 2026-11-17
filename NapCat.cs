using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace FishAgent;

// 通过 OneBot WebSocket 接收 QQ 事件并发送消息。
public sealed class NapCat : IInput, IOutput {
	private readonly Uri Endpoint;
	private readonly string Token;
	private readonly string Owner;
	private readonly string Bot;
	private readonly SemaphoreSlim Writer = new(1);
	private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> Pending = new();
	private volatile ClientWebSocket? Online;
	public string Name => "napcat";
	internal Func<string,bool,AccessControl.Identity?> AccountFor { get; set; } = (_,_) => null;
	internal Observation? BindAccounts(Observation item) {
		if(item.Principal=="mio") return item;
		if(!item.Principal.StartsWith("qq:")) return null;
		var sender=AccountFor(item.Principal[3..],false);
		var route=item.Source.Module=="qq-wakeup"?item.ReplyTo:item.Source;
		var group=route.Conversation.StartsWith("group:") ? AccountFor(route.Conversation[6..],true) : null;
		if(sender==null && group==null) return null;
		return item with { BoundAccount=sender?.Name, PersonalLevel=sender?.Level, GroupAccount=group?.Name,
			GroupLevel=group?.Level, Permission=group==null?sender!.Level:5 };
	}
	internal string ConnectionState { get; private set; } = "等待连接";
	// 中断现有连接，由监听循环重新核验账号并连接。
	internal void Reconnect() {
		try { Volatile.Read(ref Connecting)?.Cancel(); }
		catch(ObjectDisposedException) { }
	}
	private CancellationTokenSource? Connecting;
	internal bool IsOnline => Online != null;
	internal OwnerApproval? Approvals { get; set; }

	internal static string? ReadServerToken(JsonElement config,Uri endpoint) {
		var network=config.GetProperty("network");
		if(!network.TryGetProperty("websocketServers",out var servers))
			servers=network.GetProperty("webSocketServers");
		var socket=servers.EnumerateArray().Single(x=>x.GetProperty("enable").GetBoolean() &&
			x.GetProperty("port").GetInt32()==endpoint.Port && x.GetProperty("host").GetString()==endpoint.Host);
		return socket.GetProperty("token").GetString();
	}

	// 保存连接参数以及需核对的账号身份。
	public NapCat(Uri endpoint, string token, string owner, string bot) {
		if (endpoint.Scheme != "wss" && !(endpoint.Scheme == "ws" && endpoint.IsLoopback)) {
			throw new ArgumentException("Use loopback WS or encrypted WSS.");
		}
		if (owner == bot || !long.TryParse(owner, out _) || !long.TryParse(bot, out _) || string.IsNullOrWhiteSpace(token)) {
			throw new ArgumentException("Check NapCat identities and token.");
		}
		Endpoint = endpoint;
		Token = token;
		Owner = owner;
		Bot = bot;
	}

	// 建立连接并核对登录账号，断线后尝试重连。
	public async Task ListenAsync(Func<Observation, Task> accept, CancellationToken stop) {
		while (!stop.IsCancellationRequested) {
			using var socket = new ClientWebSocket();
			socket.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
			using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop);
			Volatile.Write(ref Connecting,connection);
			Task? receive = null;
			try {
				await socket.ConnectAsync(Endpoint, connection.Token);
				receive = ReceiveAsync(socket, accept, connection.Token);
				var login = CallAsync(socket, "get_login_info", new { }, connection.Token);
				await await Task.WhenAny(receive, login);
				if ((await login).GetProperty("user_id").ToString() != Bot) throw new InvalidDataException("Dedicated QQ account mismatch.");
				Online = socket;
				ConnectionState = "身份已核验，连接正常";
				Console.WriteLine($"NapCat verified {Bot}.");
				await receive;
			} catch (Exception error) when (!stop.IsCancellationRequested) {
				ConnectionState = $"连接中断 · {error.GetBaseException().GetType().Name} · {DateTimeOffset.Now:T} · 3 秒后重试";
				Console.Error.WriteLine($"NapCat disconnected ({error.GetType().Name}).");
			} finally {
				Volatile.Write(ref Connecting,null);
				Online = null;
				connection.Cancel();
				socket.Abort();
				foreach (var waiter in Pending.Values) waiter.TrySetException(new IOException("Connection closed."));
				if (receive != null) {
					try { await receive; } catch (Exception) when (connection.IsCancellationRequested) { }
				}
			}
			await Task.Delay(TimeSpan.FromSeconds(3), stop);
		}
	}

	// 按私聊或群聊地址发送文本并检查平台回执。
	public async Task SendAsync(Address address, string text, CancellationToken stop) {
		var route = address.Conversation.Split(':',2);
		if (address.Module != Name || route.Length != 2 || !long.TryParse(route[1],out var target) || target <= 0) throw new ArgumentException("Missing QQ recipient.");
		var message = new[] { new { type = "text", data = new { text } } };
		var result = route[0] switch {
			"private" => await InvokeAsync("send_private_msg", new { user_id=target,message },stop),
			"group" => await InvokeAsync("send_group_msg", new { group_id=target,message },stop),
			_ => throw new ArgumentException("Event has no default reply route.")
		};
		if (!HasReceipt(result)) throw new IOException("Missing message receipt.");
	}

	// 检查 OneBot 返回值中是否包含有效的消息编号。
	internal static bool HasReceipt(JsonElement result) => result.ValueKind == JsonValueKind.Object &&
		result.TryGetProperty("message_id",out var id) && long.TryParse(id.ToString(),out var value) && value != 0;

	// 在当前连接上执行指定的 OneBot 动作。
	internal Task<JsonElement> InvokeAsync(string action, object parameters, CancellationToken stop) =>
		CallAsync(Online ?? throw new OutputOfflineException("NapCat offline."), action, parameters, stop);

	// 发送带关联标识的动作请求并等待对应响应。
	private async Task<JsonElement> CallAsync(ClientWebSocket socket, string action, object parameters, CancellationToken stop) {
		var echo = Guid.NewGuid().ToString("N");
		var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
		Pending[echo] = waiter;
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
		timeout.CancelAfter(TimeSpan.FromSeconds(20));
		try {
			var bytes = JsonSerializer.SerializeToUtf8Bytes(new { action, @params = parameters, echo });
			await Writer.WaitAsync(timeout.Token);
			try {
				await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
			} finally {
				Writer.Release();
			}
			var response = await waiter.Task.WaitAsync(timeout.Token);
			var code = response.GetProperty("retcode").GetInt32();
			if (code != 0 || response.GetProperty("status").GetString() != "ok") throw new IOException($"OneBot {action} ({code}): {(response.TryGetProperty("wording",out var why) ? why.ToString() : "rejected")}");
			return response.TryGetProperty("data",out var data) ? data : JsonSerializer.SerializeToElement<object?>(null);
		} finally {
			Pending.TryRemove(echo, out _);
		}
	}

	// 读取 WebSocket 消息，将动作回执和输入事件分流。
	private async Task ReceiveAsync(ClientWebSocket socket, Func<Observation, Task> accept, CancellationToken stop) {
		var buffer = new byte[8192];
		while (!stop.IsCancellationRequested) {
			using var frame = new MemoryStream();
			ValueWebSocketReceiveResult part;
			do {
				part = await socket.ReceiveAsync(buffer.AsMemory(), stop);
				if (part.MessageType != WebSocketMessageType.Text) throw new IOException("Expected a text frame.");
				if (frame.Length + part.Count > 4194304) throw new InvalidDataException("Oversized OneBot event.");
				frame.Write(buffer, 0, part.Count);
			} while (!part.EndOfMessage);
			using var document = JsonDocument.Parse(frame.ToArray());
			var message = document.RootElement;
			if (message.TryGetProperty("echo", out var echo) && Pending.TryGetValue(echo.ToString(), out var waiter)) {
				// Publish the verified connection before consuming the next event on this socket.
				if (Online == null && message.TryGetProperty("status", out var status) && status.GetString() == "ok" &&
					message.TryGetProperty("retcode", out var code) && code.GetInt32() == 0 &&
					message.TryGetProperty("data", out var login) && login.ValueKind == JsonValueKind.Object &&
					login.TryGetProperty("user_id", out var account) && account.ToString() == Bot) {
					Online = socket;
				ConnectionState = "身份已核验，连接正常";
				}
				waiter.TrySetResult(message.Clone());
			} else if (Online == socket && Parse(message) is { } observation) {
				if (Approvals?.Consume(observation)==true) continue;
				await accept(observation);
			}
		}
	}

	// 将 OneBot 消息或通知解析为带路由的宿主事件。
	public Observation? Parse(JsonElement message) {
		// 从原始事件中读取字段的文本值。
		string Field(string key) => message.TryGetProperty(key, out var value) ? value.ToString() : "";
		var post = Field("post_type");
		if (Field("self_id") != Bot || post is not ("message" or "message_sent" or "notice" or "request")) return null;
		var outgoing=post=="message_sent" || (post=="message" && Field("user_id")==Bot);
		var group = Field("group_id");
		var peer = outgoing && Field("target_id").Length>0 ? Field("target_id") : Field("user_id");
		var address = new Address(Name, long.TryParse(group,out var gid) && gid>0 ? $"group:{gid}" :
			long.TryParse(peer,out var uid) && uid>0 ? $"private:{uid}" : "event:0");
		if (post=="message" && (Field("message_id").Length==0 || address.Conversation=="event:0")) return null;
		var id = outgoing && Field("message_id").Length>0 ? $"outgoing:{Field("message_id")}" : post=="message" ? Field("message_id") : $"{post}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(message.GetRawText())))}";
		var time = long.TryParse(Field("time"), out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : DateTimeOffset.UtcNow;
		var sender = Field("user_id");
		return BindAccounts(new Observation(id,address,post=="message" && !outgoing?address:new Address(Name,"event:0"),time,message.Clone()) { Permission = outgoing ? 1 : 5, Principal = outgoing ? "mio" : "qq:"+sender });
	}
}
