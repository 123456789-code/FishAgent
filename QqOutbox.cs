using System.Text.Json;

namespace FishAgent;

// 保存 QQ 工具发送的原始动作和消息段，通道恢复后可按原请求重试。
internal sealed class QqOutbox(NapCat channel, string state) : IInput {
	// 记录一次工具投递的原始参数、标识和处理阶段。
	internal sealed record Item(string Id,string Action,JsonElement Parameters,DateTimeOffset Time,string Phase,string? Work=null,string? ReplyText=null);
	public string Name => "qq-outbox";
	// 将重启前正在发送的请求标为待核对。
	internal async Task RecoverAsync(CancellationToken stop) {
		if (!Directory.Exists(DirectoryName)) return;
		foreach (var file in Directory.EnumerateFiles(DirectoryName,"*.json")) {
			var item = await ReadAsync(file,stop);
			if (item?.Phase == "sending") await SaveAsync(file,item,"review_delivery",stop);
		}
	}
	private string DirectoryName => Path.Combine(state,"outbox");
	// 同步保存磁盘请求和数据库中的投递阶段。
	private async Task SaveAsync(string path,Item item,string phase,CancellationToken stop) {
		await Disk.WriteAsync(path,item with {Phase=phase},stop);
		using var db = new MessageStore(state);
		db.Delivery(item,phase);
	}
	// 共享读取一个发件请求，文件已删除时返回空值。
	internal static async Task<Item?> ReadAsync(string file,CancellationToken stop) {
		try {
			await using var stream = new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete);
			return await JsonSerializer.DeserializeAsync<Item>(stream,cancellationToken:stop);
		} catch (FileNotFoundException) { return null; }
	}
	// 为新的 QQ 工具发送请求分配编号并尝试投递。
	internal async Task<object> SubmitAsync(string action,JsonElement parameters,CancellationToken stop) {
		Directory.CreateDirectory(DirectoryName);
		var item = new Item(Guid.NewGuid().ToString("N"),action,parameters.Clone(),DateTimeOffset.UtcNow,"sending");
		var path = Path.Combine(DirectoryName,item.Id+".json");
		return await DeliverAsync(path,item,stop);
	}
	// 对同一工作、QQ 收件人和文字复用持久回执，离线时由发件箱续投。
	internal async Task<object> TextAsync(string work,Address target,string text,bool isReply,CancellationToken stop) {
		var route=target.Conversation.Split(':',2);
		if(route.Length!=2 || route[0] is not ("private" or "group") || !long.TryParse(route[1],out var peer) || peer<=0)throw new ArgumentException("无效 QQ 收件人");
		var id=Entry.KeyFor(new("work:"+work,route[0]+":"+peer),text);
		using var store=new MessageStore(state);
		if(store.DeliveryReceipt(id) is {} prior)return prior;
		var parameters=new Dictionary<string,object>{
			[route[0]=="private"?"user_id":"group_id"]=peer,["message"]=new[]{new{type="text",data=new{text}}}
		};
		Directory.CreateDirectory(DirectoryName);
		var item=new Item(id,"send_"+route[0]+"_msg",JsonSerializer.SerializeToElement(parameters),DateTimeOffset.UtcNow,"sending",work,isReply?text:null);
		return await DeliverAsync(Path.Combine(DirectoryName,id+".json"),item,stop);
	}
	// 调用通道并保存回执，根据错误决定重试或待核对。
	private async Task<object> DeliverAsync(string path,Item item,CancellationToken stop) {
		await SaveAsync(path,item,"sending",stop);
		try {
			var result = await channel.InvokeAsync(item.Action,item.Parameters,stop);
			if (!NapCat.HasReceipt(result)) throw new IOException("Missing QQ receipt");
			using var db = new MessageStore(state);
			db.Delivery(item,"delivered",result);
			File.Delete(path);
			return result;
		} catch (OutputOfflineException error) {
			using(var db=new MessageStore(state))db.DeliveryError(item,error.Message);
			await SaveAsync(path,item,"outbox",CancellationToken.None);
			return new { delivered=false, outbox_id=item.Id, status="等待通道恢复，已保存，请勿重复发送" };
		} catch (Exception error) when (!stop.IsCancellationRequested) {
			using(var db=new MessageStore(state))db.DeliveryError(item,error.Message);
			await SaveAsync(path,item,"review_delivery",CancellationToken.None);
			return new { delivered=false, outbox_id=item.Id, status="投递待核对，已保存，请勿重复发送" };
		}
	}
	// 在通道在线时重试等待发送的请求。
	public async Task ListenAsync(Func<Observation,Task> accept,CancellationToken stop) {
		Directory.CreateDirectory(DirectoryName);
		while (!stop.IsCancellationRequested) {
			if (channel.IsOnline) {
				foreach (var file in Directory.EnumerateFiles(DirectoryName,"*.json").OrderBy(File.GetCreationTimeUtc)) {
					var item = await ReadAsync(file,stop);
					if (item?.Phase == "outbox") await DeliverAsync(file,item,stop);
				}
			}
			await Task.Delay(TimeSpan.FromSeconds(10),stop);
		}
	}
}
