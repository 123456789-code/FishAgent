using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace FishAgent;

// 通过主人私聊确认一次性的工具权限请求。
internal sealed class OwnerApproval(IOutput channel,string owner) {
	private sealed record Ticket(string Work,string Details,DateTimeOffset Until,string State);
	private readonly ConcurrentDictionary<string,Ticket> Pending=new();
	internal bool Waiting(string work)=>Pending.Values.Any(t=>t.Work==work && t.State=="pending" && t.Until>DateTimeOffset.UtcNow);
	internal string[] Status(string work)=>Pending.Values.Where(t=>t.Work==work).Select(t=>t.Until<=DateTimeOffset.UtcNow?"expired":t.State).ToArray();
	private Address PrivateOwner => new("napcat",$"private:{owner}");

	// 识别主人的批准或拒绝指令并完成对应请求。
	internal bool Consume(Observation observation) {
		if (observation.Source!=PrivateOwner || observation.Principal!="qq:"+owner || observation.Payload.GetProperty("post_type").GetString()!="message" || observation.Payload.GetProperty("message_type").GetString()!="private" || !observation.Payload.TryGetProperty("message",out var segments) || segments.ValueKind!=JsonValueKind.Array) return false;
		var content=segments.EnumerateArray().ToArray();
		if(content.Length!=1 || !content[0].TryGetProperty("type",out var type) || type.GetString()!="text") return false;
		var words=content[0].GetProperty("data").GetProperty("text").GetString()?.Trim().Split(' ',StringSplitOptions.RemoveEmptyEntries);
		if(words is not {Length:2} || words[0] is not ("/批准" or "/拒绝")) return false;
		if(Pending.TryGetValue(words[1],out var pending) && pending.State=="pending" && pending.Until>DateTimeOffset.UtcNow) Pending.TryUpdate(words[1],pending with {State=words[0]=="/批准"?"approved":"denied"},pending);
		return true;
	}

	// 首次申请只登记票据；恢复时只对相同操作兑换一次批准。
	internal async Task<object> RequestAsync(string work,JsonElement args,JsonElement call,CancellationToken stop) {
		object cancelled=new {outcome="cancelled"};
		if(!args.TryGetProperty("options",out var options) || !call.TryGetProperty("title",out var name) || !call.TryGetProperty("rawInput",out var input) || input.ValueKind!=JsonValueKind.Object)return cancelled;
		var choice=options.EnumerateArray().FirstOrDefault(x=>x.TryGetProperty("kind",out var kind) && kind.GetString()=="allow_once");
		var details=JsonSerializer.Serialize(new {tool=name.GetString(),arguments=input},MemoryStore.JSON);
		if(choice.ValueKind!=JsonValueKind.Object || details.Length>3000)return cancelled;
		foreach(var (id,t) in Pending) {
			if(t.Work!=work || t.Details!=details)continue;
			if(t.State=="approved" && t.Until>DateTimeOffset.UtcNow && Pending.TryRemove(new KeyValuePair<string,Ticket>(id,t)))
				return new {outcome="selected",optionId=choice.GetProperty("optionId").GetString()};
			return cancelled;
		}
		var ticket=Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
		if(!Pending.TryAdd(ticket,new(work,details,DateTimeOffset.UtcNow.AddMinutes(2),"pending")))return cancelled;
		try {
			await channel.SendAsync(PrivateOwner,$"澪请求一次额外权限。请核对操作及参数：\n{details}\n两分钟内回复 /批准 {ticket} 或 /拒绝 {ticket}。",stop);
		} catch {Pending.TryRemove(ticket,out _);throw;}
		return cancelled;
	}
	internal void Close(string work) {
		foreach(var pair in Pending.Where(p=>p.Value.Work==work))Pending.TryRemove(pair);
	}
}
